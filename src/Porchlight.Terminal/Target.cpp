#include "Target.h"
#include <dxgi1_3.h>
#include <utility>

struct pt_target {
    GraphicsLifetime lifetime{GraphicsLifetime::Target};
    std::mutex mutex;
    uint32_t kind{}, driver{};
    std::shared_ptr<RendererCore> core;
    FrameStamp displayed;
    ComPtr<IDXGISwapChain2> chain;
    bool submitted{};
    ComPtr<ID3D11Texture2D> texture, staging;
    ComPtr<ID2D1Bitmap1> bitmap;

    HRESULT lossReason() const { return core ? core->lossReason() : S_OK; }

    void releaseBuffers()
    {
        displayed = {};
        bitmap.Reset();
        staging.Reset();
        texture.Reset();
    }

    // When a generation exists, the caller holds its GPU lock.
    [[noreturn]] void fail(HRESULT hr, pt_frame* frame)
    {
        if (frame) {
            frame->graphics_hr = hr;
            frame->outcome = PT_FRAME_UNCHANGED;
        }
        releaseBuffers();
        if (FAILED(lossReason()) || deviceLost(hr, core ? core->device.Get() : nullptr)) {
            chain.Reset();
            HRESULT healthy = S_OK;
            if (core) {
                core->lost.compare_exchange_strong(healthy, hr);
                core->imageCache.clear();
            }
            throw PT_DEVICE_LOST;
        }
        throw PT_RENDER_FAILED;
    }

    void checkGeneration(pt_frame* frame)
    {
        if (auto hr = lossReason(); FAILED(hr)) {
            std::lock_guard gpu(core->gpuMutex);
            fail(hr, frame);
        }
    }

    void resizeComposition(const pt_viewport& vp)
    {
        if (!chain) {
            DXGI_SWAP_CHAIN_DESC1 desc{};
            desc.Width = vp.width_px;
            desc.Height = vp.height_px;
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.SampleDesc.Count = 1;
            desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
            desc.BufferCount = 2;
            desc.Scaling = DXGI_SCALING_STRETCH;
            desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
            desc.AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED;
            ComPtr<IDXGISwapChain1> created;
            checkHR(core->dxgi->CreateSwapChainForComposition(core->device.Get(), &desc, nullptr, created.Put()));
            checkHR(created->QueryInterface(IID_PPV_ARGS(chain.Put())));
        } else {
            checkHR(chain->ResizeBuffers(0, vp.width_px, vp.height_px, DXGI_FORMAT_UNKNOWN, 0));
        }
    }

    void resizeOffscreen(uint32_t width, uint32_t height)
    {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width;
        desc.Height = height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET;
        checkHR(core->device->CreateTexture2D(&desc, nullptr, texture.Put()));
    }

    void prepare(const pt_viewport& vp)
    {
        auto size = bitmap ? bitmap->GetPixelSize() : D2D1_SIZE_U{};
        if (size.width == vp.width_px && size.height == vp.height_px) return;
        releaseBuffers(); // ResizeBuffers requires all references to the old buffer to be gone.
        ComPtr<IDXGISurface> backBuffer;
        if (kind == PT_TARGET_COMPOSITION) {
            resizeComposition(vp);
            checkHR(chain->GetBuffer(0, IID_PPV_ARGS(backBuffer.Put())));
        } else {
            resizeOffscreen(vp.width_px, vp.height_px);
            checkHR(texture->QueryInterface(IID_PPV_ARGS(backBuffer.Put())));
        }
        auto props = D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE), 96, 96);
        checkHR(core->context->CreateBitmapFromDxgiSurface(backBuffer.Get(), &props, bitmap.Put()));
    }

    void draw(const RenderSnapshot& snapshot, pt_frame& frame)
    {
        // Shape the detached snapshot before creating or serializing on a device.
        PreparedText text;
        try {
            text = prepareText(snapshot);
            if (!core) core = renderer(driver);
        } catch (HRESULT hr) {
            if (core) {
                std::lock_guard gpu(core->gpuMutex);
                if (auto loss = lossReason(); FAILED(loss)) hr = loss;
                fail(hr, &frame);
            }
            fail(hr, &frame);
        }
        std::lock_guard gpu(core->gpuMutex);
        try {
            checkHR(lossReason());
            prepare(frame.viewport);
            if (chain) {
                DXGI_MATRIX_3X2_F inverse{1 / frame.viewport.scale_x, 0, 0, 1 / frame.viewport.scale_y, 0, 0};
                checkHR(chain->SetMatrixTransform(&inverse));
            }
            core->paint(bitmap.Get(), snapshot, text);
            if (chain) checkHR(chain->Present(0, 0));
        } catch (HRESULT hr) {
            fail(hr, &frame);
        }
    }
};

