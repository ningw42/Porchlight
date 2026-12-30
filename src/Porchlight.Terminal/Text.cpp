#include "Shaping.h"
#include "Fonts.h"
#include "Target.h"
#include <algorithm>
#include <cmath>
#include <numeric>
#include <optional>
#include <vector>

namespace text {
    namespace {
        struct Batch {
            std::vector<Glyphs> parts;
            std::vector<uint32_t> asciiColumns;
            float sx, sy; // Uniform fit with the horizontal DPI correction.
            float dx, dy; // Physical baseline origin relative to the owner's top left.
        };

        bool plainSpace(const Cluster& c)
        {
            return c.codepoints.size() == 1 && c.codepoints.front() == ' ';
        }

        void include(D2D1_RECT_F& bounds, D2D1_RECT_F ink)
        {
            if (ink.right <= ink.left || ink.bottom <= ink.top) return;
            if (bounds.right <= bounds.left) bounds = ink;
            else bounds = {std::min(bounds.left, ink.left), std::min(bounds.top, ink.top),
                std::max(bounds.right, ink.right), std::max(bounds.bottom, ink.bottom)};
        }

        // DirectWrite measures in vertical pixels relative to the baseline. RTL
        // offsets run leftwards from the right edge of the glyph's advance box.
        D2D1_RECT_F envelope(std::vector<Glyphs>& parts)
        {
            D2D1_RECT_F ink{};
            float x = 0;
            for (auto& part : parts) {
                DWRITE_FONT_METRICS font;
                part.face->GetMetrics(&font);
                float unit = part.em / font.designUnitsPerEm;
                std::vector<DWRITE_GLYPH_METRICS> metrics(part.indices.size());
                checkHR(part.face->GetDesignGlyphMetrics(part.indices.data(), UINT32(metrics.size()), metrics.data()));
                bool rtl = part.level & 1;
                float width = std::accumulate(part.advances.begin(), part.advances.end(), 0.f);
                part.origin = rtl ? x + width : x;
                float pen = part.origin;
                D2D1_RECT_F partInk{};
                for (size_t i = 0; i < metrics.size(); ++i) {
                    auto m = metrics[i];
                    auto offset = part.offsets.empty() ? DWRITE_GLYPH_OFFSET{} : part.offsets[i];
                    // DirectWrite offsets each RTL outline by its nominal width, then steps by the shaped advance.
                    float left = rtl ? pen - offset.advanceOffset - unit * m.advanceWidth : pen + offset.advanceOffset;
                    auto box = designInk(m, unit);
                    include(partInk, {left + box.left, box.top - offset.ascenderOffset,
                        left + box.right, box.bottom - offset.ascenderOffset});
                    pen += rtl ? -part.advances[i] : part.advances[i];
                }
                if (part.detachedMark) {
                    // No cross-font OpenType anchors exist. Align the mark over the
                    // preceding ink without disturbing its vertical or mark-to-mark offsets.
                    float shift = (ink.left + ink.right - partInk.left - partInk.right) / 2;
                    part.origin += shift;
                    partInk.left += shift;
                    partInk.right += shift;
                } else x += width;
                include(ink, partInk);
            }
            return ink;
        }
    }

    struct Row::Data {
        CellGeometry g;
        std::vector<Columns> wide;
        std::vector<Run> runs;
        std::vector<Batch> batches;

        const Fonts::Glyph* ascii(const Cluster& c) const
        {
            if (c.cells.count != 1 || c.codepoints.size() != 1) return nullptr;
            auto index = c.codepoints.front() - Fonts::firstAscii;
            if (index >= Fonts::asciiCount) return nullptr;
            const auto& glyph = g.fonts->primary[c.bold][c.italic].ascii[index];
            const auto& ink = glyph.ink;
            if (!glyph.index || ink.left < 0 || ink.right * (g.scaleX / g.scaleY) > g.width ||
                g.baseline + ink.top < 0 || g.baseline + ink.bottom > g.height) return nullptr;
            return &glyph;
        }

