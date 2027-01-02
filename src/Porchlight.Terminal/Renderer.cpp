#include "Target.h"
#include "Preedit.h"
#include "Fonts.h"
#include "Text.h"
#include <ghostty/vt/color.h>
#include <ghostty/vt/screen.h>
#include <ghostty/vt/style.h>
#include <ghostty/vt/sgr.h>
#include <algorithm>
#include <memory_resource>
#include <optional>
#include <vector>

namespace {
    D2D1_COLOR_F color(GhosttyColorRgb rgb)
    {
        return D2D1::ColorF(rgb.r / 255.f, rgb.g / 255.f, rgb.b / 255.f);
    }

    bool operator==(GhosttyColorRgb a, GhosttyColorRgb b)
    {
        return a.r == b.r && a.g == b.g && a.b == b.b;
    }

    GhosttyColorRgb contrastingInk(GhosttyColorRgb fg, GhosttyColorRgb bg)
    {
        // Preserve readable program colors. Apply faint only after choosing the base ink.
        constexpr double minimumContrast = 4.5;
        if (ghostty_color_contrast(&fg, &bg) >= minimumContrast) return fg;
        constexpr GhosttyColorRgb black{}, white{255, 255, 255};
        return ghostty_color_contrast(&black, &bg) >= minimumContrast ? black : white;
    }

    D2D1_RECT_F rect(PixelBox box)
    {
        return {float(box.left), float(box.top), float(box.right), float(box.bottom)};
    }

    struct Background {
        Columns cells;
        GhosttyColorRgb rgb;
    };

    struct Foreground {
        Columns cells;
        GhosttyColorRgb fg, bg;
        bool faint;
        Columns highlight;
        GhosttyColorRgb highlightInk;

        bool continues(const Foreground& next) const
        {
            return cells.first + cells.count == next.cells.first && fg == next.fg &&
                faint == next.faint && (!faint || bg == next.bg);
        }

        void draw(RendererCore& core, const text::Row& row, uint32_t y, GhosttyColorRgb selectionColor) const
        {
            text::Ink normal{color(fg), color(bg), faint};
            if (!highlight.count) return row.draw(core, y, cells, cells, normal);

            // All three clips share the same source span, including the glyphs at the edges.
            const auto end = highlight.first + highlight.count;
            row.draw(core, y, cells, {cells.first, highlight.first - cells.first}, normal);
            row.draw(core, y, cells, highlight, {color(highlightInk), color(selectionColor), faint});
            row.draw(core, y, cells, {end, cells.first + cells.count - end}, normal);
        }
    };

    struct Decoration {
        Columns cells;
        GhosttyStyleFlags flags;
        D2D1_COLOR_F ink, underline;
    };

    struct PaintSpans {
        std::vector<Background> backgrounds;
        std::vector<Foreground> foregrounds;
        std::vector<Decoration> decorations;
        Columns selection;
        GhosttyColorRgb selectionColor;

        bool selected(uint32_t owner) const
        {
            return owner >= selection.first && owner < selection.first + selection.count;
        }

        void background(Columns cells, GhosttyColorRgb rgb)
        {
            if (!backgrounds.empty()) {
                auto& last = backgrounds.back();
                if (last.cells.first + last.cells.count == cells.first && last.rgb == rgb) {
                    last.cells.count += cells.count;
                    return;
                }
            }
            backgrounds.push_back({cells, rgb});
        }

