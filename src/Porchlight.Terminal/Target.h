#pragma once
#include "Native.h"
#include "Platform.h"
#include <dxgi1_2.h>
#include <d2d1_1.h>
#include <atomic>
#include <mutex>

inline bool deviceLost(HRESULT hr, ID3D11Device* device)
{
    return hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET ||
        hr == DXGI_ERROR_DRIVER_INTERNAL_ERROR ||
        (hr == D2DERR_RECREATE_TARGET && device && FAILED(device->GetDeviceRemovedReason()));
}

struct PreparedText {
    struct Data;
    std::shared_ptr<const Data> data;
};

PreparedText prepareText(const RenderSnapshot& snapshot);

struct RendererCore {
    std::mutex gpuMutex;
    std::atomic<HRESULT> lost{S_OK};
    uint64_t generation;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> immediate;
    ComPtr<IDXGIFactory2> dxgi;
    ComPtr<ID2D1Factory1> factory;
    ComPtr<ID2D1DeviceContext> context;
    ComPtr<ID2D1SolidColorBrush> brush;
    ComPtr<ID2D1StrokeStyle> dotted, dashed, curly;
    ImageBitmapCache imageCache;

    RendererCore(D3D_DRIVER_TYPE type, uint64_t generation);
    void paint(ID2D1Bitmap1* bitmap, const RenderSnapshot& snapshot, const PreparedText& text);

    HRESULT lossReason()
    {
        // Removal can first surface outside draw, e.g. when XAML binds a presented chain.
        if (auto hr = lost.load(); FAILED(hr)) return hr;
        if (auto hr = deviceRemovedReason(device.Get()); FAILED(hr)) {
            HRESULT healthy = S_OK;
            lost.compare_exchange_strong(healthy, hr);
        }
        return lost.load();
    }
};

std::shared_ptr<RendererCore> renderer(uint32_t driver);
