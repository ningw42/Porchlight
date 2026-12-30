#include "Target.h"
#include "Fonts.h"
#include "WindowsText.h"
#include "TextCache.h"
#include <algorithm>
#include <array>
#include <cmath>
#include <mutex>

namespace {
    uint64_t nextFontIdentity; // Serialized by resources, including across graphics lifetimes.

    void measureFace(Fonts::Face& result, IDWriteFontFamily* family, DWRITE_FONT_WEIGHT weight,
        DWRITE_FONT_STYLE style, float em)
    {
        ComPtr<IDWriteFont> font;
        checkHR(family->GetFirstMatchingFont(weight, DWRITE_FONT_STRETCH_NORMAL, style, font.Put()));
        checkHR(font->CreateFontFace(result.face.Put()));
        DWRITE_FONT_METRICS metrics;
        result.face->GetMetrics(&metrics);
        constexpr UINT32 count = Fonts::asciiCount;
        UINT32 codes[count];
        UINT16 glyphs[count];
        DWRITE_GLYPH_METRICS bounds[count];
        for (UINT32 i = 0; i < count; ++i) codes[i] = Fonts::firstAscii + i;
        checkHR(result.face->GetGlyphIndices(codes, count, glyphs));
        checkHR(result.face->GetDesignGlyphMetrics(glyphs, count, bounds));
        for (UINT32 i = 0; i < count; ++i)
            result.ascii[i] = {glyphs[i], designInk(bounds[i], em / metrics.designUnitsPerEm)};
    }

    struct FontMetricsCache {
        struct Entry {
            FontRequest key;
            CellGeometry geometry{};
        };

        ComPtr<IDWriteFactory> factory = createWriteFactory();
        std::shared_ptr<text::ShapeCache> shapes = std::make_shared<text::ShapeCache>();
        std::array<Entry, 8> entries{};
        size_t next{};

        CellGeometry at(FontRequest& request)
        {
            auto& font = request.font;
            // ABI v3 accepts 1000; DirectWrite rejects weights outside 1..999.
            font.weight = std::min<uint16_t>(font.weight, 999);
            auto collection = systemFontCollection(factory.Get());
            const wchar_t* candidates[]{font.family.c_str(), L"Cascadia Mono", L"Consolas", L"Courier New"};
            const size_t first = font.family.empty() ? 1 : 0;
            for (size_t i = first; i < std::size(candidates); ++i) {
                auto name = candidates[i];
                if (i != first && sameFamily(candidates[first], name)) continue;
                UINT32 index;
                BOOL exists;
                checkHR(collection->FindFamilyName(name, &index, &exists));
                if (!exists) continue;
                if (i != 0) font.family = name;
                auto result = getOrMeasure(request, collection, index);
                // A cached face may be an exact match for a different request.
                result.fallback = i != first;
                return result;
            }
            throw HRESULT(DWRITE_E_NOFONT);
        }

