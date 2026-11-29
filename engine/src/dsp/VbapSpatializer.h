#pragma once

#include "WinAudioABI.h"
#include <vector>

namespace winaudio::dsp {

// 2D Vector Base Amplitude Panning (VBAP — Pulkki 1997) Spatial Matrix Solver.
// Maps the 8 canonical surround stems [FL(-30), FR(+30), FC(0), LFE, SL(-90), SR(+90), BL(-135), BR(+135)]
// onto arbitrary N physical speakers placed at any (angleDeg, distanceMeters, role) around the Mic (0, 0).
class VbapSpatializer {
public:
    static void computeMatrices(const WaSpeakerLayoutEntry* speakers,
                                int32_t speakerCount,
                                WaSpeakerVbapMatrix* outMatrices) noexcept;

    // Pure helper for testing: computes constant-power gains across sorted speaker angles for a single source angle
    static std::vector<float> computePanningGains2D(const std::vector<float>& speakerAnglesDeg,
                                                    float sourceAngleDeg);
};

} // namespace winaudio::dsp
