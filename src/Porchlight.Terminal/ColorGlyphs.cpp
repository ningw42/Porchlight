#include "ColorGlyphs.h"
#include "Fonts.h"
#include "Target.h"
#include "WindowsText.h"
#include <optional>

namespace text {
    namespace {
        constexpr auto paintTree = DWRITE_GLYPH_IMAGE_FORMATS_COLR_PAINT_TREE;
        const auto bitmaps = DWRITE_GLYPH_IMAGE_FORMATS_PNG | DWRITE_GLYPH_IMAGE_FORMATS_JPEG |
            DWRITE_GLYPH_IMAGE_FORMATS_TIFF | DWRITE_GLYPH_IMAGE_FORMATS_PREMULTIPLIED_B8G8R8A8;
        const auto formats = DWRITE_GLYPH_IMAGE_FORMATS_TRUETYPE | DWRITE_GLYPH_IMAGE_FORMATS_CFF |
            DWRITE_GLYPH_IMAGE_FORMATS_COLR | DWRITE_GLYPH_IMAGE_FORMATS_SVG | bitmaps;

        enum class LayerKind { Outline, Paint, Svg, Bitmap };

        LayerKind kind(const Glyphs& layer)
        {
            if (layer.format == paintTree) return LayerKind::Paint;
            if (layer.format == DWRITE_GLYPH_IMAGE_FORMATS_SVG) return LayerKind::Svg;
            if (layer.format & bitmaps) return LayerKind::Bitmap;
            return LayerKind::Outline;
        }

        D2D1_RECT_F transform(D2D1_RECT_F box, const D2D1::Matrix3x2F& matrix)
        {
            auto a = matrix.TransformPoint({box.left, box.top});
            auto b = matrix.TransformPoint({box.right, box.top});
            auto c = matrix.TransformPoint({box.left, box.bottom});
            auto d = matrix.TransformPoint({box.right, box.bottom});
            return {std::min({a.x, b.x, c.x, d.x}), std::min({a.y, b.y, c.y, d.y}),
                std::max({a.x, b.x, c.x, d.x}), std::max({a.y, b.y, c.y, d.y})};
        }