        void foreground(Columns cells, GhosttyStyle style, GhosttyColorRgb fg, GhosttyColorRgb bg,
            const GhosttyRenderStateColors& colors)
        {
            // Group by the original terminal ink, independently of selection.
            const bool faint = style.flags & GHOSTTY_STYLE_FLAG_FAINT;
            Foreground next{cells, fg, bg, faint};
            if (foregrounds.empty() || !foregrounds.back().continues(next)) foregrounds.push_back(next);
            else foregrounds.back().cells.count += cells.count;

            const bool highlighted = selected(cells.first);
            if (highlighted) {
                auto& span = foregrounds.back();
                bg = selectionColor;
                fg = contrastingInk(fg, bg);
                if (fg != span.fg || (faint && bg != span.bg)) {
                    if (!span.highlight.count) span.highlight.first = cells.first;
                    span.highlight.count += cells.count;
                    span.highlightInk = fg;
                }
            }
            if (style.flags & (GHOSTTY_STYLE_UNDERLINE_MASK | GHOSTTY_STYLE_FLAG_STRIKETHROUGH | GHOSTTY_STYLE_FLAG_OVERLINE)) {
                text::Ink ink{color(fg), color(bg), faint};
                auto underline = ink;
                auto u = style.underline_color;
                if (u.tag == GHOSTTY_STYLE_COLOR_PALETTE || u.tag == GHOSTTY_STYLE_COLOR_RGB) {
                    auto rgb = u.tag == GHOSTTY_STYLE_COLOR_PALETTE ? colors.palette[u.value.palette] : u.value.rgb;
                    underline.foreground = color(highlighted ? contrastingInk(rgb, bg) : rgb);
                }
                decorations.push_back({cells, style.flags, ink.resolved(), underline.resolved()});
            }
        }
    };

    struct Line {
        text::Row row;
        PaintSpans spans;
    };

    Line preeditLine(const RenderSnapshot& snapshot, const PreeditLayout& layout, const GhosttyRenderStateColors& colors)
    {
        std::vector<text::Cluster> clusters;
        PaintSpans paint{};
        // An interim block has no underline or bar. Keep subtle theme fills, but
        // fall back to contrasting ink when the fill would disappear into the row.
        constexpr double minimumFillContrast = 1.5;
        auto highlight = snapshot.selectionColor;
        if (ghostty_color_contrast(&highlight, &colors.background) < minimumFillContrast)
            highlight = contrastingInk(colors.foreground, colors.background);
        for (const auto& owner : layout.owners) {
            clusters.push_back({owner.cells, owner.scalars});
            const bool target = owner.style == PT_CLAUSE_TARGET_CONVERTED || owner.style == PT_CLAUSE_TARGET_UNCONVERTED;
            auto bg = owner.interim || target ? highlight : colors.background;
            auto fg = contrastingInk(colors.foreground, bg);
            paint.background(owner.cells, bg);
            GhosttyStyle style{};
            constexpr int underlines[]{GHOSTTY_SGR_UNDERLINE_DOTTED, GHOSTTY_SGR_UNDERLINE_SINGLE,
                GHOSTTY_SGR_UNDERLINE_DOUBLE, GHOSTTY_SGR_UNDERLINE_DASHED, GHOSTTY_SGR_UNDERLINE_CURLY,
                GHOSTTY_SGR_UNDERLINE_NONE};
            if (!owner.interim) style.flags = GhosttyStyleFlags(underlines[owner.style] << GHOSTTY_STYLE_UNDERLINE_SHIFT);
            paint.foreground(owner.cells, style, fg, bg, colors);
        }
        return {text::Row(snapshot.geometry, clusters, text::CachePolicy::Bypass), std::move(paint)};
    }

    struct Reader {
        GhosttyRenderStateColors colors{sizeof colors};
        GhosttyRenderStateRowIterator rows{};
        GhosttyRenderStateRowCells cells{};

        ~Reader()
        {
            ghostty_render_state_row_cells_free(cells);
            ghostty_render_state_row_iterator_free(rows);
        }

        template<typename T>
        T get(GhosttyRenderStateRowCellsData key)
        {
            T value{};
            check(ghostty_render_state_row_cells_get(cells, key, &value));
            return value;
        }

        GhosttyColorRgb resolve(bool foreground, GhosttyStyle style, bool* specified = nullptr)
        {
            if (style.flags & GHOSTTY_STYLE_FLAG_INVERSE) foreground = !foreground;
            auto key = foreground ? GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_FG_COLOR : GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_BG_COLOR;
            GhosttyColorRgb value;
            auto result = ghostty_render_state_row_cells_get(cells, key, &value);
            if (specified) *specified = result == GHOSTTY_SUCCESS || (style.flags & GHOSTTY_STYLE_FLAG_INVERSE);
            if (result == GHOSTTY_NO_VALUE) return foreground ? colors.foreground : colors.background;
            check(result);
            return value;
        }