        uint32_t batchAscii(std::span<const Cluster> input, uint32_t first)
        {
            const auto& start = input[first];
            const auto ratio = g.scaleX / g.scaleY;
            auto& batch = batches.emplace_back();
            batch.sx = ratio;
            batch.sy = 1;
            batch.dy = g.baseline;
            auto& glyphs = batch.parts.emplace_back();
            glyphs.face = g.fonts->primary[start.bold][start.italic].face;
            glyphs.em = g.fonts->emSizePx;
            D2D1_RECT_F bounds{};
            float pen = 0;
            uint32_t i = first;
            for (; i < input.size(); ++i) {
                const auto& c = input[i];
                if (c.cells.first != start.cells.first + (i - first) || c.bold != start.bold || c.italic != start.italic) break;
                if (c.cells.count == 1 && plainSpace(c)) continue;
                auto glyph = ascii(c);
                if (!glyph) break;
                const auto x = float(g.bounds(0, c.cells).left);
                const auto& ink = glyph->ink;
                include(bounds, {x + ink.left * ratio, g.baseline + ink.top, x + ink.right * ratio, g.baseline + ink.bottom});
                if (!batch.asciiColumns.empty()) {
                    // Correct the accumulated pen against the grid, including any skipped spaces.
                    float target = float(c.cells.first - start.cells.first) * g.width / ratio;
                    float step = target - pen;
                    glyphs.advances.push_back(step);
                    pen += step;
                }
                batch.asciiColumns.push_back(c.cells.first);
                glyphs.indices.push_back(glyph->index);
            }
            glyphs.advances.push_back(float(g.width) / ratio);
            auto count = batch.asciiColumns.back() - start.cells.first + 1;
            runs.push_back({{start.cells.first, count}, first, count, uint32_t(glyphs.indices.size()), bounds,
                Presentation::Monochrome, false});
            return i;
        }

        void fit(Columns cells, uint32_t index, Shaped shaped)
        {
            if (shaped.parts.empty()) return;
            auto& b = batches.emplace_back();
            b.parts = std::move(shaped.parts);
            auto ink = envelope(b.parts);
            auto box = g.bounds(0, cells);
            float x = float(box.left), w = float(box.right - box.left), h = float(g.height);
            float ratio = g.scaleX / g.scaleY;
            float width = ratio * (ink.right - ink.left), height = ink.bottom - ink.top;
            const auto tolerance = shaped.fallback ? 0.f : 0.5f;
            b.sy = std::min({1.f, width > w + tolerance ? w / width : 1.f, height > h + tolerance ? h / height : 1.f});
            // Round a reduced scale inward so a fitted edge cannot overshoot its box by an ULP.
            if (b.sy < 1) b.sy = std::nextafter(b.sy, 0.f);
            b.sx = ratio * b.sy;
            float center = (w - b.sx * (ink.left + ink.right)) / 2;
            auto adjust = [](float natural, float low, float high) {
                return low <= high ? std::clamp(natural, low, high) : (low + high) / 2;
            };
            b.dx = adjust(shaped.fallback && (cells.count > 1 || b.sy < 1) ? center : 0,
                -b.sx * ink.left, w - b.sx * ink.right);
            b.dy = adjust(g.baseline, -b.sy * ink.top, h - b.sy * ink.bottom);
            D2D1_RECT_F bounds{x + (b.dx + b.sx * ink.left), b.dy + b.sy * ink.top,
                x + (b.dx + b.sx * ink.right), b.dy + b.sy * ink.bottom};
            uint32_t count = 0;
            for (const auto& part : b.parts) count += uint32_t(part.indices.size());
            runs.push_back({cells, index, 1, count, bounds,
                shaped.missing ? Presentation::Missing : Presentation::Monochrome, shaped.fallback});
        }

