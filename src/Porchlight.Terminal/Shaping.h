#pragma once
#include "Text.h"
#include "Platform.h"
#include <vector>

namespace text {
    struct Glyphs {
        ComPtr<IDWriteFontFace> face;
        float em;
        std::vector<UINT16> indices;
        std::vector<float> advances;
        std::vector<DWRITE_GLYPH_OFFSET> offsets;
        uint8_t level{};
        bool detachedMark{};
        float origin{};
    };

    struct Shaped {
        std::vector<Glyphs> parts;
        bool fallback{}, missing{};
    };

    // One segment has a common primary style and no gaps in the grid.
    class Shaper {
        const Fonts& fonts;
        ComPtr<IDWriteTextAnalyzer> analyzer;
        ComPtr<IDWriteFontFallback> mapping;
    public:
        explicit Shaper(const Fonts& fonts);
        std::vector<Shaped> shape(std::span<const Cluster> segment) const;
    };
}