        std::span<const uint32_t> grapheme(std::pmr::monotonic_buffer_resource& storage)
        {
            uint32_t local[16];
            GhosttyCodepointBuffer buffer{local, std::size(local)};
            auto read = [&] { return ghostty_render_state_row_cells_get(cells,
                GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_GRAPHEMES_BUF, &buffer); };
            auto result = read();
            if (result != GHOSTTY_OUT_OF_SPACE) check(result);
            if (!buffer.len) return {};
            auto copy = std::pmr::polymorphic_allocator<uint32_t>(&storage).allocate(buffer.len);
            if (result == GHOSTTY_OUT_OF_SPACE) {
                buffer = {copy, buffer.len};
                check(read());
            } else std::copy_n(local, buffer.len, copy);
            return {copy, buffer.len};
        }

        Line line(const RenderSnapshot& snapshot, uint32_t firstCell)
        {
            const bool overImages = snapshot.images.has(ImageLayer::BelowBackground);
            GhosttyRow row;
            bool placeholders;
            check(ghostty_render_state_row_get(rows, GHOSTTY_RENDER_STATE_ROW_DATA_RAW, &row));
            check(ghostty_row_get(row, GHOSTTY_ROW_DATA_KITTY_VIRTUAL_PLACEHOLDER, &placeholders));
            std::pmr::monotonic_buffer_resource storage;
            std::vector<text::Cluster> clusters;
            PaintSpans paint;
            paint.selectionColor = snapshot.selectionColor;
            GhosttyRenderStateRowSelection range{sizeof range};
            auto result = ghostty_render_state_row_get(rows, GHOSTTY_RENDER_STATE_ROW_DATA_SELECTION, &range);
            if (result != GHOSTTY_NO_VALUE) {
                check(result);
                paint.selection = {range.start_x, range.end_x - range.start_x + 1u};
            }
            uint32_t column = 0;
            while (ghostty_render_state_row_cells_next(cells)) {
                auto x = column++;
                auto cell = get<GhosttyCell>(GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_RAW);
                GhosttyCellWide wide;
                check(ghostty_cell_get(cell, GHOSTTY_CELL_DATA_WIDE, &wide));
                auto style = get<GhosttyStyle>(GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_STYLE);
                // The formatter uses the leading column even when a rectangle cuts through a wide glyph.
                const auto owner = wide == GHOSTTY_CELL_WIDE_SPACER_TAIL && x ? x - 1 : x;
                const bool selected = paint.selected(owner);
                bool specified;
                auto bg = resolve(false, style, &specified);
                auto fill = selected ? paint.selectionColor : bg;
                if (fill != colors.background || (overImages && (selected || specified))) paint.background({x, 1}, fill);

                if (wide == GHOSTTY_CELL_WIDE_SPACER_TAIL || wide == GHOSTTY_CELL_WIDE_SPACER_HEAD) continue;
                Columns span{x, wide == GHOSTTY_CELL_WIDE_WIDE ? 2u : 1u};
                std::span<const uint32_t> codes;
                if (!(style.flags & GHOSTTY_STYLE_FLAG_INVISIBLE)) {
                    codes = grapheme(storage);
                    if (placeholders && !codes.empty() && codes.front() == 0x10eeee) codes = {};
                    if (snapshot.underline.contains(firstCell + x) && !GHOSTTY_STYLE_UNDERLINE(style))
                        style.flags |= GHOSTTY_SGR_UNDERLINE_SINGLE << GHOSTTY_STYLE_UNDERLINE_SHIFT;
                    paint.foreground(span, style, resolve(true, style), bg, colors);
                }
                // Even a suppressed wide glyph owns both halves for cursor placement.
                if (!codes.empty() || span.count == 2)
                    clusters.push_back({span, codes, bool(style.flags & GHOSTTY_STYLE_FLAG_BOLD),
                        bool(style.flags & GHOSTTY_STYLE_FLAG_ITALIC)});
            }
            return {text::Row(snapshot.geometry, clusters), std::move(paint)};
        }
    };
}

struct PreparedText::Data {
    std::vector<Line> lines;
    std::optional<Line> preedit;
    pt_text_extent caret{};
    bool trailingCaret{};
    D2D1_COLOR_F background, cursorInk, contrast;
    uint32_t cursorRow{}, cursorStyle{};
    Columns covered;
};