        Data(const CellGeometry& geometry, std::span<const Cluster> input) : g(geometry)
        {
            for (const auto& c : input) if (c.cells.count == 2) wide.push_back(c.cells);
            std::optional<Shaper> shaper;
            auto skip = [](const Cluster& c) { return c.codepoints.empty() || plainSpace(c); };
            for (uint32_t i = 0; i < input.size();) {
                if (skip(input[i])) { ++i; continue; }
                if (ascii(input[i])) { i = batchAscii(input, i); continue; }
                if (!shaper) shaper.emplace(*g.fonts);
                auto first = i++;
                // DirectWrite clusterMap entries are 16-bit glyph offsets.
                size_t scalars = input[first].codepoints.size();
                for (; i < input.size(); ++i) {
                    const auto& c = input[i];
                    auto previous = input[i - 1].cells;
                    scalars += c.codepoints.size();
                    if (skip(c) || ascii(c) || previous.first + previous.count != c.cells.first ||
                        input[first].bold != c.bold || input[first].italic != c.italic || scalars > 16384) break;
                }
                auto shaped = shaper->shape(input.subspan(first, i - first));
                for (auto j = first; j < i; ++j) fit(input[j].cells, j, std::move(shaped[j - first]));
            }
        }
    };

    Row::Row(const CellGeometry& geometry, std::span<const Cluster> clusters)
        : data(std::make_shared<Data>(geometry, clusters)) {}

    std::span<const Run> Row::runs() const noexcept { return data->runs; }

    D2D1_COLOR_F Ink::resolved() const noexcept
    {
        if (!faint) return foreground;
        return {(foreground.r + background.r) / 2, (foreground.g + background.g) / 2,
            (foreground.b + background.b) / 2, foreground.a};
    }

    namespace {
        struct CellClip {
            ID2D1DeviceContext* context;
            D2D1_MATRIX_3X2_F previous;

            CellClip(ID2D1DeviceContext* context, PixelBox box) : context(context)
            {
                context->GetTransform(&previous);
                context->SetTransform(D2D1::Matrix3x2F::Identity());
                context->PushAxisAlignedClip({float(box.left), float(box.top), float(box.right), float(box.bottom)},
                    D2D1_ANTIALIAS_MODE_ALIASED);
            }
            ~CellClip()
            {
                context->SetTransform(previous);
                context->PopAxisAlignedClip();
            }
        };
    }

    void Row::draw(RendererCore& core, uint32_t row, Columns range, Ink ink) const
    {
        if (!range.count || data->runs.empty()) return;
        const auto& g = data->g;
        const auto limit = uint64_t(range.first) + range.count;
        auto runs = this->runs();
        auto begin = std::ranges::lower_bound(runs, uint64_t(range.first) + 1, {},
            [](const Run& run) { return uint64_t(run.cells.first) + run.cells.count; });
        core.brush->SetColor(ink.resolved());
        for (auto it = begin; it != runs.end() && it->cells.first < limit; ++it) {
            const auto& batch = data->batches[it - runs.begin()];
            auto left = std::max(range.first, it->cells.first);
            auto right = std::min(limit, uint64_t(it->cells.first) + it->cells.count);
            auto clip = g.bounds(row, {left, uint32_t(right - left)});
            uint32_t first = 0, count = it->glyphCount, column = it->cells.first;
            if (!batch.asciiColumns.empty()) {
                // Recolor just the intersecting glyphs, anchored at their own columns.
                const auto& columns = batch.asciiColumns;
                auto from = std::ranges::lower_bound(columns, left);
                auto to = std::ranges::lower_bound(columns, right);
                if (from == to) continue;
                column = *from;
                first = uint32_t(from - columns.begin());
                count = uint32_t(to - from);
            }
            CellClip guard(core.context.Get(), clip);
            float x = float(g.bounds(row, {column, 1}).left) + batch.dx;
            core.context->SetTransform(D2D1::Matrix3x2F(batch.sx, 0, 0, batch.sy, x, float(clip.top) + batch.dy));
            for (const auto& part : batch.parts) {
                DWRITE_GLYPH_RUN draw{part.face.Get(), part.em, std::min(count, UINT32(part.indices.size())),
                    part.indices.data() + first, part.advances.data() + first,
                    part.offsets.empty() ? nullptr : part.offsets.data() + first, FALSE, part.level};
                core.context->DrawGlyphRun({part.origin, 0}, &draw, core.brush.Get(), DWRITE_MEASURING_MODE_NATURAL);
            }
        }
    }

    Columns Row::owner(uint32_t column) const noexcept
    {
        auto found = std::ranges::lower_bound(data->wide, column, {}, [](Columns c) { return c.first + 1; });
        return found != data->wide.end() && found->first <= column ? *found : Columns{column, 1};
    }
}
