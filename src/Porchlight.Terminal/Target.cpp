#include "Target.h"
#include <utility>

pt_status __cdecl pt_target_create(uint32_t kind, uint32_t driver, pt_target** out)
{
    if (!out) return PT_INVALID_ARG;
    *out = nullptr;
    if (driver > PT_DRIVER_WARP || kind > PT_TARGET_OFFSCREEN) return PT_INVALID_ARG;
    if (kind == PT_TARGET_COMPOSITION) return PT_RENDER_FAILED;
    return boundary([&] {
        *out = new pt_target;
        (*out)->driver = driver;
    });
}

void __cdecl pt_target_destroy(pt_target** target)
{
    if (target) delete std::exchange(*target, nullptr);
}

void pt_target::fail(HRESULT hr, pt_frame* frame)
{
    if (frame) frame->graphics_hr = hr;
    releaseBuffers();
    if (FAILED(lossReason()) || hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET ||
        hr == DXGI_ERROR_DRIVER_INTERNAL_ERROR ||
        (core && hr == D2DERR_RECREATE_TARGET && FAILED(core->device->GetDeviceRemovedReason()))) {
        if (core) core->lost = hr;
        throw PT_DEVICE_LOST;
    }
    throw PT_RENDER_FAILED;
}

void pt_target::releaseBuffers()
{
    displayed = {};
    bitmap.Reset();
    staging.Reset();
    texture.Reset();
}

void pt_target::resize(uint32_t width, uint32_t height)
{
    if (bitmap) {
        auto size = bitmap->GetPixelSize();
        if (size.width == width && size.height == height) return;
    }
    releaseBuffers();
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width;
    desc.Height = height;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.BindFlags = D3D11_BIND_RENDER_TARGET;
    checkHR(core->device->CreateTexture2D(&desc, nullptr, &texture));
    ComPtr<IDXGISurface> backBuffer;
    checkHR(texture.As(&backBuffer));
    auto props = D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
        D2D1::PixelFormat(desc.Format, D2D1_ALPHA_MODE_IGNORE), 96, 96);
    checkHR(core->context->CreateBitmapFromDxgiSurface(backBuffer.Get(), &props, &bitmap));
}

void pt_target::draw(const RenderSnapshot& snapshot, pt_frame& frame)
{
    if (!core) {
        try {
            core = renderer(driver);
        } catch (HRESULT hr) {
            fail(hr, &frame);
        }
    }
    std::lock_guard gpu(core->gpuMutex);
    displayed = {}; // A partial or failed redraw cannot satisfy the next clean check.
    try {
        checkHR(lossReason());
        resize(frame.viewport.width_px, frame.viewport.height_px);
        core->paint(bitmap.Get(), snapshot);
    } catch (HRESULT hr) {
        fail(hr, &frame);
    }
}

pt_status __cdecl pt_target_draw(pt_target* target, pt_surface* surface, uint32_t flags, pt_frame* out)
{
    if (out) *out = {};
    if (!target || !surface || !out || (flags & ~PT_DRAW_FORCE)) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lease(target->mutex);
        // A lease never switches generations, even on a forced draw.
        if (auto hr = target->lossReason(); FAILED(hr)) target->fail(hr, out);
        RenderSnapshot snapshot(surface, flags & PT_DRAW_FORCE ? FrameStamp{} : target->displayed, *out);
        if (!snapshot.render) return;
        target->draw(snapshot, *out);
        check(ghostty_render_state_clean(snapshot.render));
        target->displayed = snapshot.stamp;
        out->outcome = PT_FRAME_DRAWN;
    });
}

pt_status __cdecl pt_target_read_bgra(pt_target* target, uint8_t* buf, size_t cap, uint32_t stride, size_t* len)
{
    if (!target || !len || (!buf && cap)) return PT_INVALID_ARG;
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
                checkHR(core.device->CreateTexture2D(&desc, nullptr, &target->staging));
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
