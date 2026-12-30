#include "Platform.h"
#include "WicPng.h"

bool decodePng(const uint8_t* data, size_t len, PngDecodeLimits limits,
    PngOutputBuffer output, DecodedPng& out) noexcept
{
    return decodeWicPng({data, len}, limits, output, out);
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