pt_status __cdecl pt_target_create(uint32_t kind, uint32_t driver, pt_target** out)
{
    if (!out) return PT_INVALID_ARG;
    *out = nullptr;
    if (driver > PT_DRIVER_WARP || kind > PT_TARGET_OFFSCREEN) return PT_INVALID_ARG;
    return boundary([&] {
        *out = new pt_target;
        (*out)->kind = kind;
        (*out)->driver = driver;
    });
}

void __cdecl pt_target_destroy(pt_target** target)
{
    if (target) delete std::exchange(*target, nullptr);
}

pt_status __cdecl pt_target_draw(pt_target* target, pt_surface* surface, uint32_t flags, pt_frame* out)
{
    if (out) *out = {};
    if (!target || !surface || !out || (flags & ~(PT_DRAW_FORCE | PT_DRAW_INSPECT))) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lease(target->mutex);
        try {
            // A lease never switches generations, even on a forced draw.
            target->checkGeneration(out);
            RenderSnapshot snapshot(surface, target->kind, flags, target->displayed, *out);
            // A sibling may have invalidated the generation while we waited
            // for the surface, including on a held or unchanged frame.
            target->checkGeneration(out);
            if (!snapshot.render) return;
            target->draw(snapshot, *out);
            if (!snapshot.checkpoint) check(ghostty_render_state_clean(snapshot.render));
            if (target->chain && !target->submitted) {
                out->bind_swap_chain = target->chain.Get();
                target->submitted = true;
            }
            if (!(flags & PT_DRAW_INSPECT)) snapshot.submitted(surface);
            target->displayed = snapshot.stamp;
            out->text = snapshot.text;
            out->outcome = PT_FRAME_DRAWN;
        } catch (...) {
            // Capture and clean can fail outside the GPU draw. Never expose stale pixels.
            target->releaseBuffers();
            throw;
        }
    });
}

pt_status __cdecl pt_target_read_bgra(pt_target* target, uint8_t* buf, size_t cap, uint32_t stride, size_t* len)
{
    if (!target || target->kind != PT_TARGET_OFFSCREEN || !len || (!buf && cap)) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lease(target->mutex);
        if (!target->displayed.surfaceId) throw PT_INVALID_ARG;
        auto size = target->bitmap->GetPixelSize();
        auto bytes = size.width * 4;
        if (!stride) stride = bytes;
        if (stride < bytes || stride > SIZE_MAX / size.height) throw PT_INVALID_ARG;
        *len = size_t(size.height) * stride;
        if (cap < *len) throw PT_BUFFER_TOO_SMALL;

        auto& core = *target->core;
        std::lock_guard gpu(core.gpuMutex);
        try {
            checkHR(target->lossReason());
            if (!target->staging) {
                D3D11_TEXTURE2D_DESC desc;
                target->texture->GetDesc(&desc);
                desc.BindFlags = 0;
                desc.Usage = D3D11_USAGE_STAGING;
                desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                checkHR(core.device->CreateTexture2D(&desc, nullptr, target->staging.Put()));
            }
            auto staging = target->staging.Get();
            core.immediate->CopyResource(staging, target->texture.Get());
            D3D11_MAPPED_SUBRESOURCE mapped;
            checkHR(core.immediate->Map(staging, 0, D3D11_MAP_READ, 0, &mapped));
            for (size_t row = 0; row < size.height; ++row)
                memcpy(buf + row * stride, static_cast<uint8_t*>(mapped.pData) + row * mapped.RowPitch, bytes);
            core.immediate->Unmap(staging, 0);
        } catch (HRESULT hr) {
            target->fail(hr, nullptr);
        }
    });
}
