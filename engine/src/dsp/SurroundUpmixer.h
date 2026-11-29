#pragma once

#include "WinAudioABI.h"
#include "DspMath.h"
#include <array>
#include <atomic>
#include <vector>

namespace winaudio::dsp {

// Canonical 8-channel surround bus indices:
// 0 = FL (-30 deg), 1 = FR (+30 deg), 2 = FC (0 deg), 3 = LFE (omni <100 Hz)
// 4 = SL (-90 deg), 5 = SR (+90 deg), 6 = BL (-135 deg), 7 = BR (+135 deg)
enum SpatialChannel : int {
    CH_FL = 0,
    CH_FR = 1,
    CH_FC = 2,
    CH_LFE = 3,
    CH_SL = 4,
    CH_SR = 5,
    CH_BL = 6,
    CH_BR = 7
};

// Active Coherence-Based Stereo -> 8-Channel Surround Upmixer + 360-deg Orbit Sound Test Generator.
// Zero heap allocations during processStereoTo8Ch() / processDiscreteTo8Ch().
class SurroundUpmixer {
public:
    static WaSurroundRoomConfig defaultConfig() noexcept;

    void prepare(double sampleRate) noexcept;
    void reset() noexcept;
    void setConfig(const WaSurroundRoomConfig& cfg) noexcept;
    WaSurroundRoomConfig getConfig() const noexcept;

    // Converts stereo interleaved float32 (numFrames * 2) -> 8-channel interleaved float32 (numFrames * 8)
    void processStereoTo8Ch(const float* stereoIn, float* out8Ch, int numFrames) noexcept;

    // Passes through / normalizes discrete 6ch (5.1) or 8ch (7.1) capture into canonical 8ch bus
    void processDiscreteTo8Ch(const float* multiIn, int inChannels, float* out8Ch, int numFrames) noexcept;

    // Live telemetry (lock-free atomics)
    void getChannelMetersDb(float out8ChDb[WA_SPATIAL_CHANNELS]) const noexcept;
    float currentOrbitAngleDeg() const noexcept { return orbitAngleDeg_.load(std::memory_order_relaxed); }

private:
    struct AllPassDelay {
        std::vector<double> buf;
        int idx = 0;
        double g = 0.55;

        void init(int len, double gain) {
            buf.assign(std::max(1, len), 0.0);
            idx = 0;
            g = gain;
        }
        void clear() {
            std::fill(buf.begin(), buf.end(), 0.0);
            idx = 0;
        }
        inline double process(double x) noexcept {
            const double d = buf[idx];
            const double v = x - g * d;
            buf[idx] = v;
            idx++;
            if (idx >= static_cast<int>(buf.size())) idx = 0;
            return d + g * v;
        }
    };

    void applyPendingConfigIfNeeded() noexcept;
    void renderOrbitTestBlock(float* out8Ch, int numFrames) noexcept;
    void publishMeters(const float* buf8Ch, int numFrames) noexcept;

    double sampleRate_ = 48000.0;

    WaSurroundRoomConfig configSlots_[2]{};
    std::atomic<int> activeSlot_{ 0 };
    std::atomic<uint32_t> configSeq_{ 0 };
    uint32_t appliedSeq_ = 0;

    WaSurroundRoomConfig activeCfg_{};

    // Inter-channel coherence tracker
    double pL_ = 1e-8, pR_ = 1e-8, pLR_ = 0.0;
    double corrAlpha_ = 0.002;
    double cWeightSmooth_ = 0.0;

    // LFE 4th-order Linkwitz-Riley low-pass (two cascaded 2nd-order Butterworth stages)
    StereoBiquad lfeLp1_{};
    StereoBiquad lfeLp2_{};
    double lastLfeFreq_ = 100.0;

    // Cinema surround contour band-pass (120 Hz HPF + 7000 Hz LPF)
    StereoBiquad surrHp_{};
    StereoBiquad surrLp_{};

    // Complementary 2-stage Schroeder all-pass decorrelators for SL vs SR & BL vs BR
    AllPassDelay apSL1_{}, apSL2_{};
    AllPassDelay apSR1_{}, apSR2_{};
    AllPassDelay apBL1_{}, apBR1_{};

    // Haas precedence delay line for surround/rear channels (up to 35 ms)
    std::vector<double> haasBufSL_{}, haasBufSR_{}, haasBufBL_{}, haasBufBR_{};
    int haasIdx_ = 0;
    int haasDelaySamples_ = 576; // 12 ms @ 48 kHz

    // 360-degree Orbit Test state (pink-noise-like soft pulse circling around the room)
    double orbitAngleRad_ = 0.0;
    double orbitPulsePhase_ = 0.0;
    uint32_t noiseState_ = 0x9E3779B9u;
    double pinkB0_ = 0.0, pinkB1_ = 0.0, pinkB2_ = 0.0;
    std::atomic<float> orbitAngleDeg_{ 0.0f };

    std::array<std::atomic<float>, WA_SPATIAL_CHANNELS> channelMetersDb_{};
};

} // namespace winaudio::dsp
