#include "Target.h"
#include <algorithm>
#include <array>
#include <cmath>
#include <mutex>

namespace {
    constexpr float em = 14;

    struct FontMetricsCache {
        ComPtr<IDWriteFactory> factory;
        const wchar_t* family{};
        DWRITE_FONT_METRICS metrics{};
        float advance = 0.5f;
        // Share formats across simultaneous DPI scales without retaining
        // every fractional scale or explicit height ever requested.
        std::array<CellGeometry, 8> entries{};
        size_t next{};

        FontMetricsCache()
        {
            checkHR(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
                reinterpret_cast<IUnknown**>(factory.Put())));
            ComPtr<IDWriteFontCollection> collection;
            checkHR(factory->GetSystemFontCollection(collection.Put()));
            for (auto name : {L"Cascadia Mono", L"Consolas", L"Courier New"}) {
                UINT32 index;
                BOOL exists;
                checkHR(collection->FindFamilyName(name, &index, &exists));
                if (!exists) continue;
                family = name;
                ComPtr<IDWriteFontFamily> fonts;
                ComPtr<IDWriteFont> regular;
                ComPtr<IDWriteFontFace> face;
                checkHR(collection->GetFontFamily(index, fonts.Put()));
                checkHR(fonts->GetFirstMatchingFont(DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_STRETCH_NORMAL,
                    DWRITE_FONT_STYLE_NORMAL, regular.Put()));
                checkHR(regular->CreateFontFace(face.Put()));
                face->GetMetrics(&metrics);
                UINT32 zero = '0';
                UINT16 glyph;
                checkHR(face->GetGlyphIndices(&zero, 1, &glyph));
                if (glyph) {
                    DWRITE_GLYPH_METRICS gm;
                    checkHR(face->GetDesignGlyphMetrics(&glyph, 1, &gm));
                    advance = float(gm.advanceWidth) / metrics.designUnitsPerEm;
                }
                return;
            }
            throw PT_RENDER_FAILED;
        }

        CellGeometry at(float x, float y, uint32_t explicitHeight)
        {
            const float unit = em * y / metrics.designUnitsPerEm;
            const float width = std::max(1.f, std::ceil(em * x * advance));
            const float height = explicitHeight ? float(explicitHeight) :
                std::max(1.f, std::ceil(unit * (metrics.ascent + metrics.descent + metrics.lineGap)));
            for (const auto& entry : entries)
                if (entry.scaleX == x && entry.scaleY == y && float(entry.height) == height) return entry;
            const float baseline = std::round((height + unit * (metrics.ascent - metrics.descent)) / 2);
            auto pixels = [](float value) { return std::max(1.f, std::round(value)); };
            auto fonts = std::make_shared<Fonts>();
            fonts->factory = factory;
            for (int bold : {0, 1}) {
                for (int italic : {0, 1}) {
                    auto& format = fonts->faces[bold][italic];
                    checkHR(factory->CreateTextFormat(family, nullptr,
                        bold ? DWRITE_FONT_WEIGHT_BOLD : DWRITE_FONT_WEIGHT_NORMAL,
                        italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL,
                        DWRITE_FONT_STRETCH_NORMAL, em * y, L"", format.Put()));
                    checkHR(format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP));
                    checkHR(format->SetLineSpacing(DWRITE_LINE_SPACING_METHOD_UNIFORM, height, baseline));
                }
            }
            auto& entry = entries[next++ % entries.size()];
            entry = {uint32_t(width), uint32_t(height),
                baseline - std::round(unit * metrics.underlinePosition), pixels(unit * metrics.underlineThickness),
                baseline - std::round(unit * metrics.strikethroughPosition), pixels(unit * metrics.strikethroughThickness),
                pixels(2 * x), pixels(2 * y), pixels(x), x, y, fonts};
            return entry;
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
    if (slot && SUCCEEDED(slot->lossReason())) return slot;
    if (driver == PT_DRIVER_AUTO) {
        try {
            return slot = std::make_shared<RendererCore>(D3D_DRIVER_TYPE_HARDWARE, ++generation);
        } catch (HRESULT) {
            // The adapter may not support the whole D3D/D2D path.
        }
    }
    return slot = std::make_shared<RendererCore>(D3D_DRIVER_TYPE_WARP, ++generation);
}

CellGeometry measure(float scaleX, float scaleY, uint32_t explicitHeight)
{
    std::lock_guard lock(resources);
    if (!cache) cache = std::make_unique<FontMetricsCache>();
    return cache->at(scaleX, scaleY, explicitHeight);
}
