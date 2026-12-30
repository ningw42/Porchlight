#pragma once
#include "Text.h"
#include "Emoji.h"
#include "Platform.h"
#include <optional>
#include <vector>

namespace text {
    inline void include(D2D1_RECT_F& bounds, D2D1_RECT_F ink)
    {
        if (ink.right <= ink.left || ink.bottom <= ink.top) return;
        if (bounds.right <= bounds.left) bounds = ink;
        else bounds = {std::min(bounds.left, ink.left), std::min(bounds.top, ink.top),
            std::max(bounds.right, ink.right), std::max(bounds.bottom, ink.bottom)};
    }

    struct Glyphs {
        ComPtr<IDWriteFontFace> face;
        float em;
        std::vector<UINT16> indices;
        std::vector<float> advances;
        std::vector<DWRITE_GLYPH_OFFSET> offsets;
        uint8_t level{};
        bool detachedMark{};
        D2D1_POINT_2F origin{};
        DWRITE_GLYPH_IMAGE_FORMATS format{};
        std::optional<D2D1_COLOR_F> paletteColor;

        size_t storageBytes() const noexcept
        {
            return indices.capacity() * sizeof(UINT16) + advances.capacity() * sizeof(float) +
                offsets.capacity() * sizeof(DWRITE_GLYPH_OFFSET);
        }

        DWRITE_GLYPH_RUN run(size_t first = 0, size_t count = SIZE_MAX) const
        {
            return {face.Get(), em, UINT32(std::min(count, indices.size() - first)), indices.data() + first,
                advances.empty() ? nullptr : advances.data() + first,
                offsets.empty() ? nullptr : offsets.data() + first, FALSE, level};
        }
    };

    struct Shaped {
        std::vector<Glyphs> parts, paint;
        bool fallback{}, missing{}, color{};
        uint32_t glyphCount{};
        D2D1_RECT_F ink{};

        void prepare(IDWriteFactory* factory);
        size_t storageBytes() const noexcept
        {
            size_t bytes = (parts.capacity() + paint.capacity()) * sizeof(Glyphs);
            for (const auto& layers : {&parts, &paint})
                for (const auto& layer : *layers) bytes += layer.storageBytes();
            return bytes;
        }
    };

    struct SegmentText {
        std::wstring text;
        std::vector<UINT32> starts;
        explicit SegmentText(std::span<const Cluster> segment);
        bool operator==(const SegmentText&) const = default;
    };

    // One segment has a common primary style and no gaps in the grid.
    class Shaper {
        const Fonts& fonts;
        ComPtr<IDWriteTextAnalyzer> analyzer;
        std::optional<TextFallback> fallback;
    public:
        explicit Shaper(const Fonts& fonts);
        std::vector<Shaped> shape(std::span<const Cluster> segment, const SegmentText& text, PresentationRequest mode);
    };
}
