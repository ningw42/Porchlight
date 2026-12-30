#pragma once
#include "Platform.h"

// Bind fallback to the same DirectWrite resources that measured the grid.
struct WindowsText {
    ComPtr<IDWriteFactory2> factory;
    ComPtr<IDWriteFontCollection> collection;
    explicit WindowsText(const Fonts& fonts);
    TextFallback systemFallback() const;

    template<class T> static ComPtr<T> optional(IUnknown* source)
    {
        ComPtr<T> result;
        auto hr = source->QueryInterface(IID_PPV_ARGS(result.Put()));
        if (hr != E_NOINTERFACE) checkHR(hr);
        return result;
    }
};
