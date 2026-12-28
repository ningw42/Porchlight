// Link the DLL's objects with controlled Windows inputs instead of Platform.obj.
// No production test exports, preference changes or simulated draw operations.
#include "Platform.h"
#include "Test.h"
#include <atomic>
#include <chrono>
#include <future>
#include <vector>

using namespace std::chrono_literals;

namespace {
    std::atomic<int> devices{};
    int created, hardware;
    DWRITE_PIXEL_GEOMETRY geometry;
    DWRITE_RENDERING_MODE renderingMode = DWRITE_RENDERING_MODE_DEFAULT;
    float level;
    HRESULT failure, creationFailure, removal;
    bool pauseDraw, allowHardware, hardwareAvailable;
    std::promise<void> painting, resume;

    struct Marker final : IUnknown {
        std::atomic<ULONG> refs{1};
        Marker() { ++devices; }
        ~Marker() { --devices; }

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override
        {
            if (!out) return E_POINTER;
            *out = nullptr;
            if (iid != __uuidof(IUnknown)) return E_NOINTERFACE;
            *out = static_cast<IUnknown*>(this);
            AddRef();
            return S_OK;
        }
        ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
        ULONG STDMETHODCALLTYPE Release() override
        {
            auto count = --refs;
            if (!count) delete this;
            return count;
        }
    };
}

ComPtr<ID3D11Device> createDevice(D3D_DRIVER_TYPE type)
{
    if (FAILED(creationFailure)) throw creationFailure;
    if (type == D3D_DRIVER_TYPE_HARDWARE) {
        ++hardware;
        if (!allowHardware) throw E_FAIL; // force AUTO fallback independently of the host
    } else {
        assert(type == D3D_DRIVER_TYPE_WARP);
    }
    ComPtr<ID3D11Device> device;
    auto hr = D3D11CreateDevice(nullptr, type, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr, 0, D3D11_SDK_VERSION, device.Put(), nullptr, nullptr);
    if (FAILED(hr)) throw hr;
    hardwareAvailable = type == D3D_DRIVER_TYPE_HARDWARE;
    ++created;
    constexpr GUID id{0xb9a7dc82, 0x1cc6, 0x4215, {0x9f, 0xc3, 0x91, 0x27, 0xae, 0x18, 0xe4, 0xb1}};
    auto marker = new Marker;
    assert(SUCCEEDED(device->SetPrivateDataInterface(id, marker)));
    marker->Release();
    return device;
}

HRESULT deviceRemovedReason(ID3D11Device* device)
{
    // One observation must invalidate the entire generation, even for a clean sibling.
    if (FAILED(removal)) return std::exchange(removal, S_OK);
    return device->GetDeviceRemovedReason();
}

ComPtr<IDWriteRenderingParams> textPreferences(IDWriteFactory* factory)
{
    if (pauseDraw) {
        painting.set_value();
        assert(resume.get_future().wait_for(10s) == std::future_status::ready);
    }
    if (FAILED(failure)) throw failure;
    ComPtr<IDWriteRenderingParams> params;
    assert(SUCCEEDED(factory->CreateCustomRenderingParams(2.2f, 1, level, geometry, renderingMode, params.Put())));
    return params;
}

static void coverage(pt_target* target, pt_surface* s, DWRITE_PIXEL_GEOMETRY pixels, float clearType, bool subpixel)
{
    geometry = pixels;
    level = clearType;
    pt_frame frame;
    assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    bool colored = false, edge = false;
    for (auto pixel : readPixels(target, frame)) {
        auto green = (pixel >> 8) & 255;
        colored |= (pixel & 255) != green || ((pixel >> 16) & 255) != green;
        edge |= green > 0 && green < 255;
    }
    assert(edge && colored == subpixel);
}

static void concurrentWrite(pt_target* target, pt_surface* s)
{
    const auto before = stateOf(s);
    pauseDraw = true;
    pt_frame frame;
    auto draw = std::async(std::launch::async, [&] { return pt_target_draw(target, s, PT_DRAW_FORCE, &frame); });
    assert(painting.get_future().wait_for(10s) == std::future_status::ready);
    pt_write_result reply;
    assert(write(s, "\rX\x1b[6n", &reply) == PT_OK && reply.reply_remaining == 6);
    uint8_t bytes[8];
    assert(pt_surface_drain_replies(s, bytes, sizeof bytes, &reply) == PT_OK);
    assert(std::string_view(reinterpret_cast<char*>(bytes), reply.reply_len) == "\x1b[1;2R");
    auto after = stateOf(s);
    assert(after.revision > before.revision);
    resume.set_value();
    assert(draw.get() == PT_OK && frame.state.revision == before.revision);
    pauseDraw = false;
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN && frame.state.revision == after.revision);
}