        // Ask Direct2D for the actual SVG/strike and its placement, not the
        // unrelated outline. A software DC target needs no window or D3D device.
        ComPtr<ID2D1DeviceContext4> imageContext()
        {
            ComPtr<ID2D1Factory> factory;
            ComPtr<ID2D1DCRenderTarget> target;
            ComPtr<ID2D1DeviceContext4> context;
            checkHR(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, factory.Put()));
            auto props = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_SOFTWARE,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96);
            checkHR(factory->CreateDCRenderTarget(&props, target.Put()));
            checkHR(target->QueryInterface(IID_PPV_ARGS(context.Put())));
            return context;
        }

        struct Translation {
            ComPtr<IDWriteFactory4> factory;
            ComPtr<ID2D1DeviceContext4> images;
            D2D1_RECT_F ink{};

            D2D1_RECT_F imageBounds(const Glyphs& layer, UINT16 index, D2D1_POINT_2F origin);
            D2D1_RECT_F layerBounds(const Glyphs& layer);
            std::vector<Glyphs> translate(IDWriteFactory8* modern, std::span<const Glyphs> parts);
        };

        D2D1_RECT_F Translation::imageBounds(const Glyphs& layer, UINT16 index, D2D1_POINT_2F origin)
        {
            if (!images) images = imageContext();
            auto context = images.Get();
            D2D1::Matrix3x2F placement;
            D2D1_RECT_F box;
            if (kind(layer) == LayerKind::Svg) {
                ComPtr<ID2D1CommandList> svg;
                checkHR(context->GetSvgGlyphImage(origin, layer.face.Get(), layer.em, index, FALSE,
                    nullptr, nullptr, nullptr, 0, &placement, svg.Put()));
                checkHR(context->GetImageLocalBounds(svg.Get(), &box));
            } else {
                ComPtr<ID2D1Image> bitmap;
                checkHR(context->GetColorBitmapGlyphImage(layer.format, origin, layer.face.Get(), layer.em,
                    index, FALSE, nullptr, 96, 96, &placement, bitmap.Put()));
                checkHR(context->GetImageLocalBounds(bitmap.Get(), &box));
            }
            return transform(box, placement);
        }

        D2D1_RECT_F outline(IDWriteFontFace* face, UINT16 index)
        {
            DWRITE_FONT_METRICS font;
            DWRITE_GLYPH_METRICS glyph;
            face->GetMetrics(&font);
            checkHR(face->GetDesignGlyphMetrics(&index, 1, &glyph));
            return designInk(glyph, 1.f / font.designUnitsPerEm);
        }

        // A COLR v1 clip box is optional. Without it, follow geometry and
        // transforms in em space; gradients and fills add no new bounds.
        D2D1_RECT_F paintBounds(IDWriteFontFace* face, IDWritePaintReader* reader, const DWRITE_PAINT_ELEMENT& node)
        {
            const auto& p = node.paint;
            UINT32 children = 1;
            switch (node.paintType) {
            case DWRITE_PAINT_TYPE_SOLID_GLYPH: return outline(face, UINT16(p.solidGlyph.glyphIndex));
            case DWRITE_PAINT_TYPE_GLYPH: return outline(face, UINT16(p.glyph.glyphIndex));
            case DWRITE_PAINT_TYPE_COLOR_GLYPH:
                if (p.colorGlyph.clipBox.right > p.colorGlyph.clipBox.left) return p.colorGlyph.clipBox;
                break;
            case DWRITE_PAINT_TYPE_TRANSFORM: break;
            case DWRITE_PAINT_TYPE_LAYERS: children = p.layers.childCount; break;
            case DWRITE_PAINT_TYPE_COMPOSITE: children = 2; break;
            default: return {};
            }
            D2D1_RECT_F bounds{};
            for (UINT32 i = 0; i < children; ++i) {
                DWRITE_PAINT_ELEMENT child;
                checkHR(i ? reader->MoveToNextSibling(&child) : reader->MoveToFirstChild(&child));
                include(bounds, paintBounds(face, reader, child));
            }
            if (children) checkHR(reader->MoveToParent());
            if (node.paintType != DWRITE_PAINT_TYPE_TRANSFORM) return bounds;
            const auto& m = p.transform;
            return transform(bounds, {m.m11, m.m12, m.m21, m.m22, m.dx, m.dy});
        }

        D2D1_RECT_F Translation::layerBounds(const Glyphs& layer)
        {
            auto run = layer.run();
            std::vector<D2D1_POINT_2F> origins(run.glyphCount);
            checkHR(factory->ComputeGlyphOrigins(&run, layer.origin, origins.data()));
            ComPtr<IDWritePaintReader> reader;
            if (kind(layer) == LayerKind::Paint) {
                ComPtr<IDWriteFontFace7> face;
                checkHR(run.fontFace->QueryInterface(IID_PPV_ARGS(face.Put())));
                checkHR(face->CreatePaintReader(paintTree, DWRITE_PAINT_FEATURE_LEVEL_COLR_V1, reader.Put()));
            }
            D2D1_RECT_F bounds{};
            for (UINT32 i = 0; i < run.glyphCount; ++i) {
                auto index = run.glyphIndices[i];
                auto origin = origins[i];
                if (kind(layer) == LayerKind::Bitmap || kind(layer) == LayerKind::Svg) {
                    include(bounds, imageBounds(layer, index, origin));
                    continue;
                }
                D2D1_RECT_F box;
                if (reader) {
                    DWRITE_PAINT_ELEMENT root;
                    checkHR(reader->SetCurrentGlyph(index, &root, &box));
                    if (box.right <= box.left) box = paintBounds(run.fontFace, reader.Get(), root);
                } else box = outline(run.fontFace, index);
                include(bounds, transform(box, {layer.em, 0, 0, layer.em, origin.x, origin.y}));
            }
            return bounds;
        }

        struct ColorScope {
            ID2D1DeviceContext* context;
            D2D1_TEXT_ANTIALIAS_MODE textMode;
            D2D1_ANTIALIAS_MODE geometryMode;
            bool dim;

            ColorScope(ID2D1DeviceContext* context, bool dim) : context(context),
                textMode(context->GetTextAntialiasMode()), geometryMode(context->GetAntialiasMode()), dim(dim)
            {
                context->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
                context->SetAntialiasMode(D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
                // The physical owner/range clip is already on the stack.
                if (dim) context->PushLayer(D2D1::LayerParameters1(D2D1::InfiniteRect(), nullptr,
                    D2D1_ANTIALIAS_MODE_ALIASED, D2D1::Matrix3x2F::Identity(), 0.5f), nullptr);
            }
            ~ColorScope()
            {
                if (dim) context->PopLayer();
                context->SetAntialiasMode(geometryMode);
                context->SetTextAntialiasMode(textMode);
            }
        };

        // The entire enumerator result, including glyph arrays, expires on MoveNext.
        Glyphs copyLayer(const DWRITE_COLOR_GLYPH_RUN1& layer)
        {
            const auto& run = layer.glyphRun;
            Glyphs copy{};
            checkHR(run.fontFace->QueryInterface(IID_PPV_ARGS(copy.face.Put())));
            copy.em = run.fontEmSize;
            copy.indices.assign(run.glyphIndices, run.glyphIndices + run.glyphCount);
            if (run.glyphAdvances) copy.advances.assign(run.glyphAdvances, run.glyphAdvances + run.glyphCount);
            if (run.glyphOffsets) copy.offsets.assign(run.glyphOffsets, run.glyphOffsets + run.glyphCount);
            copy.level = UINT8(run.bidiLevel);
            copy.origin = {layer.baselineOriginX, layer.baselineOriginY};
            copy.format = layer.glyphImageFormat;
            if (kind(copy) == LayerKind::Outline && layer.paletteIndex != DWRITE_NO_PALETTE_INDEX)
                copy.paletteColor = layer.runColor;
            return copy;
        }

        std::vector<Glyphs> Translation::translate(IDWriteFactory8* modern, std::span<const Glyphs> parts)
        {
            std::vector<Glyphs> layers;
            for (const auto& part : parts) {
                auto run = part.run();
                auto origin = part.origin;
                ComPtr<IDWriteColorGlyphRunEnumerator1> enumerator;
                auto hr = modern ? modern->TranslateColorGlyphRun(origin, &run, nullptr, formats | paintTree,
                    DWRITE_PAINT_FEATURE_LEVEL_COLR_V1, DWRITE_MEASURING_MODE_NATURAL, nullptr, 0, enumerator.Put()) :
                    factory->TranslateColorGlyphRun(origin, &run, nullptr, formats,
                        DWRITE_MEASURING_MODE_NATURAL, nullptr, 0, enumerator.Put());
                if (hr == DWRITE_E_NOCOLOR) {
                    // An entirely monochrome translation needs no second copy.
                    if (!layers.empty()) layers.push_back(part);
                    continue;
                }
                checkHR(hr);
                if (layers.empty()) layers.assign(parts.data(), &part);
                for (;;) {
                    BOOL more;
                    checkHR(enumerator->MoveNext(&more));
                    if (!more) break;
                    const DWRITE_COLOR_GLYPH_RUN1* layer;
                    checkHR(enumerator->GetCurrentRun(&layer));
                    layers.push_back(copyLayer(*layer));
                }
            }
            for (const auto& layer : layers) include(ink, layerBounds(layer));
            return layers;
        }
    }

    void prepareColor(IDWriteFactory* factory, Shaped& shaped)
    {
        Translation translation;
        checkHR(factory->QueryInterface(IID_PPV_ARGS(translation.factory.Put())));
        auto modern = WindowsText::optional<IDWriteFactory8>(factory);
        auto legacy = translation.translate(nullptr, shaped.parts);
        if (modern) shaped.paint = translation.translate(modern.Get(), shaped.parts);
        if (!legacy.empty()) shaped.parts = std::move(legacy);
        else if (!shaped.paint.empty()) include(translation.ink, shaped.ink); // Legacy draws the original outlines.
        if (translation.ink.right > translation.ink.left) shaped.ink = translation.ink;
    }

    void drawColor(RendererCore& core, const Shaped& shaped, Ink ink)
    {
        auto paint = paintContext(core.context.Get());
        auto modern = paint && paint->GetPaintFeatureLevel() >= DWRITE_PAINT_FEATURE_LEVEL_COLR_V1;
        ComPtr<ID2D1DeviceContext4> context;
        checkHR(core.context->QueryInterface(IID_PPV_ARGS(context.Put())));
        const auto& layers = modern && !shaped.paint.empty() ? shaped.paint : shaped.parts;
        bool colored = std::ranges::any_of(layers, [](const Glyphs& layer) {
            return layer.paletteColor || kind(layer) != LayerKind::Outline;
        });
        std::optional<ColorScope> guard;
        if (colored) guard.emplace(context.Get(), ink.faint);
        // Foreground-referenced paint gets the midpoint once, not again under the composite.
        auto foreground = colored && ink.faint ? ink.foreground : ink.resolved();
        for (const auto& layer : layers) {
            auto run = layer.run();
            auto origin = layer.origin;
            core.brush->SetColor(layer.paletteColor.value_or(foreground));
            switch (kind(layer)) {
            case LayerKind::Paint:
                paint->DrawPaintGlyphRun(origin, &run, core.brush.Get());
                break;
            case LayerKind::Svg:
                context->DrawSvgGlyphRun(origin, &run, core.brush.Get());
                break;
            case LayerKind::Bitmap:
                context->DrawColorBitmapGlyphRun(layer.format, origin, &run, DWRITE_MEASURING_MODE_NATURAL,
                    D2D1_COLOR_BITMAP_GLYPH_SNAP_OPTION_DISABLE);
                break;
            case LayerKind::Outline:
                context->DrawGlyphRun(origin, &run, core.brush.Get(), DWRITE_MEASURING_MODE_NATURAL);
                break;
            }
        }
        core.brush->SetColor(ink.resolved());
    }
}
