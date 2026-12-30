#include "WicPng.h"
#include <wincodec.h>
#include <zlib.h>
#include <cstring>

namespace {
    uint32_t readBigEndian(const uint8_t* p)
    {
        return uint32_t(p[0]) << 24 | uint32_t(p[1]) << 16 | uint32_t(p[2]) << 8 | p[3];
    }

    // WIC can return S_OK for truncated IDATs and bad checksums. Verify the
    // chunks and the single zlib stream without retaining a second image.
    bool validPngChunks(std::span<const uint8_t> chunks, uint64_t maxFilteredBytes)
    {
        z_stream stream{};
        if (inflateInit(&stream) != Z_OK) return false;
        std::unique_ptr<z_stream, decltype(&inflateEnd)> cleanup(&stream, inflateEnd);
        uint8_t scratch[16384];
        int status = Z_OK;
        while (chunks.size() >= 12) {
            const auto len = readBigEndian(chunks.data());
            if (len > chunks.size() - 12) return false;
            auto chunk = chunks.subspan(4, 4 + len); // type + data
            if (crc32(0, chunk.data(), 4 + len) != readBigEndian(chunks.data() + 8 + len)) return false;
            chunks = chunks.subspan(12 + len);
            if (!std::memcmp(chunk.data(), "IEND", 4)) return !len && chunks.empty() && status == Z_STREAM_END;
            if (std::memcmp(chunk.data(), "IDAT", 4)) continue;

            stream.next_in = chunk.data() + 4;
            stream.avail_in = len;
            while (stream.avail_in) {
                if (status == Z_STREAM_END) return false;
                stream.next_out = scratch;
                stream.avail_out = sizeof scratch;
                status = inflate(&stream, Z_NO_FLUSH);
                if ((status != Z_OK && status != Z_STREAM_END) || stream.total_out > maxFilteredBytes) return false;
            }
        }
        return false;
    }
}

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
    // At most 16-bit RGBA plus one filter byte per row per Adam7 pass.
    if (!validPngChunks(png.subspan(8), (stride * 2 + 7) * height)) return false;

    ComPtr<IWICFormatConverter> converter;
    checkHR(factory->CreateFormatConverter(converter.Put()));
    checkHR(converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppRGBA, WICBitmapDitherTypeNone,
        nullptr, 0, WICBitmapPaletteTypeCustom));
    auto pixels = output.allocate(output.context, bytes);
    if (!pixels) return false;
    checkHR(converter->CopyPixels(nullptr, UINT(stride), bytes, pixels));
    out = {width, height, pixels, bytes};
    return true;
} catch (HRESULT) {
    return false;
}