static void lossWhileWaiting(pt_target* first, pt_target* waiting, pt_surface* s, bool hold)
{
    // Pause the first target after snapshotting. The second target would
    // otherwise return HELD or UNCHANGED without ever entering the GPU lock.
    painting = {};
    resume = {};
    pauseDraw = true;
    failure = DXGI_ERROR_DEVICE_RESET;
    pt_frame firstFrame, secondFrame;
    auto draw = std::async(std::launch::async, [&] { return pt_target_draw(first, s, PT_DRAW_FORCE, &firstFrame); });
    assert(painting.get_future().wait_for(10s) == std::future_status::ready);
    if (hold) assert(write(s, "\x1b[?2026h") == PT_OK);
    std::promise<void> started;
    auto second = std::async(std::launch::async, [&] {
        started.set_value();
        return pt_target_draw(waiting, s, 0, &secondFrame);
    });
    assert(started.get_future().wait_for(10s) == std::future_status::ready);
    assert(second.wait_for(50ms) == std::future_status::timeout);
    resume.set_value();
    assert(draw.get() == PT_DEVICE_LOST && firstFrame.graphics_hr == failure);
    assert(second.get() == PT_DEVICE_LOST && secondFrame.graphics_hr == failure);
    assert(secondFrame.outcome == PT_FRAME_UNCHANGED && !secondFrame.bind_swap_chain);
    size_t len;
    assert(pt_target_read_bgra(waiting, nullptr, 0, 0, &len) == PT_INVALID_ARG);
    failure = S_OK;
    pauseDraw = false;
    if (hold) assert(write(s, "\x1b[?2026l") == PT_OK);
}

static void lossAfterSubmission(bool recoveryFirst)
{
    pt_surface* s;
    pt_target *panel, *sibling;
    pt_viewport vp{200, 100, 1, 1};
    pt_frame frame;
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    assert(pt_target_create(PT_TARGET_COMPOSITION, PT_DRIVER_WARP, &panel) == PT_OK);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &sibling) == PT_OK);
    assert(pt_target_draw(panel, s, 0, &frame) == PT_OK && frame.bind_swap_chain);
    assert(pt_target_draw(sibling, s, 0, &frame) == PT_OK);
    // The panel detected removal after Present, outside the native draw call.
    pt_target_destroy(&panel);
    const int before = created;
    removal = DXGI_ERROR_DEVICE_HUNG;
    auto recover = [&] {
        assert(pt_target_create(PT_TARGET_COMPOSITION, PT_DRIVER_WARP, &panel) == PT_OK);
        assert(pt_target_draw(panel, s, PT_DRAW_FORCE, &frame) == PT_OK && frame.bind_swap_chain);
        assert(created == before + 1);
    };
    if (recoveryFirst) recover();
    assert(pt_target_draw(sibling, s, 0, &frame) == PT_DEVICE_LOST);
    assert(frame.graphics_hr == DXGI_ERROR_DEVICE_HUNG && !frame.bind_swap_chain);
    if (!recoveryFirst) recover();
    assert(pt_target_draw(sibling, s, PT_DRAW_FORCE, &frame) == PT_DEVICE_LOST);
    assert(write(s, "live") == PT_OK);
    pt_target_destroy(&sibling);
    pt_target_destroy(&panel);
    pt_surface_destroy(&s);
    assert(devices == 0);
}

static void hardwareIfAvailable()
{
    allowHardware = true;
    pt_surface* s;
    pt_target* target;
    pt_config config{10, 1};
    assert(pt_surface_create(&config, &s) == PT_OK);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_AUTO, &target) == PT_OK);
    assert(write(s, "\x1b[?25l\x1b[38;2;255;255;255;48;2;0;0;0mWMXabgIIt7") == PT_OK);
    coverage(target, s, DWRITE_PIXEL_GEOMETRY_FLAT, 1, false);
    assert(hardware == 2);
    puts(hardwareAvailable ? "Hardware rendering passed." : "Hardware rendering unavailable; automatic WARP fallback passed.");
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
    assert(devices == 0);
}