PreparedText prepareText(const RenderSnapshot& snapshot)
{
    Reader reader;
    auto& colors = reader.colors;
    check(ghostty_render_state_get(snapshot.render, GHOSTTY_RENDER_STATE_DATA_COLORS, &colors));
    check(ghostty_render_state_row_iterator_new(nullptr, &reader.rows));
    check(ghostty_render_state_row_cells_new(nullptr, &reader.cells));
    auto data = std::make_shared<PreparedText::Data>();
    data->background = color(colors.background);
    check(ghostty_render_state_get(snapshot.render, GHOSTTY_RENDER_STATE_DATA_ROW_ITERATOR, &reader.rows));
    const auto& basis = snapshot.text;
    while (ghostty_render_state_row_iterator_next(reader.rows)) {
        check(ghostty_render_state_row_get(reader.rows, GHOSTTY_RENDER_STATE_ROW_DATA_CELLS, &reader.cells));
        data->lines.push_back(reader.line(snapshot, uint32_t(data->lines.size()) * basis.cols));
    }
    if (!(basis.flags & PT_TEXT_HAS_POSITION)) return {std::move(data)};
    data->cursorRow = basis.row;
    if (snapshot.preedit && !snapshot.preedit->scalars.empty()) {
        PreeditLayout layout(basis, *snapshot.preedit);
        data->preedit = preeditLine(snapshot, layout, colors);
        if (!snapshot.preedit->interim) {
            auto caret = snapshot.preedit->caret;
            data->caret = layout.measure(caret, caret);
            auto rgb = colors.cursor_has_value ? colors.cursor : colors.foreground;
            auto bg = colors.background;
            data->trailingCaret = uint32_t(data->caret.right_px) < snapshot.gridWidth;
            for (const auto& span : data->preedit->spans.backgrounds) {
                const auto box = snapshot.geometry.bounds(basis.row, span.cells);
                if (box.left <= uint32_t(data->caret.left_px) && uint32_t(data->caret.left_px) < box.right) {
                    bg = span.rgb;
                    data->trailingCaret = false;
                    break;
                }
            }
            data->cursorInk = color(contrastingInk(rgb, bg));
        }
    } else if (basis.flags & PT_TEXT_CURSOR_VISIBLE) {
        const auto& line = data->lines.at(basis.row);
        data->covered = line.row.owner(basis.column);
        data->cursorStyle = snapshot.cursorStyle;
        if (!snapshot.focused && data->cursorStyle == GHOSTTY_CURSOR_STYLE_BLOCK)
            data->cursorStyle = GHOSTTY_CURSOR_STYLE_BLOCK_HOLLOW;
        auto rgb = colors.cursor_has_value ? colors.cursor : colors.foreground;
        auto contrast = rgb == colors.background ? colors.foreground : colors.background;
        if (line.spans.selected(data->covered.first)) {
            rgb = contrastingInk(rgb, snapshot.selectionColor);
            contrast = contrastingInk(contrast, rgb);
        }
        data->cursorInk = color(rgb);
        data->contrast = color(contrast);
    }
    return {std::move(data)};
}

namespace {
    struct Painter {
        RendererCore& core;
        const CellGeometry& g;
        const PreparedText::Data& frame;

        void fill(D2D1_RECT_F bounds, D2D1_COLOR_F ink)
        {
            core.brush->SetColor(ink);
            core.context->FillRectangle(bounds, core.brush.Get());
        }

