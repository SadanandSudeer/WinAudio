#include "SurroundUpmixer.h"
#include <algorithm>
#include <cmath>
#include <cstring>

namespace winaudio::dsp {

WaSurroundRoomConfig SurroundUpmixer::defaultConfig() noexcept {
    WaSurroundRoomConfig c{};
    c.enabled = 0;
    c.upmixMode = WA_UPMIX_AUTO;
    c.centerFocus = 0.85f;
    c.surroundWidth = 0.90f;
    c.rearHaasDelayMs = 12.0f;
    c.lfeCrossoverHz = 100.0f;
    c.orbitTestEnabled = 0;
    return c;
}

void SurroundUpmixer::prepare(double sampleRate) noexcept {
    sampleRate_ = std::max(8000.0, sampleRate);
    corrAlpha_ = 1.0 - std::exp(-1.0 / (0.018 * sampleRate_)); // 18ms coherence smoothing

    lastLfeFreq_ = 100.0;
    lfeLp1_.setCoeffs(makeBiquad(WA_FILTER_LOW_PASS, sampleRate_, lastLfeFreq_, 0.0, 0.7071));
    lfeLp2_.setCoeffs(makeBiquad(WA_FILTER_LOW_PASS, sampleRate_, lastLfeFreq_, 0.0, 0.7071));

    surrHp_.setCoeffs(makeBiquad(WA_FILTER_HIGH_PASS, sampleRate_, 120.0, 0.0, 0.7071));
    surrLp_.setCoeffs(makeBiquad(WA_FILTER_LOW_PASS, sampleRate_, 7000.0, 0.0, 0.7071));

    // Mutually prime Schroeder all-pass delay lengths for natural, low-correlation surround decorrelation
    const double s = sampleRate_ / 48000.0;
    apSL1_.init(std::max(11, static_cast<int>(std::round(173 * s))), 0.62);
    apSL2_.init(std::max(13, static_cast<int>(std::round(389 * s))), 0.54);
    apSR1_.init(std::max(17, static_cast<int>(std::round(229 * s))), -0.60);
    apSR2_.init(std::max(19, static_cast<int>(std::round(443 * s))), 0.52);
    apBL1_.init(std::max(23, static_cast<int>(std::round(311 * s))), 0.58);
    apBR1_.init(std::max(29, static_cast<int>(std::round(367 * s))), -0.58);

    const int maxHaas = std::max(64, static_cast<int>(std::ceil(sampleRate_ * 0.035)) + 8);
    haasBufSL_.assign(maxHaas, 0.0);
    haasBufSR_.assign(maxHaas, 0.0);
    haasBufBL_.assign(maxHaas, 0.0);
    haasBufBR_.assign(maxHaas, 0.0);
    haasIdx_ = 0;

    if (configSeq_.load(std::memory_order_relaxed) == 0) {
        configSlots_[0] = defaultConfig();
        configSlots_[1] = configSlots_[0];
        configSeq_.store(1, std::memory_order_relaxed);
    }
    appliedSeq_ = configSeq_.load(std::memory_order_acquire) - 1;
    applyPendingConfigIfNeeded();
    reset();
}

void SurroundUpmixer::reset() noexcept {
    pL_ = pR_ = 1e-8;
    pLR_ = 0.0;
    cWeightSmooth_ = 0.0;
    lfeLp1_.reset();
    lfeLp2_.reset();
    surrHp_.reset();
    surrLp_.reset();
    apSL1_.clear();
    apSL2_.clear();
    apSR1_.clear();
    apSR2_.clear();
    apBL1_.clear();
    apBR1_.clear();
    std::fill(haasBufSL_.begin(), haasBufSL_.end(), 0.0);
    std::fill(haasBufSR_.begin(), haasBufSR_.end(), 0.0);
    std::fill(haasBufBL_.begin(), haasBufBL_.end(), 0.0);
    std::fill(haasBufBR_.begin(), haasBufBR_.end(), 0.0);
    haasIdx_ = 0;
    for (auto& m : channelMetersDb_) m.store(kMinDb, std::memory_order_relaxed);
}

void SurroundUpmixer::setConfig(const WaSurroundRoomConfig& cfg) noexcept {
    int nextSlot = 1 - activeSlot_.load(std::memory_order_relaxed);
    configSlots_[nextSlot] = cfg;
    activeSlot_.store(nextSlot, std::memory_order_release);
    configSeq_.fetch_add(1, std::memory_order_release);
}

WaSurroundRoomConfig SurroundUpmixer::getConfig() const noexcept {
    return configSlots_[activeSlot_.load(std::memory_order_acquire)];
}

void SurroundUpmixer::applyPendingConfigIfNeeded() noexcept {
    const uint32_t seq = configSeq_.load(std::memory_order_acquire);
    if (seq == appliedSeq_) return;
    activeCfg_ = configSlots_[activeSlot_.load(std::memory_order_acquire)];
    appliedSeq_ = seq;

    const double lfeFreq = clampd(activeCfg_.lfeCrossoverHz, 60.0, 160.0);
    if (std::abs(lfeFreq - lastLfeFreq_) > 0.5) {
        lastLfeFreq_ = lfeFreq;
        lfeLp1_.setCoeffs(makeBiquad(WA_FILTER_LOW_PASS, sampleRate_, lfeFreq, 0.0, 0.7071));
        lfeLp2_.setCoeffs(makeBiquad(WA_FILTER_LOW_PASS, sampleRate_, lfeFreq, 0.0, 0.7071));
    }

    const double haasMs = clampd(activeCfg_.rearHaasDelayMs, 0.0, 25.0);
    const int maxDelay = std::max(1, static_cast<int>(haasBufSL_.size()) - 2);
    haasDelaySamples_ = std::clamp(static_cast<int>(std::round((haasMs * 0.001) * sampleRate_)), 0, maxDelay);
}

void SurroundUpmixer::renderOrbitTestBlock(float* out8Ch, int numFrames) noexcept {
    // Smooth 360-degree rotation every 4.8 seconds (75 deg/sec) with gentle rhythmic pink-noise + 330 Hz warm pulse
    const double radPerSample = kTwoPi / (4.8 * sampleRate_);
    const double pulsePerSample = kTwoPi * 3.0 / sampleRate_; // 3 gentle pulses per second

    // Canonical speaker angles on the 8-channel bus (excluding LFE at index 3)
    constexpr double chAnglesDeg[7] = { -30.0, 30.0, 0.0, -90.0, 90.0, -135.0, 135.0 };
    constexpr int chIdx[7] = { CH_FL, CH_FR, CH_FC, CH_SL, CH_SR, CH_BL, CH_BR };

    for (int i = 0; i < numFrames; ++i) {
        // Soft Paul Kellet 3-pole pink noise + warm fundamental
        noiseState_ = noiseState_ * 1664525u + 1013904223u;
        double white = (static_cast<double>(noiseState_ >> 8) / 8388608.0) - 1.0;
        pinkB0_ = 0.99765 * pinkB0_ + white * 0.0990460;
        pinkB1_ = 0.96300 * pinkB1_ + white * 0.2965164;
        pinkB2_ = 0.57000 * pinkB2_ + white * 1.0526913;
        double pink = (pinkB0_ + pinkB1_ + pinkB2_ + white * 0.1848) * 0.075;

        double env = 0.35 + 0.65 * (0.5 + 0.5 * std::sin(orbitPulsePhase_));
        double src = pink * env;

        orbitPulsePhase_ += pulsePerSample;
        if (orbitPulsePhase_ >= kTwoPi) orbitPulsePhase_ -= kTwoPi;

        // Angle in [-180, +180] where 0 = Front, +90 = Right, 180 = Rear, -90 = Left
        double deg = (orbitAngleRad_ * 180.0 / kPi);
        if (deg > 180.0) deg -= 360.0;

        orbitAngleRad_ += radPerSample;
        if (orbitAngleRad_ >= kTwoPi) orbitAngleRad_ -= kTwoPi;

        float* frame = out8Ch + i * WA_SPATIAL_CHANNELS;
        std::memset(frame, 0, WA_SPATIAL_CHANNELS * sizeof(float));

        // Sharp raised-cosine angular panning onto the 7 directional virtual stems (constant-power normalized)
        double weights[7]{};
        double sumSq = 0.0;
        for (int k = 0; k < 7; ++k) {
            double diff = deg - chAnglesDeg[k];
            while (diff > 180.0) diff -= 360.0;
            while (diff < -180.0) diff += 360.0;
            double cosHalf = std::max(0.0, std::cos((diff * kPi / 180.0) * 0.5));
            double w = std::pow(cosHalf, 6.0); // Focused spatial beam
            weights[k] = w;
            sumSq += w * w;
        }
        double invNorm = 1.0 / std::sqrt(std::max(1e-8, sumSq));
        for (int k = 0; k < 7; ++k) {
            frame[chIdx[k]] = static_cast<float>(src * weights[k] * invNorm);
        }
        frame[CH_LFE] = static_cast<float>(src * 0.18);
    }

    double degNow = orbitAngleRad_ * 180.0 / kPi;
    if (degNow > 180.0) degNow -= 360.0;
    orbitAngleDeg_.store(static_cast<float>(degNow), std::memory_order_relaxed);
    publishMeters(out8Ch, numFrames);
}

void SurroundUpmixer::processStereoTo8Ch(const float* stereoIn, float* out8Ch, int numFrames) noexcept {
    if (!stereoIn || !out8Ch || numFrames <= 0) return;
    applyPendingConfigIfNeeded();

    if (activeCfg_.orbitTestEnabled) {
        renderOrbitTestBlock(out8Ch, numFrames);
        return;
    }

    const double centerFocus = clampd(activeCfg_.centerFocus, 0.0, 1.5);
    const double surroundWidth = clampd(activeCfg_.surroundWidth, 0.0, 1.5);
    const bool upmixActive = (activeCfg_.upmixMode != WA_UPMIX_DISCRETE_ONLY);
    const int haasSize = static_cast<int>(haasBufSL_.size());

    for (int i = 0; i < numFrames; ++i) {
        const double l = static_cast<double>(stereoIn[i * 2]);
        const double r = static_cast<double>(stereoIn[i * 2 + 1]);

        float* dst = out8Ch + i * WA_SPATIAL_CHANNELS;

        if (!upmixActive) {
            // Discrete-only mode with stereo input -> map purely to FL/FR + LFE
            double lfeL = 0.5 * (l + r), lfeR = lfeL;
            lfeLp1_.process(lfeL, lfeR);
            lfeLp2_.process(lfeL, lfeR);

            dst[CH_FL] = static_cast<float>(l);
            dst[CH_FR] = static_cast<float>(r);
            dst[CH_FC] = 0.0f;
            dst[CH_LFE] = static_cast<float>(lfeL);
            dst[CH_SL] = 0.0f;
            dst[CH_SR] = 0.0f;
            dst[CH_BL] = 0.0f;
            dst[CH_BR] = 0.0f;
            continue;
        }

        // 1. Coherence-based Center extraction (locks in-phase vocals & dialogue dead-center!)
        pL_ += corrAlpha_ * (l * l - pL_);
        pR_ += corrAlpha_ * (r * r - pR_);
        pLR_ += corrAlpha_ * (l * r - pLR_);

        const double denom = std::sqrt(std::max(1e-12, pL_ * pR_));
        const double rho = clampd(pLR_ / denom, -1.0, 1.0);
        const double targetCWeight = std::pow(std::max(0.0, rho), 1.5);
        cWeightSmooth_ += 0.005 * (targetCWeight - cWeightSmooth_);

        // Mid = (L + R) * 0.7071, Side = (L - R) * 0.7071
        const double mid = (l + r) * 0.70710678;
        const double side = (l - r) * 0.70710678;

        const double cExtract = mid * cWeightSmooth_ * std::min(1.0, centerFocus);
        const double fc = mid * cWeightSmooth_ * centerFocus;

        // Direct front stereo with extracted center subtracted cleanly so total frontal energy stays balanced
        const double fl = l - 0.70710678 * cExtract;
        const double fr = r - 0.70710678 * cExtract;

        // 2. Cinema surround stems (out-of-phase ambience + subtle uncorrelated stereo residual)
        // Band-pass 120 Hz .. 7 kHz so sharp vocal sibilance stays in front
        double sL = (side + 0.18 * (l - 0.70710678 * mid)) * surroundWidth;
        double sR = (-side + 0.18 * (r - 0.70710678 * mid)) * surroundWidth;
        surrHp_.process(sL, sR);
        surrLp_.process(sL, sR);

        // Complementary Schroeder all-pass decorrelation (spacious non-mono surround field!)
        const double decSL = apSL2_.process(apSL1_.process(sL));
        const double decSR = apSR2_.process(apSR1_.process(sR));
        const double decBL = apBL1_.process(decSL * 0.82 - decSR * 0.25);
        const double decBR = apBR1_.process(decSR * 0.82 - decSL * 0.25);

        // 3. Haas precedence delay on surround/rear stems so front imaging stays rock-solid
        haasBufSL_[haasIdx_] = decSL;
        haasBufSR_[haasIdx_] = decSR;
        haasBufBL_[haasIdx_] = decBL;
        haasBufBR_[haasIdx_] = decBR;

        const int readIdx = (haasIdx_ - haasDelaySamples_ + haasSize) % haasSize;
        const double sl = haasBufSL_[readIdx];
        const double sr = haasBufSR_[readIdx];
        const double bl = haasBufBL_[readIdx];
        const double br = haasBufBR_[readIdx];

        haasIdx_++;
        if (haasIdx_ >= haasSize) haasIdx_ = 0;

        // 4. LFE 4th-order Linkwitz-Riley low-pass (< lfeCrossoverHz)
        double lfeL = 0.5 * (l + r), lfeR = lfeL;
        lfeLp1_.process(lfeL, lfeR);
        lfeLp2_.process(lfeL, lfeR);

        dst[CH_FL] = static_cast<float>(fl);
        dst[CH_FR] = static_cast<float>(fr);
        dst[CH_FC] = static_cast<float>(fc);
        dst[CH_LFE] = static_cast<float>(lfeL);
        dst[CH_SL] = static_cast<float>(sl);
        dst[CH_SR] = static_cast<float>(sr);
        dst[CH_BL] = static_cast<float>(bl);
        dst[CH_BR] = static_cast<float>(br);
    }

    publishMeters(out8Ch, numFrames);
}

void SurroundUpmixer::processDiscreteTo8Ch(const float* multiIn, int inChannels, float* out8Ch, int numFrames) noexcept {
    if (!multiIn || !out8Ch || numFrames <= 0) return;
    applyPendingConfigIfNeeded();

    if (activeCfg_.orbitTestEnabled) {
        renderOrbitTestBlock(out8Ch, numFrames);
        return;
    }

    // Standard Windows WAVEFORMATEXTENSIBLE channel order:
    // 5.1 (6ch): FL(0), FR(1), FC(2), LFE(3), BL/SL(4), BR/SR(5)
    // 7.1 (8ch): FL(0), FR(1), FC(2), LFE(3), BL(4), BR(5), SL(6), SR(7)
    for (int i = 0; i < numFrames; ++i) {
        const float* src = multiIn + i * inChannels;
        float* dst = out8Ch + i * WA_SPATIAL_CHANNELS;
        std::memset(dst, 0, WA_SPATIAL_CHANNELS * sizeof(float));

        if (inChannels >= 8) {
            dst[CH_FL] = src[0];
            dst[CH_FR] = src[1];
            dst[CH_FC] = src[2];
            dst[CH_LFE] = src[3];
            dst[CH_BL] = src[4];
            dst[CH_BR] = src[5];
            dst[CH_SL] = src[6];
            dst[CH_SR] = src[7];
        } else if (inChannels >= 6) {
            dst[CH_FL] = src[0];
            dst[CH_FR] = src[1];
            dst[CH_FC] = src[2];
            dst[CH_LFE] = src[3];
            // 5.1 surround channels feed both SL/SR and BL/BR at constant power (0.707)
            dst[CH_SL] = src[4] * 0.7071f;
            dst[CH_SR] = src[5] * 0.7071f;
            dst[CH_BL] = src[4] * 0.7071f;
            dst[CH_BR] = src[5] * 0.7071f;
        } else if (inChannels >= 4) {
            // Quadraphonic: FL, FR, BL, BR
            dst[CH_FL] = src[0];
            dst[CH_FR] = src[1];
            dst[CH_BL] = src[2];
            dst[CH_BR] = src[3];
        }
    }

    publishMeters(out8Ch, numFrames);
}

void SurroundUpmixer::publishMeters(const float* buf8Ch, int numFrames) noexcept {
    double sumSq[WA_SPATIAL_CHANNELS]{};
    for (int i = 0; i < numFrames; ++i) {
        const float* f = buf8Ch + i * WA_SPATIAL_CHANNELS;
        for (int c = 0; c < WA_SPATIAL_CHANNELS; ++c) {
            sumSq[c] += static_cast<double>(f[c]) * f[c];
        }
    }
    const double invN = 1.0 / std::max(1, numFrames);
    for (int c = 0; c < WA_SPATIAL_CHANNELS; ++c) {
        float rms = static_cast<float>(std::sqrt(sumSq[c] * invN));
        channelMetersDb_[c].store(linearToDb(rms), std::memory_order_relaxed);
    }
}

void SurroundUpmixer::getChannelMetersDb(float out8ChDb[WA_SPATIAL_CHANNELS]) const noexcept {
    for (int c = 0; c < WA_SPATIAL_CHANNELS; ++c) {
        out8ChDb[c] = channelMetersDb_[c].load(std::memory_order_relaxed);
    }
}

} // namespace winaudio::dsp
