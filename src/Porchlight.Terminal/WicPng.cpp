#include "WicPng.h"
#include <wincodec.h>
#include <cstring>

bool decodeWicPng(std::span<const uint8_t> png, PngDecodeLimits limits,
    PngOutputBuffer output, DecodedPng& out) noexcept try
{
    if (png.size() < 8 || png.size() > UINT32_MAX) return false;

    // A caller-owned STA is usable as-is. Release all WIC interfaces before
    // balancing a successful initialization (including an existing MTA).
    struct Apartment {
        HRESULT result{CoInitializeEx(nullptr, COINIT_MULTITHREADED)};
        ~Apartment() { if (result == S_OK || result == S_FALSE) CoUninitialize(); }
    } apartment;
    if (FAILED(apartment.result) && apartment.result != RPC_E_CHANGED_MODE) return false;

    ComPtr<IWICImagingFactory> factory;
    checkHR(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(factory.Put())));
    ComPtr<IWICStream> stream;
    checkHR(factory->CreateStream(stream.Put()));
    checkHR(stream->InitializeFromMemory(const_cast<BYTE*>(png.data()), DWORD(png.size())));
    ComPtr<IWICBitmapDecoder> decoder;
    checkHR(factory->CreateDecoder(GUID_ContainerFormatPng, &GUID_VendorMicrosoftBuiltIn, decoder.Put()));
    checkHR(decoder->Initialize(stream.Get(), WICDecodeMetadataCacheOnDemand));
    ComPtr<IWICBitmapFrameDecode> frame;
    checkHR(decoder->GetFrame(0, frame.Put()));
    UINT width, height;
    checkHR(frame->GetSize(&width, &height));
    if (!width || width > limits.maxWidth || !height || height > limits.maxHeight) return false;
    const uint64_t stride = uint64_t(width) * 4;
    if (stride > UINT32_MAX || stride * height > limits.maxBytes || stride * height > UINT32_MAX) return false;
    const auto bytes = UINT(stride * height);

    ComPtr<IWICFormatConverter> converter;
    checkHR(factory->CreateFormatConverter(converter.Put()));
    checkHR(converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppRGBA, WICBitmapDitherTypeNone,
        nullptr, 0, WICBitmapPaletteTypeCustom));
    auto pixels = output.allocate(output.context, bytes);
    if (!pixels) return false;
    // WIC can report success for partial image data. Never publish unwritten heap bytes.
    std::memset(pixels, 0, bytes);
    checkHR(converter->CopyPixels(nullptr, UINT(stride), bytes, pixels));
    out = {width, height, pixels, bytes};
    return true;
} catch (HRESULT) {
    return false;
}
