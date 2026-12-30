#include "WindowsText.h"
#include "WicPng.h"

bool decodePng(const uint8_t* data, size_t len, PngDecodeLimits limits,
    PngOutputBuffer output, DecodedPng& out) noexcept
{
    return decodeWicPng({data, len}, limits, output, out);
}

GpuBitmapCachePolicy gpuBitmapCachePolicy() noexcept
{
    return {64 * 1024 * 1024, 256};
}

ComPtr<ID2D1Bitmap1> createImageBitmap(ID3D11Device*, ID2D1DeviceContext* context,
    uint32_t width, uint32_t height, const uint8_t* premulBgra, uint32_t stride)
{
    ComPtr<ID2D1Bitmap1> bitmap;
    auto props = D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
        D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED));
    checkHR(context->CreateBitmap({width, height}, premulBgra, stride, &props, bitmap.Put()));
    return bitmap;
}

TextCachePolicy textCachePolicy() noexcept
{
    return defaultTextBudget;
}

TextFallback textFallback(const Fonts& fonts)
{
    return WindowsText(fonts).systemFallback();
}

ComPtr<ID2D1DeviceContext7> paintContext(ID2D1DeviceContext* context)
{
    return WindowsText::optional<ID2D1DeviceContext7>(context);
}

ComPtr<IDWriteFactory> createWriteFactory()
{
    ComPtr<IDWriteFactory> factory;
    checkHR(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
        reinterpret_cast<IUnknown**>(factory.Put())));
    return factory;
}

ComPtr<IDWriteFontCollection> systemFontCollection(IDWriteFactory* factory)
{
    ComPtr<IDWriteFontCollection> collection;
    checkHR(factory->GetSystemFontCollection(collection.Put()));
    return collection;
}

ComPtr<ID3D11Device> createDevice(D3D_DRIVER_TYPE type)
{
    ComPtr<ID3D11Device> device;
    checkHR(D3D11CreateDevice(nullptr, type, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr, 0, D3D11_SDK_VERSION, device.Put(), nullptr, nullptr));
    return device;
}

HRESULT deviceRemovedReason(ID3D11Device* device)
{
    return device->GetDeviceRemovedReason();
}

ComPtr<IDWriteRenderingParams> textPreferences(IDWriteFactory* factory)
{
    ComPtr<IDWriteRenderingParams> params;
    // No usable desktop preferences: let Direct2D supply grayscale defaults.
    if (FAILED(factory->CreateRenderingParams(params.Put()))) return {};
    return params;
}
