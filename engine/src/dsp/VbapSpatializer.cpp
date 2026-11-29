#include "VbapSpatializer.h"
#include "SurroundUpmixer.h"
#include "DspMath.h"
#include <algorithm>
#include <cmath>
#include <cstring>
#include <numeric>

namespace winaudio::dsp {

namespace {

double normalizeAngleDeg(double deg) noexcept {
    while (deg <= -180.0) deg += 360.0;
    while (deg > 180.0) deg -= 360.0;
    return deg;
}

double angularDistanceDeg(double a, double b) noexcept {
    return std::abs(normalizeAngleDeg(a - b));
}

// Virtual driver represents one acoustic point on the 2D circle:
// - PointMono / SmallSatellite speaker = 1 driver at angleDeg (mapped to both L and R of that endpoint)
// - StereoPair speaker = 2 virtual drivers at (angleDeg - 25 deg -> L) and (angleDeg + 25 deg -> R)
struct VirtualDriver {
    int speakerIndex;
    int channelSide; // 0 = both (mono), 1 = Left only, 2 = Right only
    double angleDeg;
    bool isSmallSatellite;
};

} // namespace

std::vector<float> VbapSpatializer::computePanningGains2D(const std::vector<float>& speakerAnglesDeg,
                                                         float sourceAngleDeg) {
    const int n = static_cast<int>(speakerAnglesDeg.size());
    std::vector<float> gains(n, 0.0f);
    if (n == 0) return gains;
    if (n == 1) {
        gains[0] = 1.0f;
        return gains;
    }

    const double srcDeg = normalizeAngleDeg(sourceAngleDeg);
    const double srcRad = srcDeg * kPi / 180.0;
    const double px = std::sin(srcRad);
    const double py = std::cos(srcRad);

    // Sort indices by angle in (-180, +180]
    std::vector<int> order(n);
    std::iota(order.begin(), order.end(), 0);
    std::sort(order.begin(), order.end(), [&](int a, int b) {
        return normalizeAngleDeg(speakerAnglesDeg[a]) < normalizeAngleDeg(speakerAnglesDeg[b]);
    });

    // Check exact alignment with any speaker first
    for (int i = 0; i < n; ++i) {
        if (angularDistanceDeg(speakerAnglesDeg[i], srcDeg) < 0.5) {
            gains[i] = 1.0f;
            return gains;
        }
    }

    // Try exact 2x2 VBAP across every adjacent speaker pair on the circle
    double bestPairEnergy = -1.0;
    int bestA = -1, bestB = -1;
    double bestGa = 0.0, bestGb = 0.0;

    for (int k = 0; k < n; ++k) {
        const int idxA = order[k];
        const int idxB = order[(k + 1) % n];

        const double degA = normalizeAngleDeg(speakerAnglesDeg[idxA]);
        const double degB = normalizeAngleDeg(speakerAnglesDeg[idxB]);
        double span = degB - degA;
        if (span <= 0.0) span += 360.0;

        // Avoid unstable inversion on huge gaps (> 160 deg)
        if (span > 160.0 || span < 1.0) continue;

        const double radA = degA * kPi / 180.0;
        const double radB = degB * kPi / 180.0;

        // L = [ sin(a) sin(b) ; cos(a) cos(b) ]
        const double l00 = std::sin(radA), l01 = std::sin(radB);
        const double l10 = std::cos(radA), l11 = std::cos(radB);
        const double det = l00 * l11 - l01 * l10;
        if (std::abs(det) < 1e-5) continue;

        const double ga = (l11 * px - l01 * py) / det;
        const double gb = (-l10 * px + l00 * py) / det;

        if (ga >= -1e-4 && gb >= -1e-4) {
            const double cGa = std::max(0.0, ga);
            const double cGb = std::max(0.0, gb);
            const double norm = std::sqrt(cGa * cGa + cGb * cGb);
            if (norm > 1e-6 && norm > bestPairEnergy) {
                bestPairEnergy = norm;
                bestA = idxA;
                bestB = idxB;
                bestGa = cGa / norm;
                bestGb = cGb / norm;
            }
        }
    }

    if (bestA >= 0 && bestB >= 0) {
        gains[bestA] = static_cast<float>(bestGa);
        gains[bestB] = static_cast<float>(bestGb);
        return gains;
    }

    // Wide-gap fallback (> 160 deg empty side of room): smooth constant-power raised-cosine panning
    double sumSq = 0.0;
    std::vector<double> raw(n, 0.0);
    for (int i = 0; i < n; ++i) {
        const double diffRad = angularDistanceDeg(speakerAnglesDeg[i], srcDeg) * kPi / 180.0;
        const double w = std::pow(std::max(0.0, std::cos(diffRad * 0.5)), 2.5);
        raw[i] = w;
        sumSq += w * w;
    }
    const double invNorm = 1.0 / std::sqrt(std::max(1e-12, sumSq));
    for (int i = 0; i < n; ++i) {
        gains[i] = static_cast<float>(raw[i] * invNorm);
    }
    return gains;
}

void VbapSpatializer::computeMatrices(const WaSpeakerLayoutEntry* speakers,
                                      int32_t speakerCount,
                                      WaSpeakerVbapMatrix* outMatrices) noexcept {
    if (!speakers || !outMatrices || speakerCount <= 0) return;

    // Clear output matrices & copy device IDs
    for (int i = 0; i < speakerCount; ++i) {
        std::memset(&outMatrices[i], 0, sizeof(WaSpeakerVbapMatrix));
        std::wmemcpy(outMatrices[i].deviceId, speakers[i].deviceId, WA_DEVICE_ID_LEN);
        outMatrices[i].highPassSatellite = (speakers[i].role == WA_ROLE_SMALL_SATELLITE) ? 1 : 0;
    }

    // Build directional virtual drivers (excluding disabled & subwoofer-only endpoints)
    std::vector<VirtualDriver> drivers;
    std::vector<float> driverAngles;
    std::vector<int> subSpeakers;
    std::vector<int> fullRangeSpeakers;

    for (int i = 0; i < speakerCount; ++i) {
        if (!speakers[i].enabled) continue;
        const auto role = static_cast<WaSpeakerRole>(speakers[i].role);

        if (role == WA_ROLE_SUBWOOFER_LFE) {
            subSpeakers.push_back(i);
            continue;
        }

        if (role != WA_ROLE_SMALL_SATELLITE) {
            fullRangeSpeakers.push_back(i);
        }

        if (role == WA_ROLE_STEREO_PAIR) {
            // Stereo pair / desktop 2.0 / soundbar spans +/- 25 degrees around its placement angle
            const double aL = normalizeAngleDeg(speakers[i].angleDeg - 25.0);
            const double aR = normalizeAngleDeg(speakers[i].angleDeg + 25.0);
            drivers.push_back({ i, 1, aL, false });
            driverAngles.push_back(static_cast<float>(aL));
            drivers.push_back({ i, 2, aR, false });
            driverAngles.push_back(static_cast<float>(aR));
        } else {
            const double a = normalizeAngleDeg(speakers[i].angleDeg);
            drivers.push_back({ i, 0, a, role == WA_ROLE_SMALL_SATELLITE });
            driverAngles.push_back(static_cast<float>(a));
        }
    }

    // Standard ITU / Dolby angles for the 7 directional surround stems
    struct StemAngle { int ch; float deg; };
    constexpr StemAngle stems[7] = {
        { CH_FL, -30.0f },
        { CH_FR, +30.0f },
        { CH_FC,   0.0f },
        { CH_SL, -90.0f },
        { CH_SR, +90.0f },
        { CH_BL, -135.0f },
        { CH_BR, +135.0f }
    };

    if (!drivers.empty()) {
        for (const auto& s : stems) {
            auto gains = computePanningGains2D(driverAngles, s.deg);
            for (size_t d = 0; d < drivers.size(); ++d) {
                const float g = gains[d];
                if (g <= 1e-5f) continue;
                const auto& drv = drivers[d];
                if (drv.channelSide == 0) {
                    outMatrices[drv.speakerIndex].mixL[s.ch] += g;
                    outMatrices[drv.speakerIndex].mixR[s.ch] += g;
                } else if (drv.channelSide == 1) {
                    outMatrices[drv.speakerIndex].mixL[s.ch] += g;
                } else {
                    outMatrices[drv.speakerIndex].mixR[s.ch] += g;
                }
            }
        }
    }

    // LFE / Bass distribution:
    // If dedicated subwoofer(s) exist, route LFE exclusively to them; otherwise share evenly across full-range speakers
    const auto& lfeTargets = !subSpeakers.empty() ? subSpeakers : fullRangeSpeakers;
    if (!lfeTargets.empty()) {
        const float lfeGain = 1.0f / std::sqrt(static_cast<float>(lfeTargets.size()));
        for (int idx : lfeTargets) {
            outMatrices[idx].mixL[CH_LFE] = lfeGain;
            outMatrices[idx].mixR[CH_LFE] = lfeGain;
        }
    } else {
        // Only small satellites enabled -> gentle fallback LFE share so bass isn't completely absent
        int enabledCount = 0;
        for (int i = 0; i < speakerCount; ++i) if (speakers[i].enabled) ++enabledCount;
        if (enabledCount > 0) {
            const float lfeGain = 0.5f / std::sqrt(static_cast<float>(enabledCount));
            for (int i = 0; i < speakerCount; ++i) {
                if (speakers[i].enabled) {
                    outMatrices[i].mixL[CH_LFE] = lfeGain;
                    outMatrices[i].mixR[CH_LFE] = lfeGain;
                }
            }
        }
    }
}

} // namespace winaudio::dsp
