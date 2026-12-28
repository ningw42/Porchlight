#pragma once
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <dwrite.h>
#include <wrl/client.h>
#include <cstdint>
#include <memory>

using Microsoft::WRL::ComPtr;

inline void checkHR(HRESULT hr)
{
    if (FAILED(hr)) throw hr;
}

// The first member of each owner, destroyed after all of its other resources.
struct GraphicsLifetime {
    enum Kind { Surface, Target };
    explicit GraphicsLifetime(Kind kind);
    ~GraphicsLifetime();
    GraphicsLifetime(const GraphicsLifetime&) = delete;
    GraphicsLifetime& operator=(const GraphicsLifetime&) = delete;

    Kind kind;
    uint64_t identity;
};

struct Fonts {
    ComPtr<IDWriteFactory> factory;
    ComPtr<IDWriteTextFormat> faces[2][2]; // bold, italic
};

struct CellGeometry {
    uint32_t width, height;
    float baseline, underline, underlineThickness, strike, strikeThickness;
    float barWidth, underlineHeight, hollowStroke;
    float scaleX, scaleY;
    std::shared_ptr<const Fonts> fonts;
};

CellGeometry measure(float scaleX, float scaleY, uint32_t explicitHeight = 0);
