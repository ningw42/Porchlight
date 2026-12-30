#include "Target.h"
#include <ghostty/vt/screen.h>
#include <ghostty/vt/style.h>
#include <ghostty/vt/sgr.h>
#include <algorithm>
#include <string>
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

    struct Painter {
        RendererCore& core;
        GhosttyRenderState render;
        const CellGeometry& g;
        GhosttyRenderStateColors colors{sizeof colors};
        GhosttyRenderStateRowIterator rows{};
        GhosttyRenderStateRowCells cells{};
        GhosttyRenderStateCursor cursor{sizeof cursor};
        D2D1_RECT_F cursorRect{};
        GhosttyStyle coveredStyle{};
        std::wstring coveredText;

        ~Painter()
        {
            ghostty_render_state_row_cells_free(cells);
            ghostty_render_state_row_iterator_free(rows);
        }

        template<typename F>
        void eachRow(F draw)
        {
            check(ghostty_render_state_get(render, GHOSTTY_RENDER_STATE_DATA_ROW_ITERATOR, &rows));
            uint32_t y = 0;
            while (ghostty_render_state_row_iterator_next(rows)) {
                check(ghostty_render_state_row_get(rows, GHOSTTY_RENDER_STATE_ROW_DATA_CELLS, &cells));
                draw(y++);
            }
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

        D2D1_RECT_F rect(uint32_t x, uint32_t y, uint32_t span = 1) const
        {
            return D2D1::RectF(float(x * g.width), float(y * g.height), float((x + span) * g.width), float((y + 1) * g.height));
        }

        void fill(D2D1_RECT_F bounds, D2D1_COLOR_F ink)
        {
            core.brush->SetColor(ink);
            core.context->FillRectangle(bounds, core.brush.Get());
        }

        GhosttyCellWide width()
        {
            auto cell = get<GhosttyCell>(GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_RAW);
            GhosttyCellWide wide;
            check(ghostty_cell_get(cell, GHOSTTY_CELL_DATA_WIDE, &wide));
            return wide;
        }

        std::wstring grapheme()
        {
            uint8_t local[32];
            GhosttyBuffer bytes{local, sizeof local};
            auto read = [&] { return ghostty_render_state_row_cells_get(cells,
                GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_GRAPHEMES_UTF8, &bytes); };
            auto result = read();
            std::vector<uint8_t> extra;
            if (result == GHOSTTY_OUT_OF_SPACE) {
                extra.resize(bytes.len);
                bytes = {extra.data(), extra.size()};
                result = read();
            }
            check(result);
            if (!bytes.len || (bytes.len == 1 && bytes.ptr[0] == ' ')) return {};
            std::wstring text(bytes.len, 0);
            int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, reinterpret_cast<char*>(bytes.ptr),
                int(bytes.len), text.data(), int(text.size()));
            if (!length) throw PT_INTERNAL;
            text.resize(length);
            return text;
        }

        void glyph(D2D1_RECT_F bounds, GhosttyStyle style, const std::wstring& text, D2D1_COLOR_F ink)
        {
            if (text.empty()) return;
            auto& format = g.fonts->faces[bool(style.flags & GHOSTTY_STYLE_FLAG_BOLD)][bool(style.flags & GHOSTTY_STYLE_FLAG_ITALIC)];
            core.brush->SetColor(ink);
            // DirectWrite uses the vertical em size. Scale about this cell's
            // origin only, so asymmetric DPI never moves the next column.
            float scale = g.scaleX / g.scaleY;
            if (scale != 1) {
                core.context->SetTransform(D2D1::Matrix3x2F::Scale(scale, 1, D2D1::Point2F(bounds.left, bounds.top)));
                bounds.right = bounds.left + (bounds.right - bounds.left) / scale;
            }
            core.context->DrawText(text.data(), UINT32(text.size()), format.Get(), bounds, core.brush.Get(), D2D1_DRAW_TEXT_OPTIONS_CLIP);
            if (scale != 1) core.context->SetTransform(D2D1::Matrix3x2F::Identity());
        }

        void decorate(D2D1_RECT_F r, GhosttyStyle style, D2D1_COLOR_F ink)
        {
            auto line = [&](float offset, float thickness) {
                float top = std::clamp(r.top + offset, r.top, std::max(r.top, r.bottom - thickness));
                fill({r.left, top, r.right, std::min(r.bottom, top + thickness)}, ink);
            };
            if (style.flags & GHOSTTY_STYLE_FLAG_STRIKETHROUGH) line(g.strike, g.strikeThickness);
            const float t = g.underlineThickness;
            if (style.flags & GHOSTTY_STYLE_FLAG_OVERLINE) line(0, t);
            auto underline = GHOSTTY_STYLE_UNDERLINE(style);
            if (underline == GHOSTTY_SGR_UNDERLINE_NONE) return;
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

        void drawCursor(bool focused)
        {
            auto r = cursorRect;
            if (r.right == 0) return;
            auto style = cursor.visual_style;
            if (!focused && style == GHOSTTY_CURSOR_STYLE_BLOCK) style = GHOSTTY_CURSOR_STYLE_BLOCK_HOLLOW;
            auto rgb = colors.cursor_has_value ? colors.cursor : colors.foreground;
            auto ink = color(rgb);
            if (style == GHOSTTY_CURSOR_STYLE_BLOCK) {
                fill(r, ink);
                glyph(r, coveredStyle, coveredText, color(rgb == colors.background ? colors.foreground : colors.background));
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

        void text()
        {
            check(ghostty_render_state_get(render, GHOSTTY_RENDER_STATE_DATA_CURSOR, &cursor));
            // A wrap spacer has no glyph, but the cursor can still land on it.
            if (cursor.visible && cursor.viewport_has_value) {
                if (cursor.wide_tail && cursor.viewport_x) --cursor.viewport_x;
                cursorRect = rect(cursor.viewport_x, cursor.viewport_y, cursor.wide_tail ? 2 : 1);
            }
            eachRow([&](uint32_t y) {
                GhosttyRow row;
                bool placeholders;
                check(ghostty_render_state_row_get(rows, GHOSTTY_RENDER_STATE_ROW_DATA_RAW, &row));
                check(ghostty_row_get(row, GHOSTTY_ROW_DATA_KITTY_VIRTUAL_PLACEHOLDER, &placeholders));
                uint32_t column = 0;
                while (ghostty_render_state_row_cells_next(cells)) {
                    auto x = column++;
                    auto wide = width();
                    if (wide == GHOSTTY_CELL_WIDE_SPACER_TAIL || wide == GHOSTTY_CELL_WIDE_SPACER_HEAD) continue;
                    auto style = get<GhosttyStyle>(GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_STYLE);
                    auto bounds = rect(x, y, wide == GHOSTTY_CELL_WIDE_WIDE ? 2 : 1);
                    bool covered = cursor.visible && cursor.viewport_has_value && x == cursor.viewport_x && y == cursor.viewport_y;
                    if (covered && wide == GHOSTTY_CELL_WIDE_WIDE) cursorRect = bounds;
                    if (style.flags & GHOSTTY_STYLE_FLAG_INVISIBLE) continue;
                    auto ink = color(resolve(true, style));
                    if (style.flags & GHOSTTY_STYLE_FLAG_FAINT) {
                        auto bg = color(resolve(false, style));
                        ink.r = (ink.r + bg.r) / 2;
                        ink.g = (ink.g + bg.g) / 2;
                        ink.b = (ink.b + bg.b) / 2;
                    }
                    auto cluster = grapheme();
                    if (placeholders && cluster.starts_with(L"\U0010eeee")) cluster.clear();
                    glyph(bounds, style, cluster, ink);
                    decorate(bounds, style, ink);
                    if (covered) {
                        coveredStyle = style;
                        coveredText = std::move(cluster);
                    }
                }
            });
        }

        void backgrounds(bool overImages)
        {
            eachRow([&](uint32_t y) {
                uint32_t x = 0, start = 0;
                auto previous = colors.background;
                bool painting = false;
                auto flush = [&] {
                    if (painting) fill(rect(start, y, x - start), color(previous));
                    start = x;
                };
                while (ghostty_render_state_row_cells_next(cells)) {
                    bool specified;
                    auto resolved = resolve(false, get<GhosttyStyle>(GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_STYLE), &specified);
                    bool paint = resolved != colors.background || (overImages && specified);
                    if (paint != painting || resolved != previous) {
                        flush();
                        previous = resolved;
                        painting = paint;
                    }
                    ++x;
                }
                flush();
            });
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

void RendererCore::paint(ID2D1Bitmap1* bitmap, const RenderSnapshot& snapshot)
{
    Painter painter{*this, snapshot.render, snapshot.geometry};
    check(ghostty_render_state_get(snapshot.render, GHOSTTY_RENDER_STATE_DATA_COLORS, &painter.colors));
    check(ghostty_render_state_row_iterator_new(nullptr, &painter.rows));
    check(ghostty_render_state_row_cells_new(nullptr, &painter.cells));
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
        context->Clear(color(painter.colors.background));
        drawImages(ImageLayer::BelowBackground);
        painter.backgrounds(snapshot.images.has(ImageLayer::BelowBackground));
        drawImages(ImageLayer::BelowText);
        painter.text();
        drawImages(ImageLayer::AboveText);
        painter.drawCursor(snapshot.focused);
    } catch (...) {
        // EndDraw can report device loss even if CPU-side painting failed first.
        auto hr = finish();
        if (deviceLost(hr, device.Get())) throw hr;
        throw;
    }
    checkHR(finish());
}