        void decorate(D2D1_RECT_F r, const Decoration& style)
        {
            auto ink = style.ink;
            auto line = [&](float offset, float thickness) {
                float top = std::clamp(r.top + offset, r.top, std::max(r.top, r.bottom - thickness));
                fill({r.left, top, r.right, std::min(r.bottom, top + thickness)}, ink);
            };
            if (style.flags & GHOSTTY_STYLE_FLAG_STRIKETHROUGH) line(g.strike, g.strikeThickness);
            const float t = g.underlineThickness;
            if (style.flags & GHOSTTY_STYLE_FLAG_OVERLINE) line(0, t);
            auto underline = GHOSTTY_STYLE_UNDERLINE(style);
            if (underline == GHOSTTY_SGR_UNDERLINE_NONE) return;
            ink = style.underline;
            float offset = std::min(g.underline, r.bottom - r.top - t);
            if (underline == GHOSTTY_SGR_UNDERLINE_SINGLE || underline == GHOSTTY_SGR_UNDERLINE_DOUBLE) {
                line(offset, t);
                if (underline == GHOSTTY_SGR_UNDERLINE_DOUBLE) line(offset - 2 * t, t);
                return;
            }
            core.brush->SetColor(ink);
            float y = r.top + offset + t / 2;
            if (underline == GHOSTTY_SGR_UNDERLINE_CURLY) {
                float mid = (r.left + r.right) / 2;
                float base = std::min(y, r.bottom - 1.5f * t);
                ComPtr<ID2D1PathGeometry> path;
                ComPtr<ID2D1GeometrySink> sink;
                checkHR(core.factory->CreatePathGeometry(path.Put()));
                checkHR(path->Open(sink.Put()));
                sink->BeginFigure({r.left, base}, D2D1_FIGURE_BEGIN_HOLLOW);
                sink->AddBezier({{(r.left + mid) / 2, base - 3 * t}, {(r.right + mid) / 2, base + 3 * t}, {r.right, base}});
                sink->EndFigure(D2D1_FIGURE_END_OPEN);
                checkHR(sink->Close());
                core.context->PushAxisAlignedClip(r, D2D1_ANTIALIAS_MODE_ALIASED);
                core.context->DrawGeometry(path.Get(), core.brush.Get(), t, core.curly.Get());
                core.context->PopAxisAlignedClip();
            } else {
                auto& stroke = underline == GHOSTTY_SGR_UNDERLINE_DOTTED ? core.dotted : core.dashed;
                core.context->PushAxisAlignedClip(r, D2D1_ANTIALIAS_MODE_ALIASED);
                core.context->DrawLine({r.left + 0.5f, y}, {r.right, y}, core.brush.Get(), t, stroke.Get());
                core.context->PopAxisAlignedClip();
            }
        }

        void drawInputOverlay()
        {
            if (frame.preedit) {
                for (auto bg : frame.preedit->spans.backgrounds)
                    fill(rect(g.bounds(frame.cursorRow, bg.cells)), color(bg.rgb));
                drawLine(*frame.preedit, frame.cursorRow);
                const auto& c = frame.caret;
                // A trailing bar may sit over arbitrary image or cell colors. Give
                // it a contrasting edge without covering the whole adjacent cell.
                if (frame.trailingCaret)
                    fill({float(c.right_px), float(c.top_px), float(c.right_px + 1), float(c.bottom_px)}, frame.background);
                if (c.right_px > c.left_px)
                    fill({float(c.left_px), float(c.top_px), float(c.right_px), float(c.bottom_px)}, frame.cursorInk);
                return;
            }
            if (!frame.covered.count) return;
            auto r = rect(g.bounds(frame.cursorRow, frame.covered));
            auto style = frame.cursorStyle;
            auto ink = frame.cursorInk;
            if (style == GHOSTTY_CURSOR_STYLE_BLOCK) {
                fill(r, ink);
                frame.lines[frame.cursorRow].row.draw(core, frame.cursorRow, frame.covered, frame.covered, {frame.contrast, ink});
            } else if (style == GHOSTTY_CURSOR_STYLE_BAR) {
                r.right = std::min(r.right, r.left + g.barWidth);
                fill(r, ink);
            } else if (style == GHOSTTY_CURSOR_STYLE_UNDERLINE) {
                r.top = std::max(r.top, r.bottom - g.underlineHeight);
                fill(r, ink);
            } else {
                const auto t = std::min({g.hollowStroke, r.right - r.left, r.bottom - r.top});
                fill({r.left, r.top, r.right, r.top + t}, ink);
                fill({r.left, r.bottom - t, r.right, r.bottom}, ink);
                fill({r.left, r.top, r.left + t, r.bottom}, ink);
                fill({r.right - t, r.top, r.right, r.bottom}, ink);
            }
        }

        void drawLine(const Line& line, uint32_t y)
        {
            for (const auto& paint : line.spans.foregrounds) paint.draw(core, line.row, y, line.spans.selectionColor);
            for (const auto& d : line.spans.decorations) decorate(rect(g.bounds(y, d.cells)), d);
        }

