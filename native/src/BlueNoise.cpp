// See BlueNoise.h

#include "BlueNoise.h"

#include <algorithm>
#include <cmath>

namespace
{
    struct Pattern
    {
        int size;
        std::vector<float> kernel;   // Gaussian of the toroidal offset (dy * size + dx)
        std::vector<uint8_t> ones;   // pattern
        std::vector<float> energy;   // sum of the kernel over the ones, per pixel

        explicit Pattern(int n) : size(n), kernel(n * n), ones(n * n, 0), energy(n * n, 0.0f)
        {
            const float sigma = 1.5f;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int dx = std::min(x, n - x), dy = std::min(y, n - y);
                    kernel[y * n + x] = std::exp(-static_cast<float>(dx * dx + dy * dy) / (2.0f * sigma * sigma));
                }
        }

        void Set(int index, bool value)
        {
            if (ones[index] == static_cast<uint8_t>(value)) return;
            ones[index] = static_cast<uint8_t>(value);

            const float sign = value ? 1.0f : -1.0f;
            const int px = index % size, py = index / size;
            for (int y = 0; y < size; y++)
            {
                const int ky = ((y - py) % size + size) % size;
                for (int x = 0; x < size; x++)
                {
                    const int kx = ((x - px) % size + size) % size;
                    energy[y * size + x] += sign * kernel[ky * size + kx];
                }
            }
        }

        // Tightest cluster: the one with the most energy; largest void: the zero with the least
        int Tightest() const
        {
            int best = -1;
            for (int i = 0; i < static_cast<int>(ones.size()); i++)
                if (ones[i] && (best < 0 || energy[i] > energy[best])) best = i;
            return best;
        }

        int LargestVoid() const
        {
            int best = -1;
            for (int i = 0; i < static_cast<int>(ones.size()); i++)
                if (!ones[i] && (best < 0 || energy[i] < energy[best])) best = i;
            return best;
        }
    };

    uint32_t NextRandom(uint32_t& state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }
}

std::vector<float> BlueNoise::Generate(int size, uint32_t seed)
{
    const int count = size * size;
    Pattern pattern(size);

    // Initial pattern: 10 % random pixels, then the tightest cluster moved to the largest void until stable
    uint32_t state = seed ? seed : 0x9E3779B9u;
    const int initial = std::max(1, count / 10);
    for (int placed = 0; placed < initial;)
    {
        int index = static_cast<int>(NextRandom(state) % static_cast<uint32_t>(count));
        if (pattern.ones[index]) continue;
        pattern.Set(index, true);
        placed++;
    }
    for (int iteration = 0; iteration < count * 4; iteration++)
    {
        int tightest = pattern.Tightest();
        pattern.Set(tightest, false);
        int largestVoid = pattern.LargestVoid();
        pattern.Set(largestVoid, true);
        if (largestVoid == tightest) break;
    }

    std::vector<int> rank(count, 0);
    const Pattern prototype = pattern;

    // Phase 1: remove the tightest clusters of the initial pattern, ranks downwards
    for (int r = initial - 1; r >= 0; r--)
    {
        int tightest = pattern.Tightest();
        pattern.Set(tightest, false);
        rank[tightest] = r;
    }

    // Phases 2 and 3: fill the largest voids, ranks upwards (the energies of the ones and of the zeros add up to a
    // constant, so the largest void stays the tightest cluster of zeros past half)
    pattern = prototype;
    for (int r = initial; r < count; r++)
    {
        int largestVoid = pattern.LargestVoid();
        pattern.Set(largestVoid, true);
        rank[largestVoid] = r;
    }

    std::vector<float> values(count);
    for (int i = 0; i < count; i++)
        values[i] = (static_cast<float>(rank[i]) + 0.5f) / static_cast<float>(count);
    return values;
}
