#pragma once
#include "Platform.h"

// Bind fallback to the same DirectWrite resources that measured the grid.
struct WindowsText {
    ComPtr<IDWriteFactory2> factory;
    ComPtr<IDWriteFontCollection> collection;
    explicit WindowsText(const Fonts& fonts);
    TextFallback systemFallback() const;
};
