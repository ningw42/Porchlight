#pragma once
#include "Graphics.h"
#include <d3d11.h>

struct PngDecodeLimits {
    uint32_t maxWidth;
    uint32_t maxHeight;
    size_t maxBytes;
};

struct PngOutputBuffer {
    void* context;
    // Called at most once. The caller owns the allocation even on failure.
    uint8_t* (*allocate)(void* context, size_t byteLen) noexcept;
};

struct DecodedPng {
    uint32_t width{};
    uint32_t height{};
    uint8_t* rgba{}; // Top-down, tightly packed straight RGBA.
    size_t byteLen{};
};

bool decodePng(const uint8_t* data, size_t len, PngDecodeLimits limits,
    PngOutputBuffer output, DecodedPng& out) noexcept;

ComPtr<IDWriteFactory> createWriteFactory();
ComPtr<IDWriteFontCollection> systemFontCollection(IDWriteFactory* factory);
ComPtr<ID3D11Device> createDevice(D3D_DRIVER_TYPE type);
HRESULT deviceRemovedReason(ID3D11Device* device);
ComPtr<IDWriteRenderingParams> textPreferences(IDWriteFactory* factory);
