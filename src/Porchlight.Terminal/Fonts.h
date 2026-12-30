#pragma once
#include "Graphics.h"
#include <dcommon.h>
#include <array>

namespace text { class ShapeCache; }

// DirectWrite implementation detail shared by measurement and shaping.
struct Fonts {
    struct Glyph {
        UINT16 index;
        D2D1_RECT_F ink;
    };
    static constexpr UINT32 firstAscii = 0x21, asciiCount = 0x7e - firstAscii + 1;
    struct Face {
        ComPtr<IDWriteFontFace> face;
        std::array<Glyph, asciiCount> ascii;
    };

    ComPtr<IDWriteFactory> factory;
    ComPtr<IDWriteFontCollection> collection;
    ComPtr<IUnknown> collectionIdentity;
    uint64_t identity;
    std::weak_ptr<text::ShapeCache> cache;
    std::wstring family;
    DWRITE_FONT_WEIGHT weights[2];
    float emSizePx;
    Face primary[2][2]; // bold, italic
};

inline D2D1_RECT_F designInk(const DWRITE_GLYPH_METRICS& m, float unit)
{
    return {m.leftSideBearing * unit, (m.topSideBearing - m.verticalOriginY) * unit,
        (float(m.advanceWidth) - m.rightSideBearing) * unit,
        (float(m.advanceHeight) - m.verticalOriginY - m.bottomSideBearing) * unit};
}
