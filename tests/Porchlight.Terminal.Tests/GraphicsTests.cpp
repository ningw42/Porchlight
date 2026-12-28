// Link the DLL's objects with controlled Windows inputs instead of Platform.obj.
// No production test exports, preference changes or simulated draw operations.
#include "Platform.h"
#include "Test.h"
#include <wrl/implements.h>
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
    HRESULT failure, creationFailure;
    bool pauseDraw, allowHardware, hardwareAvailable;
    std::promise<void> painting, resume;

    struct Marker : Microsoft::WRL::RuntimeClass<Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>, IUnknown> {
        Marker() { ++devices; }
        ~Marker() { --devices; }
    };
}

ComPtr<ID3D11Device> createDevice(D3D_DRIVER_TYPE type)
{
    if (FAILED(creationFailure)) throw creationFailure;
    if (type == D3D_DRIVER_TYPE_HARDWARE) {
        ++hardware;
        if (!allowHardware) throw E_FAIL; // force AUTO fallback independently of the host
    } else {
        assert(type == D3D_DRIVER_TYPE_WARP && !hardwareAvailable);
    }
    ComPtr<ID3D11Device> device;
    auto hr = D3D11CreateDevice(nullptr, type, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, nullptr);
    if (FAILED(hr)) throw hr;
    hardwareAvailable = type == D3D_DRIVER_TYPE_HARDWARE;
    ++created;
    constexpr GUID id{0xb9a7dc82, 0x1cc6, 0x4215, {0x9f, 0xc3, 0x91, 0x27, 0xae, 0x18, 0xe4, 0xb1}};
    assert(SUCCEEDED(device->SetPrivateDataInterface(id, Microsoft::WRL::Make<Marker>().Get())));
    return device;
}

ComPtr<IDWriteRenderingParams> textPreferences(IDWriteFactory* factory)
{
    if (pauseDraw) {
        painting.set_value();
        assert(resume.get_future().wait_for(10s) == std::future_status::ready);
    }
    if (FAILED(failure)) throw failure;
    ComPtr<IDWriteRenderingParams> params;
    assert(SUCCEEDED(factory->CreateCustomRenderingParams(2.2f, 1, level, geometry, renderingMode, &params)));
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
    puts(hardwareAvailable ? "Hardware rendering passed." : "D3D11 hardware unavailable; automatic WARP fallback passed.");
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
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &b) == PT_OK);
    assert(pt_target_draw(a, s, 0, &frame) == PT_OK && pt_target_draw(b, s, 0, &frame) == PT_OK);
    assert(created == 1 && !hardware);
    failure = E_FAIL;
    assert(pt_target_draw(a, s, PT_DRAW_FORCE, &frame) == PT_RENDER_FAILED && frame.graphics_hr == E_FAIL);
    failure = D2DERR_RECREATE_TARGET;
    assert(pt_target_draw(a, s, 0, &frame) == PT_RENDER_FAILED && frame.graphics_hr == D2DERR_RECREATE_TARGET);
    failure = S_OK;
    assert(pt_target_draw(b, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_UNCHANGED);
    assert(pt_target_draw(a, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN && created == 1);
    failure = DXGI_ERROR_DEVICE_RESET;
    assert(pt_target_draw(a, s, PT_DRAW_FORCE, &frame) == PT_DEVICE_LOST && !frame.bind_swap_chain);
    failure = S_OK;
    assert(pt_target_draw(b, s, 0, &frame) == PT_DEVICE_LOST && frame.graphics_hr == DXGI_ERROR_DEVICE_RESET);
    assert(write(s, "live") == PT_OK && created == 1);
    pt_target_destroy(&a);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &a) == PT_OK);
    assert(pt_target_draw(a, s, 0, &frame) == PT_OK && created == 2);
    assert(pt_target_draw(b, s, PT_DRAW_FORCE, &frame) == PT_DEVICE_LOST);
    pt_target_destroy(&b);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_AUTO, &b) == PT_OK);
    assert(pt_target_draw(b, s, 0, &frame) == PT_OK && hardware == 1 && created == 3);
    pt_surface_destroy(&s);
    pt_target_destroy(&a);
    assert(devices == 2);
    pt_target_destroy(&b);
    assert(devices == 0);
    hardwareIfAvailable();
    puts("Terminal graphics tests passed.");
}
