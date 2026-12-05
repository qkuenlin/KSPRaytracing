// Blue noise tile generated with the void-and-cluster method (Ulichney 1993): ranks of a toroidal dither pattern, so
// any threshold gives evenly spread points and neighbouring values differ as much as possible. Deterministic (seed).

#pragma once

#include <stdint.h>
#include <vector>

namespace BlueNoise
{
    // size x size values in (0, 1), row major; a few ms for size 64
    std::vector<float> Generate(int size, uint32_t seed);
}
