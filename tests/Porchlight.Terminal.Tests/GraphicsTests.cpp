// Link the DLL's objects with controlled Windows inputs instead of Platform.obj.
// No production test exports, preference changes or simulated draw operations.
#include "Platform.h"
#include "Test.h"
#include <dwrite_3.h>
#include <atomic>
#include <chrono>
#include <future>
#include <semaphore>
#include <vector>

using namespace std::chrono_literals;

namespace {
    std::atomic<int> devices{};
    int created, hardware;
    DWRITE_PIXEL_GEOMETRY geometry;
    DWRITE_RENDERING_MODE renderingMode = DWRITE_RENDERING_MODE_DEFAULT;
    float level;
    HRESULT failure, creationFailure, removal;
    HRESULT factoryFailure, collectionFailure;
    const wchar_t* onlyFamily;
    bool pauseDraw, pauseMeasurement, allowHardware, hardwareAvailable;
    std::binary_semaphore paused{0}, resume{0};

    void pausePlatformCall()
    {
        paused.release();
        assert(resume.try_acquire_for(10s));
    }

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

ComPtr<IDWriteFactory> createWriteFactory()
{
    checkHR(factoryFailure);
    ComPtr<IDWriteFactory> factory;
    checkHR(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
        reinterpret_cast<IUnknown**>(factory.Put())));
    return factory;
}

ComPtr<IDWriteFontCollection> systemFontCollection(IDWriteFactory* factory)
{
    if (pauseMeasurement) pausePlatformCall();
    checkHR(collectionFailure);
    ComPtr<IDWriteFontCollection> collection;
    if (onlyFamily) {
        // Filter real Windows fonts; leave family resolution and all metrics to the surface.
        ComPtr<IDWriteFactory3> factory3;
        ComPtr<IDWriteFontSet> system, filtered;
        ComPtr<IDWriteFontCollection1> subset;
        checkHR(factory->QueryInterface(IID_PPV_ARGS(factory3.Put())));
        checkHR(factory3->GetSystemFontSet(system.Put()));
        DWRITE_FONT_PROPERTY property{DWRITE_FONT_PROPERTY_ID_FAMILY_NAME, onlyFamily, L""};
        checkHR(system->GetMatchingFonts(&property, 1, filtered.Put()));
        checkHR(factory3->CreateFontCollectionFromFontSet(filtered.Get(), subset.Put()));
        checkHR(subset->QueryInterface(IID_PPV_ARGS(collection.Put())));
    } else {
        checkHR(factory->GetSystemFontCollection(collection.Put()));
    }
    return collection;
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
    if (pauseDraw) pausePlatformCall();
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
    assert(paused.try_acquire_for(10s));
    pt_write_result reply;
    assert(write(s, "\rX\x1b[6n", &reply) == PT_OK && reply.reply_remaining == 6);
    uint8_t bytes[8];
    assert(pt_surface_drain_replies(s, bytes, sizeof bytes, &reply) == PT_OK);
    assert(std::string_view(reinterpret_cast<char*>(bytes), reply.reply_len) == "\x1b[1;2R");
    auto after = stateOf(s);
    assert(after.revision > before.revision);
    resume.release();
    assert(draw.get() == PT_OK && frame.state.revision == before.revision);
    pauseDraw = false;
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN && frame.state.revision == after.revision);
}

static void lossWhileWaiting(pt_target* first, pt_target* waiting, pt_surface* s, bool hold)
{
    // Pause the first target after snapshotting. The second target would
    // otherwise return HELD or UNCHANGED without ever entering the GPU lock.
    pauseDraw = true;
    failure = DXGI_ERROR_DEVICE_RESET;
    pt_frame firstFrame, secondFrame;
    auto draw = std::async(std::launch::async, [&] { return pt_target_draw(first, s, PT_DRAW_FORCE, &firstFrame); });
    assert(paused.try_acquire_for(10s));
    if (hold) assert(write(s, "\x1b[?2026h") == PT_OK);
    std::promise<void> started;
    auto second = std::async(std::launch::async, [&] {
        started.set_value();
        return pt_target_draw(waiting, s, 0, &secondFrame);
    });
    assert(started.get_future().wait_for(10s) == std::future_status::ready);
    assert(second.wait_for(50ms) == std::future_status::timeout);
    resume.release();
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

static void missingFamily()
{
    for (std::string_view ascii : {"Consolas", "Courier New"}) {
        std::wstring family(ascii.begin(), ascii.end());
        onlyFamily = family.c_str();
        pt_surface* s;
        assert(pt_surface_create(nullptr, &s) == PT_OK);
        auto fallback = stateOf(s);
        assert(fallback.measured && fallback.font_fallback);
        pt_appearance exact{reinterpret_cast<const uint8_t*>(ascii.data()), ascii.size()};
        pt_layout_result layout;
        assert(pt_surface_set_appearance(s, &exact, &layout) == PT_OK && !stateOf(s).font_fallback);
        assert(!(layout.changed & PT_CHANGED_CELL_SIZE));
        pt_surface_destroy(&s);
    }
    onlyFamily = L"No installed fonts";
    pt_surface* s;
    assert(pt_surface_create(nullptr, &s) == PT_OK && !stateOf(s).measured);
    pt_viewport vp{300, 200, 1, 1};
    pt_layout_result layout;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_RENDER_FAILED && layout.graphics_hr == DWRITE_E_NOFONT);
    onlyFamily = nullptr;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && stateOf(s).measured);
    pt_surface_destroy(&s);
}

