#include "Target.h"
#include "Platform.h"
#include <algorithm>
#include <array>
#include <cmath>
#include <mutex>

namespace {
    struct FontMetricsCache {
        struct Entry {
            FontRequest key;
            CellGeometry geometry{};
        };

        ComPtr<IDWriteFactory> factory = createWriteFactory();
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
                auto result = getOrMeasure(request, collection.Get(), index);
                // A cached face may be an exact match for a different request.
                result.fallback = i != first;
                return result;
            }
            throw HRESULT(DWRITE_E_NOFONT);
        }

        CellGeometry getOrMeasure(const FontRequest& request, IDWriteFontCollection* collection, UINT32 index)
        {
            for (const auto& entry : entries)
                if (entry.geometry.fonts && entry.key == request) return entry.geometry;

            const auto& [font, scaleX, scaleY, explicitHeight] = request;
            ComPtr<IDWriteFontFamily> family;
            ComPtr<IDWriteFont> regular;
            ComPtr<IDWriteFontFace> face;
            checkHR(collection->GetFontFamily(index, family.Put()));
            checkHR(family->GetFirstMatchingFont(DWRITE_FONT_WEIGHT(font.weight), DWRITE_FONT_STRETCH_NORMAL,
                DWRITE_FONT_STYLE_NORMAL, regular.Put()));
            checkHR(regular->CreateFontFace(face.Put()));
            DWRITE_FONT_METRICS metrics;
            face->GetMetrics(&metrics);
            UINT32 zero = '0';
            UINT16 glyph;
            checkHR(face->GetGlyphIndices(&zero, 1, &glyph));
            DWRITE_GLYPH_METRICS gm;
            checkHR(face->GetDesignGlyphMetrics(&glyph, 1, &gm));
            const float advance = float(gm.advanceWidth) / metrics.designUnitsPerEm;
            const float em = font.sizeDip;
            const float unit = em * scaleY / metrics.designUnitsPerEm;
            const float width = std::max(1.f, std::ceil(em * scaleX * advance));
            const float height = explicitHeight ? float(explicitHeight) :
                std::max(1.f, std::ceil(unit * (metrics.ascent + metrics.descent + metrics.lineGap)));
            const float baseline = std::round((height + unit * (metrics.ascent - metrics.descent)) / 2);
            auto pixels = [](float value) { return std::max(1.f, std::round(value)); };
            auto fonts = std::make_shared<Fonts>();
            fonts->factory = factory;
            for (int bold : {0, 1}) {
                for (int italic : {0, 1}) {
                    auto& format = fonts->faces[bold][italic];
                    auto weight = bold ? std::max<int>(700, font.weight) : font.weight;
                    checkHR(factory->CreateTextFormat(font.family.c_str(), collection, DWRITE_FONT_WEIGHT(weight),
                        italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL,
                        DWRITE_FONT_STRETCH_NORMAL, em * scaleY, L"", format.Put()));
                    checkHR(format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP));
                    checkHR(format->SetLineSpacing(DWRITE_LINE_SPACING_METHOD_UNIFORM, height, baseline));
                }
            }
            CellGeometry geometry{uint32_t(width), uint32_t(height),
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

CellGeometry measure(FontRequest request)
{
    std::lock_guard lock(resources);
    if (!cache) cache = std::make_unique<FontMetricsCache>();
    return cache->at(request);
}
