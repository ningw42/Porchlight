#pragma once
#include "Native.h"
#include "Platform.h"
#include <dxgi1_2.h>
#include <d2d1_1.h>
#include <atomic>
#include <mutex>

struct RendererCore {
    std::mutex gpuMutex;
    std::atomic<HRESULT> lost{S_OK};
    uint64_t generation;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> immediate;
    ComPtr<IDXGIFactory2> dxgi;
    ComPtr<ID2D1Factory1> factory;
    ComPtr<ID2D1Device> d2d;
    ComPtr<ID2D1DeviceContext> context;
    ComPtr<ID2D1SolidColorBrush> brush;
    ComPtr<ID2D1StrokeStyle> dotted, dashed, curly;

    RendererCore(D3D_DRIVER_TYPE type, uint64_t generation);
    void paint(ID2D1Bitmap1* bitmap, const RenderSnapshot& snapshot);
};

std::shared_ptr<RendererCore> renderer(uint32_t driver);

struct pt_target {
    GraphicsLifetime lifetime{GraphicsLifetime::Target};
    std::mutex mutex;
    uint32_t driver{};
    std::shared_ptr<RendererCore> core;
    FrameStamp displayed;
    ComPtr<ID3D11Texture2D> texture, staging;
    ComPtr<ID2D1Bitmap1> bitmap;

    HRESULT lossReason() const { return core ? core->lost.load() : S_OK; }
    [[noreturn]] void fail(HRESULT hr, pt_frame* frame);
    void draw(const RenderSnapshot& snapshot, pt_frame& frame);
    void releaseBuffers();
    void resize(uint32_t width, uint32_t height);
};