static void writeDuringMeasurement()
{
    pt_surface* s;
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    auto before = stateOf(s);
    pauseMeasurement = true;
    pt_appearance appearance{.font_size_dip = 25};
    pt_layout_result layout;
    auto change = std::async(std::launch::async, [&] { return pt_surface_set_appearance(s, &appearance, &layout); });
    assert(paused.try_acquire_for(10s));
    pt_write_result result;
    assert(write(s, "\x1b[?2026hX\x1b[6n", &result) == PT_OK && result.reply_remaining == 6);
    assert(stateOf(s).cell_height_px == before.cell_height_px);
    resume.release();
    assert(change.get() == PT_OK && !(layout.changed & PT_CHANGED_FRAME));
    assert(stateOf(s).render_hold && stateOf(s).cell_height_px > before.cell_height_px);
    pauseMeasurement = false;
    pt_surface_destroy(&s);
}

static void resizeUnmeasuredGrid()
{
    factoryFailure = E_ACCESSDENIED;
    pt_surface* s;
    assert(pt_surface_create(nullptr, &s) == PT_OK && !stateOf(s).measured);
    factoryFailure = S_OK;
    pt_changed_flags changed;
    assert(pt_surface_resize(s, 16, 4, 0, 0, &changed) == PT_OK && (changed & PT_CHANGED_CELL_SIZE));
    auto recovered = stateOf(s);
    assert(recovered.measured && recovered.cell_width_px && recovered.cell_height_px);
    assert(recovered.cols == 16 && recovered.rows == 4);
    pt_surface_destroy(&s);
}

static void measurementFailure()
{
    factoryFailure = E_ACCESSDENIED;
    pt_surface* s;
    pt_config config{10, 3};
    assert(pt_surface_create(&config, &s) == PT_OK);
    auto initial = stateOf(s);
    assert(!initial.measured && !initial.cell_width_px && !initial.cell_height_px && initial.cols == 10 && initial.rows == 3);
    auto reply = [&] {
        pt_write_result result;
        uint8_t bytes[16];
        assert(write(s, "\rX\x1b[6n", &result, bytes, sizeof bytes) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(bytes), result.reply_len) == "\x1b[1;2R");
    };
    reply();
    pt_target* target;
    pt_frame frame;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_RENDER_FAILED && frame.graphics_hr == factoryFailure);
    assert(!frame.bind_swap_chain && !devices);
    pt_layout_result layout;
    pt_viewport vp{300, 100, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_RENDER_FAILED && layout.graphics_hr == factoryFailure);
    assert(!layout.changed && !stateOf(s).measured);
    factoryFailure = S_OK;
    assert(pt_surface_set_appearance(s, nullptr, &layout) == PT_OK && (layout.changed & PT_CHANGED_CELL_SIZE));
    assert(stateOf(s).measured && stateOf(s).cols == 10);
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK);
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK);
    auto before = readPixels(target, frame);

    collectionFailure = DWRITE_E_FILEACCESS;
    pt_appearance changed{.font_size_dip = 28, .custom_colors = 1};
    assert(pt_surface_set_appearance(s, &changed, &layout) == PT_RENDER_FAILED);
    assert(!layout.changed && layout.graphics_hr == collectionFailure);
    vp.scale_y = 2;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_RENDER_FAILED);
    assert(!layout.changed && layout.graphics_hr == collectionFailure && stateOf(s).revision == frame.state.revision);
    assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_OK && readPixels(target, frame) == before);
    reply();
    collectionFailure = S_OK;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && !layout.graphics_hr);
    assert(stateOf(s).cell_height_px > frame.state.cell_height_px && stateOf(s).cell_width_px == frame.state.cell_width_px);
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
    assert(!devices);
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
    measurementFailure();
    resizeUnmeasuredGrid();
    missingFamily();
    writeDuringMeasurement();
    puts("Terminal graphics tests passed.");
}