        CellGeometry getOrMeasure(const FontRequest& request, const ComPtr<IDWriteFontCollection>& collection, UINT32 index)
        {
            ComPtr<IUnknown> identity;
            checkHR(collection->QueryInterface(IID_PPV_ARGS(identity.Put())));
            for (const auto& entry : entries)
                if (entry.key == request && entry.geometry.fonts &&
                    entry.geometry.fonts->collectionIdentity.Get() == identity.Get()) return entry.geometry;

            const auto& [font, scaleX, scaleY, explicitHeight] = request;
            ComPtr<IDWriteFontFamily> family;
            checkHR(collection->GetFontFamily(index, family.Put()));
            auto fonts = std::make_shared<Fonts>();
            fonts->factory = factory;
            fonts->collection = collection;
            fonts->collectionIdentity = std::move(identity);
            fonts->identity = ++nextFontIdentity;
            fonts->cache = shapes;
            fonts->family = font.family;
            fonts->emSizePx = font.sizeDip * scaleY;
            fonts->weights[0] = DWRITE_FONT_WEIGHT(font.weight);
            fonts->weights[1] = DWRITE_FONT_WEIGHT(std::max<int>(700, font.weight));
            for (int bold : {0, 1})
                for (int italic : {0, 1})
                    measureFace(fonts->primary[bold][italic], family.Get(), fonts->weights[bold],
                        italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL, fonts->emSizePx);
            auto face = fonts->primary[0][0].face.Get();
            DWRITE_FONT_METRICS metrics;
            face->GetMetrics(&metrics);
            UINT32 zero = '0';
            UINT16 glyph;
            checkHR(face->GetGlyphIndices(&zero, 1, &glyph));
            DWRITE_GLYPH_METRICS gm;
            checkHR(face->GetDesignGlyphMetrics(&glyph, 1, &gm));
            const float advance = float(gm.advanceWidth) / metrics.designUnitsPerEm;
            const float unit = fonts->emSizePx / metrics.designUnitsPerEm;
            const float width = std::max(1.f, std::ceil(font.sizeDip * scaleX * advance));
            const float height = explicitHeight ? float(explicitHeight) :
                std::max(1.f, std::ceil(unit * (metrics.ascent + metrics.descent + metrics.lineGap)));
            const float baseline = std::round((height + unit * (metrics.ascent - metrics.descent)) / 2);
            auto pixels = [](float value) { return std::max(1.f, std::round(value)); };
            CellGeometry geometry{uint32_t(width), uint32_t(height), baseline,
                baseline - std::round(unit * metrics.underlinePosition), pixels(unit * metrics.underlineThickness),
                baseline - std::round(unit * metrics.strikethroughPosition), pixels(unit * metrics.strikethroughThickness),
                pixels(2 * scaleX), pixels(2 * scaleY), pixels(scaleX), scaleX, scaleY, fonts};
            entries[next++ % entries.size()] = {request, geometry};
            return geometry;
        }
    };

    std::mutex resources;
    uint64_t nextIdentity, liveSurfaces, liveTargets;
    std::unique_ptr<FontMetricsCache> cache;
    std::shared_ptr<RendererCore> slots[2];
    uint64_t generation;
}

GraphicsLifetime::GraphicsLifetime(Kind kind) : kind(kind)
{
    std::lock_guard lock(resources);
    identity = kind == Surface ? ++nextIdentity : 0;
    ++(kind == Surface ? liveSurfaces : liveTargets);
}

GraphicsLifetime::~GraphicsLifetime()
{
    std::lock_guard lock(resources);
    --(kind == Surface ? liveSurfaces : liveTargets);
    if (!liveSurfaces && !liveTargets) {
        for (auto& slot : slots) slot.reset();
        cache.reset();
    }
}

std::shared_ptr<RendererCore> renderer(uint32_t driver)
{
    std::lock_guard lock(resources);
    auto& slot = slots[driver];
    if (slot) {
        if (SUCCEEDED(slot->lossReason())) return slot;
        // A fresh target can discover removal before an old lease draws again.
        std::lock_guard gpu(slot->gpuMutex);
        slot->imageCache.clear();
    }
    if (driver == PT_DRIVER_AUTO) {
        try {
            return slot = std::make_shared<RendererCore>(D3D_DRIVER_TYPE_HARDWARE, ++generation);
        } catch (HRESULT) {
            // The adapter may not support the whole D3D/D2D path.
        }
    }
    return slot = std::make_shared<RendererCore>(D3D_DRIVER_TYPE_WARP, ++generation);
}

WindowsText::WindowsText(const Fonts& fonts) : collection(fonts.collection)
{
    checkHR(fonts.factory->QueryInterface(IID_PPV_ARGS(factory.Put())));
}

TextFallback WindowsText::systemFallback() const
{
    TextFallback result{{}, L"Segoe UI Emoji", L"Segoe UI Symbol"};
    checkHR(factory->GetSystemFontFallback(result.mapping.Put()));
    return result;
}

CellGeometry measure(FontRequest request)
{
    std::lock_guard lock(resources);
    if (!cache) cache = std::make_unique<FontMetricsCache>();
    return cache->at(request);
}