int main()
{
    pt_surface* s;
    pt_target *a, *b;
    pt_frame frame;
    pt_config config{10, 1};
    assert(pt_surface_create(&config, &s) == PT_OK);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &a) == PT_OK);
    assert(write(s, "\x1b[?25l\x1b[?2026h\x1b[38;2;255;255;255;48;2;0;0;0mWMXabgIIt7") == PT_OK);
    assert(pt_target_draw(a, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_HELD);
    assert(!created && !hardware);
    assert(write(s, "\x1b[?2026l") == PT_OK);
    creationFailure = E_FAIL;
    assert(pt_target_draw(a, s, 0, &frame) == PT_RENDER_FAILED && frame.graphics_hr == E_FAIL);
    creationFailure = DXGI_ERROR_DEVICE_REMOVED;
    assert(pt_target_draw(a, s, 0, &frame) == PT_DEVICE_LOST && frame.graphics_hr == creationFailure);
    pt_target_destroy(&a);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &a) == PT_OK);
    creationFailure = S_OK;
    coverage(a, s, DWRITE_PIXEL_GEOMETRY_RGB, 1, true);
    coverage(a, s, DWRITE_PIXEL_GEOMETRY_FLAT, 1, false);
    coverage(a, s, DWRITE_PIXEL_GEOMETRY_RGB, 0, false);
    renderingMode = DWRITE_RENDERING_MODE_ALIASED;
    coverage(a, s, DWRITE_PIXEL_GEOMETRY_RGB, 1, false);
    renderingMode = DWRITE_RENDERING_MODE_DEFAULT;
    concurrentWrite(a, s);
    pt_target_destroy(&a);
    assert(devices == 1 && !hardware);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &a) == PT_OK);
    pt_viewport vp{200, 100, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    assert(pt_target_create(PT_TARGET_COMPOSITION, PT_DRIVER_WARP, &b) == PT_OK);
    assert(pt_target_draw(a, s, 0, &frame) == PT_OK);
    assert(pt_target_draw(b, s, 0, &frame) == PT_OK && frame.bind_swap_chain);
    assert(created == 1 && !hardware);
    failure = E_FAIL;
    assert(pt_target_draw(a, s, PT_DRAW_FORCE, &frame) == PT_RENDER_FAILED && frame.graphics_hr == E_FAIL);
    failure = D2DERR_RECREATE_TARGET;
    assert(pt_target_draw(a, s, 0, &frame) == PT_RENDER_FAILED && frame.graphics_hr == D2DERR_RECREATE_TARGET);
    failure = S_OK;
    assert(pt_target_draw(b, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_UNCHANGED);
    assert(pt_target_draw(a, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN && created == 1);
    lossWhileWaiting(a, b, s, true);
    assert(pt_target_draw(b, s, 0, &frame) == PT_DEVICE_LOST && frame.graphics_hr == DXGI_ERROR_DEVICE_RESET);
    assert(write(s, "live") == PT_OK && created == 1);
    pt_target_destroy(&a);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &a) == PT_OK);
    assert(pt_target_draw(a, s, 0, &frame) == PT_OK && created == 2);
    assert(pt_target_draw(b, s, PT_DRAW_FORCE, &frame) == PT_DEVICE_LOST && !frame.bind_swap_chain);
    pt_target_destroy(&b);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_AUTO, &b) == PT_OK);
    assert(pt_target_draw(b, s, 0, &frame) == PT_OK && hardware == 1 && created == 3);
    pt_target* other;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &other) == PT_OK);
    assert(pt_target_draw(other, s, 0, &frame) == PT_OK && hardware == 1 && created == 3);
    lossWhileWaiting(a, other, s, false);
    pt_target_destroy(&other);
    pt_surface_destroy(&s);
    pt_target_destroy(&a);
    assert(devices == 2);
    pt_target_destroy(&b);
    assert(devices == 0);
    hardwareIfAvailable();
    lossAfterSubmission(true);
    lossAfterSubmission(false);
    puts("Terminal graphics tests passed.");
}
