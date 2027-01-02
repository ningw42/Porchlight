#include "ColorGlyphs.h"
#include "Fonts.h"
#include "TextCache.h"
#include "Target.h"
#include <algorithm>
#include <cmath>
#include <vector>

namespace text {
    namespace {
        struct Batch {
            std::shared_ptr<const Shaped> shaped;
            std::vector<uint32_t> asciiColumns;
            float sx, sy; // Uniform fit with the horizontal DPI correction.
            float dx, dy; // Physical baseline origin relative to the owner's top left.
        };

        bool plainSpace(const Cluster& c)
        {
            return c.codepoints.size() == 1 && c.codepoints.front() == ' ';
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
            auto shaped = std::make_shared<Shaped>();
            auto& glyphs = shaped->parts.emplace_back();
            batch.shaped = shaped;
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

        void fit(Columns cells, uint32_t index, std::shared_ptr<const Shaped> owner)
        {
            const auto& shaped = *owner;
            if (shaped.parts.empty()) return;
            auto& b = batches.emplace_back();
            auto ink = shaped.ink;
            auto box = g.bounds(0, cells);
            float x = float(box.left), w = float(box.right - box.left), h = float(g.height);
            float ratio = g.scaleX / g.scaleY;
            float width = ratio * (ink.right - ink.left), height = ink.bottom - ink.top;
            const auto tolerance = shaped.fallback || shaped.color ? 0.f : 0.5f;
            b.sy = std::min({1.f, width > w + tolerance ? w / width : 1.f, height > h + tolerance ? h / height : 1.f});
            // Round a reduced scale inward so a fitted edge cannot overshoot its box by an ULP.
            if (b.sy < 1) b.sy = std::nextafter(b.sy, 0.f);
            b.sx = ratio * b.sy;
            float center = (w - b.sx * (ink.left + ink.right)) / 2;
            auto adjust = [](float natural, float low, float high) {
                return low <= high ? std::clamp(natural, low, high) : (low + high) / 2;
            };
            b.dx = adjust(shaped.color || (shaped.fallback && (cells.count > 1 || b.sy < 1)) ? center : 0,
                -b.sx * ink.left, w - b.sx * ink.right);
            b.dy = adjust(g.baseline, -b.sy * ink.top, h - b.sy * ink.bottom);
            D2D1_RECT_F bounds{x + (b.dx + b.sx * ink.left), b.dy + b.sy * ink.top,
                x + (b.dx + b.sx * ink.right), b.dy + b.sy * ink.bottom};
            runs.push_back({cells, index, 1, shaped.glyphCount, bounds,
                shaped.missing ? Presentation::Missing : shaped.color ? Presentation::Color : Presentation::Monochrome,
                shaped.fallback});
            b.shaped = std::move(owner);
        }

        Data(const CellGeometry& geometry, std::span<const Cluster> input, CachePolicy cache) : g(geometry)
        {
            for (const auto& c : input) if (c.cells.count == 2) wide.push_back(c.cells);
            Shaper shaper(*g.fonts);
            auto skip = [](const Cluster& c) { return c.codepoints.empty() || plainSpace(c); };
            for (uint32_t i = 0; i < input.size();) {
                if (skip(input[i])) { ++i; continue; }
                if (ascii(input[i])) { i = batchAscii(input, i); continue; }
                auto first = i++;
                // DirectWrite clusterMap entries are 16-bit glyph offsets.
                auto mode = presentationRequest(input[first].codepoints);
                size_t scalars = input[first].codepoints.size();
                for (; mode == PresentationRequest::Default && i < input.size(); ++i) {
                    const auto& c = input[i];
                    auto previous = input[i - 1].cells;
                    scalars += c.codepoints.size();
                    if (skip(c) || ascii(c) || previous.first + previous.count != c.cells.first ||
                        input[first].bold != c.bold || input[first].italic != c.italic || scalars > 16384 ||
                        presentationRequest(c.codepoints) != PresentationRequest::Default) break;
                }
                auto shaped = ShapeCache::get(g, input.subspan(first, i - first), mode, shaper, cache);
                for (auto j = first; j < i; ++j) fit(input[j].cells, j, {shaped, &(*shaped)[j - first]});
            }
        }
    };

    Row::Row(const CellGeometry& geometry, std::span<const Cluster> clusters, CachePolicy cache)
        : data(std::make_shared<Data>(geometry, clusters, cache)) {}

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

    void Row::draw(RendererCore& core, uint32_t row, Columns source, Columns range, Ink ink) const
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
                // ClearType filters across cell edges. Reuse the original glyphs and origin
                // on both sides of a selection boundary; only the output clip changes.
                const auto& columns = batch.asciiColumns;
                auto from = std::ranges::lower_bound(columns, source.first);
                auto to = std::ranges::lower_bound(columns, uint64_t(source.first) + source.count);
                if (from == to) continue;
                column = *from;
                first = uint32_t(from - columns.begin());
                count = uint32_t(to - from);
            }
            CellClip guard(core.context.Get(), clip);
            float x = float(g.bounds(row, {column, 1}).left) + batch.dx;
            core.context->SetTransform(D2D1::Matrix3x2F(batch.sx, 0, 0, batch.sy, x, float(clip.top) + batch.dy));
            if (it->presentation == Presentation::Color) {
                drawColor(core, *batch.shaped, ink);
                continue;
            }
            for (const auto& part : batch.shaped->parts) {
                auto draw = part.run(first, count);
                core.context->DrawGlyphRun(part.origin, &draw, core.brush.Get(), DWRITE_MEASURING_MODE_NATURAL);
            }
        }
    }

    Columns Row::owner(uint32_t column) const noexcept
    {
        auto found = std::ranges::lower_bound(data->wide, column, {}, [](Columns c) { return c.first + 1; });
        return found != data->wide.end() && found->first <= column ? *found : Columns{column, 1};
    }
}
