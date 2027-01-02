#pragma once
#include "Graphics.h"
#include <d2d1.h>
#include <span>

struct RendererCore;

namespace text {
    struct Cluster {
        Columns cells;
        std::span<const uint32_t> codepoints;
        bool bold{}, italic{};
    };

    struct Ink {
        D2D1_COLOR_F foreground, background;
        bool faint{};
        D2D1_COLOR_F resolved() const noexcept;
    };

    // Color records the requested presentation. A font without palette artwork
    // (e.g. regional indicators on Windows) still draws its monochrome outlines.
    enum class Presentation : uint8_t { Monochrome, Color, Missing };

    struct Run {
        Columns cells;
        uint32_t firstCluster, clusterCount, glyphCount;
        D2D1_RECT_F inkBounds;
        Presentation presentation;
        bool usedFallback;
    };

    enum class CachePolicy { Shared, Bypass };

    class Row {
        struct Data;
        std::shared_ptr<const Data> data;
    public:
        Row(const CellGeometry& geometry, std::span<const Cluster> clusters, CachePolicy cache = CachePolicy::Shared);
        std::span<const Run> runs() const noexcept;
        Columns owner(uint32_t column) const noexcept;
        void draw(RendererCore& core, uint32_t row, Columns source, Columns range, Ink ink) const;
    };
}