        void text()
        {
            for (uint32_t y = 0; y < frame.lines.size(); ++y) drawLine(frame.lines[y], y);
        }

        void backgrounds()
        {
            for (uint32_t y = 0; y < frame.lines.size(); ++y)
                for (auto bg : frame.lines[y].spans.backgrounds) fill(rect(g.bounds(y, bg.cells)), color(bg.rgb));
        }
    };
}

RendererCore::RendererCore(D3D_DRIVER_TYPE type, uint64_t generation) : generation(generation), device(createDevice(type))
{
    device->GetImmediateContext(immediate.Put());
    ComPtr<IDXGIDevice> dxgiDevice;
    checkHR(device->QueryInterface(IID_PPV_ARGS(dxgiDevice.Put())));
    ComPtr<IDXGIAdapter> adapter;
    checkHR(dxgiDevice->GetAdapter(adapter.Put()));
    checkHR(adapter->GetParent(IID_PPV_ARGS(dxgi.Put())));
    checkHR(D2D1CreateFactory(D2D1_FACTORY_TYPE_MULTI_THREADED, factory.Put()));
    ComPtr<ID2D1Device> d2d;
    checkHR(factory->CreateDevice(dxgiDevice.Get(), d2d.Put()));
    checkHR(d2d->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, context.Put()));
    context->SetDpi(96, 96);
    context->SetUnitMode(D2D1_UNIT_MODE_PIXELS);
    context->SetAntialiasMode(D2D1_ANTIALIAS_MODE_ALIASED);
    checkHR(context->CreateSolidColorBrush(D2D1::ColorF(0u), brush.Put()));
    auto props = D2D1::StrokeStyleProperties();
    props.dashStyle = D2D1_DASH_STYLE_DASH;
    checkHR(factory->CreateStrokeStyle(props, nullptr, 0, dashed.Put()));
    props.dashStyle = D2D1_DASH_STYLE_DOT;
    props.dashCap = D2D1_CAP_STYLE_SQUARE;
    checkHR(factory->CreateStrokeStyle(props, nullptr, 0, dotted.Put()));
    props = D2D1::StrokeStyleProperties(D2D1_CAP_STYLE_ROUND, D2D1_CAP_STYLE_ROUND);
    checkHR(factory->CreateStrokeStyle(props, nullptr, 0, curly.Put()));
}

void RendererCore::paint(ID2D1Bitmap1* bitmap, const RenderSnapshot& snapshot, const PreparedText& text)
{
    Painter painter{*this, snapshot.geometry, *text.data};
    auto params = textPreferences(snapshot.geometry.fonts->factory.Get());
    // Aliased DirectWrite params are incompatible with both antialiased modes.
    if (params && params->GetRenderingMode() == DWRITE_RENDERING_MODE_ALIASED) params.Reset();
    bool clearType = params && params->GetClearTypeLevel() > 0 && params->GetPixelGeometry() != DWRITE_PIXEL_GEOMETRY_FLAT;
    context->SetTextRenderingParams(params.Get());
    context->SetTextAntialiasMode(clearType ? D2D1_TEXT_ANTIALIAS_MODE_CLEARTYPE : D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
    std::vector<ComPtr<ID2D1Bitmap1>> framePins;
    D2D1_RECT_F grid{0, 0, float(snapshot.gridWidth), float(snapshot.gridHeight)};
    auto drawImages = [&](ImageLayer layer) {
        imageCache.drawLayer(device.Get(), context.Get(), snapshot.images, layer, grid, framePins);
    };
    context->SetTarget(bitmap);
    context->BeginDraw();
    auto finish = [&] {
        auto hr = context->EndDraw();
        imageCache.trim();
        context->SetTarget(nullptr);
        return hr;
    };
    try {
        context->Clear(text.data->background);
        drawImages(ImageLayer::BelowBackground);
        painter.backgrounds();
        drawImages(ImageLayer::BelowText);
        painter.text();
        drawImages(ImageLayer::AboveText);
        painter.drawInputOverlay();
    } catch (...) {
        // EndDraw can report device loss even if CPU-side painting failed first.
        auto hr = finish();
        if (deviceLost(hr, device.Get())) throw hr;
        throw;
    }
    checkHR(finish());
}
