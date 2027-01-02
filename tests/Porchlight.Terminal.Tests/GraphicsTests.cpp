// Link the DLL's objects with controlled Windows inputs instead of Platform.obj.
// No production test exports, preference changes or simulated draw operations.
#include "WindowsText.h"
#include "WicPng.h"
#include "Text.h"
#include "Test.h"
#include <dwrite_3.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <future>
#include <semaphore>
#include <vector>

using namespace std::chrono_literals;

namespace {
    std::atomic<int> devices{}, liveBitmaps{}, failedBuffers{};
    bool failAllocation, forceLegacy, havePaint;
    int paintRequests;
    std::atomic<int> fallbackRequests{};
    TextCachePolicy textBudget = defaultTextBudget;
    int uploads, peakBitmaps;
    // D3D11 can defer texture destruction. After simulated loss there is
    // no next readback on that device to flush those releases for us.
    ComPtr<ID3D11DeviceContext> deferredReleases;

    void flushReleases()
    {
        assert(deferredReleases);
        deferredReleases->Flush();
        deferredReleases.Reset();
        assert(!liveBitmaps);
    }

    constexpr GpuBitmapCachePolicy unlimited{SIZE_MAX, SIZE_MAX};
    GpuBitmapCachePolicy budget = unlimited;
    int created, hardware;
    DWRITE_PIXEL_GEOMETRY geometry;
    DWRITE_RENDERING_MODE renderingMode = DWRITE_RENDERING_MODE_DEFAULT;
    float level;
    HRESULT failure, creationFailure, removal, uploadFailure;
    HRESULT factoryFailure, collectionFailure, shapingFailure;
    const wchar_t* onlyFamily;
    const wchar_t* extraFamily;
    const wchar_t* thirdFamily;
    bool pauseDraw, pauseMeasurement, pauseShaping, allowHardware, hardwareAvailable;
    enum class PngFault { None, IncompleteStream, AfterAllocation, WrongLength } pngFault;
    std::binary_semaphore paused{0}, resume{0};

    void pausePlatformCall()
    {
        paused.release();
        assert(resume.try_acquire_for(10s));
    }

    struct Marker final : IUnknown {
        std::atomic<ULONG> refs{1};
        std::atomic<int>& count;
        explicit Marker(std::atomic<int>& counter) : count(counter) { ++count; }
        ~Marker() { --count; }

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
            auto remaining = --refs;
            if (!remaining) delete this;
            return remaining;
        }
    };

    void track(auto* resource, std::atomic<int>& counter)
    {
        constexpr GUID id{0xb9a7dc82, 0x1cc6, 0x4215, {0x9f, 0xc3, 0x91, 0x27, 0xae, 0x18, 0xe4, 0xb1}};
        auto marker = new Marker(counter);
        assert(SUCCEEDED(resource->SetPrivateDataInterface(id, marker)));
        marker->Release();
    }
}

bool decodePng(const uint8_t* data, size_t len, PngDecodeLimits limits,
    PngOutputBuffer output, DecodedPng& out) noexcept
{
    // Hand WIC just the signature to exercise its HRESULT failure path.
    if (pngFault == PngFault::IncompleteStream) len = 8;
    if (!decodeWicPng({data, len}, limits, output, out)) return false;
    // Both failures leave the real Ghostty allocation with the caller.
    if (pngFault == PngFault::WrongLength) --out.byteLen;
    return pngFault != PngFault::AfterAllocation;
}

GpuBitmapCachePolicy gpuBitmapCachePolicy() noexcept { return budget; }

ComPtr<ID2D1Bitmap1> createImageBitmap(ID3D11Device* device, ID2D1DeviceContext* context,
    uint32_t width, uint32_t height, const uint8_t* premulBgra, uint32_t stride)
{
    if (failAllocation) {
        ComPtr<ID2D1Image> target;
        ComPtr<ID2D1Bitmap1> bitmap;
        ComPtr<IDXGISurface> surface;
        context->GetTarget(target.Put());
        checkHR(target->QueryInterface(IID_PPV_ARGS(bitmap.Put())));
        checkHR(bitmap->GetSurface(surface.Put()));
        track(surface.Get(), failedBuffers);
        throw std::bad_alloc();
    }
    if (uploadFailure == DXGI_ERROR_DEVICE_REMOVED) device->GetImmediateContext(deferredReleases.Put());
    checkHR(uploadFailure);
    // Use a dedicated texture so the marker follows the bitmap, not a D2D atlas.
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width;
    desc.Height = height;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA data{premulBgra, stride};
    ComPtr<ID3D11Texture2D> texture;
    checkHR(device->CreateTexture2D(&desc, &data, texture.Put()));
    track(texture.Get(), liveBitmaps);
    ComPtr<IDXGISurface> surface;
    checkHR(texture->QueryInterface(IID_PPV_ARGS(surface.Put())));
    ComPtr<ID2D1Bitmap1> bitmap;
    auto props = D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
        D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED));
    checkHR(context->CreateBitmapFromDxgiSurface(surface.Get(), &props, bitmap.Put()));
    ++uploads;
    if (liveBitmaps > peakBitmaps) peakBitmaps = liveBitmaps;
    return bitmap;
}

TextCachePolicy textCachePolicy() noexcept { return textBudget; }

TextFallback textFallback(const Fonts& fonts)
{
    ++fallbackRequests;
    if (pauseShaping) pausePlatformCall();
    checkHR(shapingFailure);
    WindowsText windows(fonts);
    if (!onlyFamily) return windows.systemFallback();
    ComPtr<IDWriteFontFallbackBuilder> builder;
    checkHR(windows.factory->CreateFontFallbackBuilder(builder.Put()));
    DWRITE_UNICODE_RANGE all{0, 0x10ffff};
    const wchar_t* families[]{onlyFamily, extraFamily, thirdFamily};
    checkHR(builder->AddMapping(&all, 1, families, thirdFamily ? 3 : extraFamily ? 2 : 1, windows.collection.Get()));
    TextFallback result;
    checkHR(builder->CreateFontFallback(result.mapping.Put()));
    return result;
}

ComPtr<ID2D1DeviceContext7> paintContext(ID2D1DeviceContext* context)
{
    ++paintRequests;
    if (forceLegacy) return {};
    auto result = WindowsText::optional<ID2D1DeviceContext7>(context);
    havePaint = result && result->GetPaintFeatureLevel() >= DWRITE_PAINT_FEATURE_LEVEL_COLR_V1;
    return result;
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
        ComPtr<IDWriteFontSetBuilder> builder;
        checkHR(factory3->CreateFontSetBuilder(builder.Put()));
        for (auto name : {onlyFamily, extraFamily, thirdFamily}) {
            if (!name) continue;
            DWRITE_FONT_PROPERTY property{DWRITE_FONT_PROPERTY_ID_FAMILY_NAME, name, L""};
            ComPtr<IDWriteFontSet> matches;
            checkHR(system->GetMatchingFonts(&property, 1, matches.Put()));
            checkHR(builder->AddFontSet(matches.Get()));
        }
        checkHR(builder->CreateFontSet(filtered.Put()));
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
    track(device.Get(), devices);
    return device;
}

HRESULT deviceRemovedReason(ID3D11Device* device)
{
    // One observation must invalidate the entire generation, even for a clean sibling.
    if (FAILED(removal)) {
        if (liveBitmaps) device->GetImmediateContext(deferredReleases.Put());
        return std::exchange(removal, S_OK);
    }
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

static void pngFailure()
{
    auto s = openSurface();
    const auto upload = std::string("\x1b_Ga=T,i=1,f=100,C=1;") + redPng + "\x1b\\";
    for (auto fault : {PngFault::IncompleteStream, PngFault::AfterAllocation, PngFault::WrongLength}) {
        pngFault = fault;
        assert(replies(s, upload).starts_with("\x1b_Gi=1;EINVAL"));
        assert(replies(s, "\x1b_Ga=p,i=1\x1b\\").starts_with("\x1b_Gi=1;ENOENT"));
    }
    pngFault = PngFault::None;
    assert(replies(s, "live\x1b[6n" + upload) == "\x1b[1;5R\x1b_Gi=1;OK\x1b\\");
    assert(rowText(s, 0) == "live" && !created);
    pt_surface_destroy(&s);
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

static pt_frame drawWhilePaused(pt_target* target, pt_surface* s, uint32_t flags, auto mutate, bool& pause = pauseDraw)
{
    auto before = stateOf(s);
    pause = true;
    pt_frame frame;
    auto draw = std::async(std::launch::async, [&] { return pt_target_draw(target, s, flags, &frame); });
    assert(paused.try_acquire_for(10s));
    mutate();
    assert(stateOf(s).revision > before.revision);
    resume.release();
    assert(draw.get() == PT_OK && frame.state.revision == before.revision);
    pause = false;
    return frame;
}

static void concurrentWrite(pt_target* target, pt_surface* s)
{
    auto frame = drawWhilePaused(target, s, PT_DRAW_FORCE, [&] {
        pt_write_result reply;
        assert(write(s, "\rX\x1b[6n\x1b[?1004;1h", &reply) == PT_OK && reply.reply_remaining == 6);
        // The draw holds render state. Input must see the new modes without waiting for it.
        uint8_t bytes[8];
        pt_key_event key{.code = PT_KEY_ARROW_UP};
        pt_key_result result;
        assert(pt_surface_encode_key(s, &key, bytes, sizeof bytes, &result) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(bytes), result.written) == "\x1bOA");
        pt_focus_result focus;
        assert(pt_surface_set_focused(s, 1, 1, &focus) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(focus.report), focus.report_len) == "\x1b[I");
        assert(pt_surface_drain_replies(s, bytes, sizeof bytes, &reply) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(bytes), reply.reply_len) == "\x1b[1;2R");
    });
    auto after = stateOf(s);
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
    s = openSurface();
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

static void measuredGeometry()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    auto g = measure({{L"Consolas"}, 1.25f, 2});
    assert(g.baseline > 0 && g.baseline < g.height && !g.fallback && !devices);
    g.width = 2;
    g.height = 3;
    assert((g.bounds(UINT32_MAX, {UINT32_MAX, 2}, 2) ==
        PixelBox{8589934590ull, 12884901885ull, 8589934594ull, 12884901891ull}));
}

static void asciiRows()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    auto g = measure({{L"Consolas", 24}});
    const uint32_t a[]{'I'}, space[]{' '};
    const text::Cluster input[]{{{1, 1}, a}, {{2, 1}, space}, {{3, 1}, a}, {{4, 1}, a}, {{5, 1}, a, true}};
    text::Row row(g, input);
    auto runs = row.runs();
    assert(!devices && runs.size() == 2);
    assert((runs[0].cells == Columns{1, 4} && runs[1].cells == Columns{5, 1}));
    assert(runs[0].firstCluster == 0 && runs[0].clusterCount == 4 && runs[0].glyphCount == 3);
    assert(!runs[0].usedFallback && runs[0].presentation == text::Presentation::Monochrome);
    assert(runs[0].inkBounds.left >= g.width && runs[0].inkBounds.right <= g.width * 5);
    for (uint32_t col : {0u, 1u, 2u, 5u, 7u}) assert((row.owner(col) == Columns{col, 1}));
}

static void assertFitted(const CellGeometry& g, const text::Run& run)
{
    auto box = g.bounds(0, run.cells);
    auto ink = run.inkBounds;
    assert(ink.left >= box.left && ink.right <= box.right && ink.left < ink.right);
    assert(ink.top >= 0 && ink.bottom <= box.bottom && ink.top < ink.bottom);
}

static void unicodeRows()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    auto g = measure({{L"Consolas", 28}, 2, 1});
    g.width = 7;
    g.height = 10;
    const uint32_t wide[]{0x754c}, marks[]{'e', 0x301, 0x302, 0x303}, tight[]{'W'};
    const text::Cluster input[]{{{2, 2}, wide}, {{4, 1}, marks}, {{6, 1}, tight, true, true}};
    text::Row row(g, input);
    assert((row.owner(2) == Columns{2, 2} && row.owner(3) == row.owner(2)));
    assert((row.owner(4) == Columns{4, 1} && row.owner(5) == Columns{5, 1}));
    auto runs = row.runs();
    assert(!devices && runs.size() == 3);
    for (uint32_t i = 0; i < runs.size(); ++i) {
        const auto& run = runs[i];
        assert(run.firstCluster == i && run.cells == input[i].cells && run.glyphCount);
        assertFitted(g, run);
    }
    assert(!g.fallback && !runs[2].usedFallback && runs[2].presentation == text::Presentation::Monochrome);
}

static void emojiRows()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    onlyFamily = L"Consolas";
    extraFamily = L"Segoe UI Emoji";
    auto g = measure({{onlyFamily, 32}, 1.25f, 2});
    g.width = 8;
    g.height = 13;
    const uint32_t textHeart[]{0x2764, 0xfe0e}, heart[]{0x2764, 0xfe0f}, key[]{'1', 0xfe0f, 0x20e3};
    const uint32_t smile[]{0x1f600}, toned[]{0x261d, 0x1f3fb}, flag[]{0x1f1fa, 0x1f1f8};
    const uint32_t joined[]{0x1f469, 0x200d, 0x1f4bb}, textDigit[]{'1', 0xfe0f, 0xfe0e};
    const uint32_t bareKey[]{'1', 0x20e3}, eyeSpeech[]{0x1f441, 0x200d, 0x1f5e8};
    const uint32_t colorLast[]{0x2764, 0xfe0e, 0xfe0f}, regional[]{0x1f1fa};
    const text::Cluster input[]{{{0, 1}, textHeart}, {{1, 2}, heart}, {{3, 2}, key}, {{5, 2}, smile},
        {{7, 1}, toned}, {{8, 2}, flag}, {{10, 2}, joined}, {{12, 2}, bareKey},
        {{14, 2}, eyeSpeech}, {{16, 2}, colorLast}, {{18, 1}, regional}, {{19, 1}, textDigit}};
    text::Row row(g, input);
    auto runs = row.runs();
    assert(!devices && runs.size() == std::size(input));
    assert(runs.front().presentation == text::Presentation::Monochrome);
    assert(runs.back().presentation == text::Presentation::Monochrome && !runs.back().usedFallback);
    // Both lone and paired regional indicators request emoji, even on fonts without flag artwork.
    assert(runs[5].presentation == text::Presentation::Color && runs[10].presentation == text::Presentation::Color);
    assert(runs[2].glyphCount == 1 && runs[7].glyphCount == 1); // Neither keycap splits out a digit.
    for (const auto& run : runs.subspan(1, runs.size() - 2)) {
        assert(run.presentation == text::Presentation::Color && run.usedFallback);
        assertFitted(g, run);
    }
    onlyFamily = extraFamily = nullptr;
}

static void scriptRows()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    auto g = measure({{L"Consolas", 28}});
    const uint32_t conjunct[]{0x915, 0x94d, 0x937}, half[]{0x915, 0x94d, 0x200d, 0x937};
    const uint32_t thai[]{0xe01, 0xe34, 0xe49};
    const uint32_t arabic[]{0x628, 0x651, 0x64e}, hebrew[]{0x5e9, 0x5b8};
    const text::Cluster input[]{{{0, 1}, conjunct}, {{2, 1}, half}, {{4, 1}, thai}, {{6, 1}, arabic}, {{8, 1}, hebrew}};
    text::Row row(g, input);
    assert(row.runs().size() == std::size(input) && !devices);
    // The full conjunct substitutes across the virama; ZWJ requests a half-form instead.
    assert(row.runs()[0].glyphCount < std::size(conjunct));
    assert(row.runs()[1].glyphCount > row.runs()[0].glyphCount);
    for (const auto& run : row.runs()) {
        assert(run.presentation == text::Presentation::Monochrome && run.usedFallback);
        assert(run.glyphCount >= (run.firstCluster == 0 ? 1u : 2u) && run.inkBounds.right > run.inkBounds.left);
        auto box = g.bounds(0, run.cells);
        assert(run.inkBounds.left >= box.left && run.inkBounds.right <= box.right);
        assert(run.inkBounds.top >= 0 && run.inkBounds.bottom <= box.bottom);
    }
}

static void uniformFit()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    auto check = [](CellGeometry g, const text::Cluster& glyph) {
        auto bounds = [&] { return text::Row(g, {&glyph, 1}).runs().front().inkBounds; };
        g.width = g.height = 128;
        auto natural = bounds();
        float width = natural.right - natural.left, height = natural.bottom - natural.top;
        for (uint32_t size = 5; size < 40; ++size) {
            g.width = size;
            g.height = 44 - size;
            auto ink = bounds();
            float sx = (ink.right - ink.left) / width, sy = (ink.bottom - ink.top) / height;
            assert(sx > 0 && sx <= 1.001f && std::abs(sx - sy) < 0.001f);
            assert(ink.left >= g.width && ink.right <= 2 * g.width && ink.top >= 0 && ink.bottom <= g.height);
            assert(std::abs(ink.right - ink.left - g.width) < 0.001f ||
                std::abs(ink.bottom - ink.top - g.height) < 0.001f || std::abs(sx - 1) < 0.001f);
        }
    };
    const uint32_t glyph[]{'W'}, marks[]{'e', 0x301, 0x302, 0x303, 0x323};
    for (auto request : {FontRequest{{L"Consolas", 32}, 1.25f, 2}, FontRequest{{L"Consolas", 32}, 2, 1}}) {
        auto g = measure(request);
        check(g, {{1, 1}, glyph, true, true});
        check(g, {{1, 1}, marks});
    }
}

struct ShapingPair {
    pt_surface *s, *other;
    pt_target *target, *sibling;

    ShapingPair()
    {
        pt_config config{12, 2};
        s = openSurface(&config);
        other = openSurface(&config);
        assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
        assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &sibling) == PT_OK);
    }

    ~ShapingPair()
    {
        pt_target_destroy(&target);
        pt_target_destroy(&sibling);
        pt_surface_destroy(&s);
        pt_surface_destroy(&other);
        assert(!devices);
    }
};

static void evictText(TextCachePolicy policy)
{
    textBudget = policy;
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    auto g = measure({{L"Consolas", 24}});
    fallbackRequests = 0;
    auto use = [&](uint32_t cp, uint32_t column, int expected) {
        const text::Cluster input[]{{{column, 1}, {&cp, 1}}};
        text::Row row(g, input);
        assert(row.runs().size() == 1 && row.runs()[0].cells == input[0].cells);
        assert(row.runs()[0].inkBounds.left >= column * g.width);
        assert(fallbackRequests == expected && !devices);
    };
    use(0x3b1, 0, 1);
    use(0x3b2, 1, 2);
    use(0x3b1, 8, 2); // Rebased, and more recent than beta.
    use(0x3b3, 9, 3);
    use(0x3b1, 3, 3);
    use(0x3b2, 1, 4);
    textBudget = defaultTextBudget;
}

static void textLifetime()
{
    std::weak_ptr<const Fonts> measured;
    const uint32_t smile[]{0x1f600};
    const text::Cluster input[]{{{0, 2}, smile}};
    CellGeometry retained{};
    {
        GraphicsLifetime lifetime(GraphicsLifetime::Surface);
        retained = measure({{L"Consolas", 24}});
        measured = retained.fonts;
        fallbackRequests = 0;
        text::Row row(retained, input);
        assert(fallbackRequests == 1 && !devices);
    }
    // An outstanding geometry may keep its faces, but not the shared LRU.
    {
        text::Row row(retained, input);
        assert(fallbackRequests == 2 && !devices);
    }
    retained = {};
    assert(measured.expired());
}

static void cacheKeys()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    auto g = measure({{L"Consolas", 24}});
    const uint32_t a[]{0x628}, b[]{0x628, 0x628};
    text::Cluster pair[]{{{0, 1}, a}, {{1, 1}, a}};
    fallbackRequests = 0;
    auto check = [&](std::span<const text::Cluster> input, int requests) {
        text::Row row(g, input);
        assert(!row.runs().empty() && fallbackRequests == requests);
    };
    check(pair, 1);
    check(pair, 1);
    text::Cluster single[]{{{0, 2}, b}}; // Same UTF-16, different ownership.
    check(single, 2);
    single[0].cells.count = 1;
    check(single, 3);
    single[0].italic = true;
    check(single, 4);
    single[0].bold = true;
    check(single, 5);
    ++g.width;
    check(single, 6);
    ++g.height;
    check(single, 7);
    g = measure({{L"Consolas", 24}});
    check(pair, 7);
}

static void textAdmission(TextCachePolicy policy, int scalars, bool cached)
{
    textBudget = policy;
    auto [s, other, target, sibling] = ShapingPair{};
    std::string cluster = "\x1b[?25le";
    for (int i = 1; i < scalars; ++i) cluster += "\u0301";
    assert(write(s, cluster) == PT_OK);
    fallbackRequests = 0;
    auto draw = [&] {
        pt_frame frame;
        assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_OK);
        return readPixels(target, frame);
    };
    auto first = draw();
    assert(fallbackRequests == 1 && std::ranges::any_of(first, [](auto px) { return px != 0xff0c0c0c; }));
    assert(draw() == first && fallbackRequests == (cached ? 1 : 2));
    textBudget = defaultTextBudget;
}

static void privatePreeditShaping()
{
    auto [s, other, target, sibling] = ShapingPair{};
    pt_focus_result focus{};
    assert(pt_surface_set_focused(s, 1, 0, &focus) == PT_OK);
    auto next = preview(L"😀");
    pt_composition_edit edit{.next = &next};
    pt_composition_result result{};
    assert(pt_surface_apply_composition(s, &edit, nullptr, 0, &result) == PT_OK);
    pt_frame frame{};
    fallbackRequests = 0;
    for (int i = 1; i <= 2; ++i) {
        assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_OK);
        assert(fallbackRequests == i);
    }
    // The other surface must miss once, then hit for actual grid text.
    assert(write(other, "😀") == PT_OK);
    for (int i = 0; i < 2; ++i) {
        assert(pt_target_draw(sibling, other, PT_DRAW_FORCE, &frame) == PT_OK);
        assert(fallbackRequests == 3);
    }
}

static void cachedAfterLoss()
{
    auto [s, other, target, sibling] = ShapingPair{};
    assert(write(s, "\x1b[?25l😀") == PT_OK);
    pt_frame frame;
    fallbackRequests = 0;
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && fallbackRequests == 1);
    auto original = readPixels(target, frame);
    // A sibling with another target, position, palette and cursor still hits.
    assert(write(other, "\x1b[2;4H\x1b[31;2m😀\x1b[2;4H") == PT_OK);
    assert(pt_target_draw(sibling, other, 0, &frame) == PT_OK && fallbackRequests == 1);
    failure = DXGI_ERROR_DEVICE_RESET;
    assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_DEVICE_LOST);
    failure = S_OK;
    pt_target_destroy(&target);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && devices == 2);
    assert(readPixels(target, frame) == original && fallbackRequests == 1);
    removal = DXGI_ERROR_DEVICE_REMOVED;
    assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_DEVICE_LOST);
}

static void shapingErrors()
{
    auto [s, other, target, sibling] = ShapingPair{};
    assert(write(s, "界") == PT_OK && write(other, "III III") == PT_OK);
    auto revision = stateOf(s).revision;
    pt_frame frame;
    shapingFailure = E_FAIL;
    assert(pt_target_draw(target, s, 0, &frame) == PT_RENDER_FAILED && frame.graphics_hr == E_FAIL && !devices);
    assert(frame.outcome == PT_FRAME_UNCHANGED && !frame.bind_swap_chain);
    assert(pt_target_draw(sibling, other, 0, &frame) == PT_OK); // Fitting ASCII needs no mapping.
    auto control = readPixels(sibling, frame);
    shapingFailure = S_OK;
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    assert(frame.state.revision == revision);
    auto before = readPixels(target, frame);
    shapingFailure = E_FAIL;
    assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_RENDER_FAILED && frame.graphics_hr == E_FAIL);
    size_t len;
    assert(pt_target_read_bgra(target, nullptr, 0, 0, &len) == PT_INVALID_ARG);
    assert(pt_target_draw(sibling, other, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_UNCHANGED);
    assert(readPixels(sibling, frame) == control);
    shapingFailure = S_OK;
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    assert(readPixels(target, frame) == before && replies(s, "!\x1b[6n") == "\x1b[1;4R");
}

static void selectorFallback()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    onlyFamily = L"Consolas";
    auto shape = [](std::span<const uint32_t> scalars) {
        auto g = measure({{onlyFamily, 36}});
        g.width = g.height = 80;
        const text::Cluster input[]{{{0, 1}, scalars}};
        text::Row row(g, input);
        assert(!devices && row.runs().size() == 1);
        auto run = row.runs().front();
        assert(run.glyphCount == 1);
        assertFitted(g, run);
        return run;
    };
    const uint32_t smile[]{0x263a, 0xfe0f};
    auto plain = shape(smile);
    assert(!plain.usedFallback && plain.presentation == text::Presentation::Color);

    // The fallback builder lists Emoji first. VS15 must still match the Symbol-only control.
    const uint32_t heart[]{0x2764, 0xfe0e}, emoji[]{0x2764, 0xfe0f};
    auto width = [](text::Run run) { return run.inkBounds.right - run.inkBounds.left; };
    extraFamily = L"Segoe UI Symbol";
    auto symbol = shape(heart);
    extraFamily = L"Segoe UI Emoji";
    auto other = shape(heart);
    assert(symbol.usedFallback && other.usedFallback && width(symbol) != width(other));
    thirdFamily = L"Segoe UI Symbol";
    auto text = shape(heart);
    assert(text.presentation == text::Presentation::Monochrome && width(text) == width(symbol));
    assert(shape(emoji).presentation == text::Presentation::Color);
    onlyFamily = extraFamily = thirdFamily = nullptr;
}

static void monochromeEmoji()
{
    onlyFamily = L"Consolas";
    auto [s, other, target, sibling] = ShapingPair{};
    assert(write(s, "\x1b[?25l\x1b[38;2;255;255;255;48;2;0;0;0m☺\ufe0f") == PT_OK);
    // DWRITE_E_NOCOLOR: the ordinary text path must retain the user's subpixel preference.
    coverage(target, s, DWRITE_PIXEL_GEOMETRY_RGB, 1, true);
    coverage(target, s, DWRITE_PIXEL_GEOMETRY_FLAT, 1, false);
    onlyFamily = nullptr;
}

static void colorPaths()
{
    onlyFamily = L"Consolas";
    extraFamily = L"Segoe UI Emoji";
    thirdFamily = L"Segoe UI Symbol";
    geometry = DWRITE_PIXEL_GEOMETRY_FLAT;
    level = 0;
    std::vector<uint32_t> automatic;
    for (bool legacy : {false, true}) {
        forceLegacy = legacy;
        paintRequests = 0;
        auto [s, other, target, sibling] = ShapingPair{};
        pt_appearance appearance{.font_size_dip = 36};
        assert(pt_surface_set_appearance(s, &appearance, nullptr) == PT_OK);
        auto paint = [&](std::string_view vt) {
            assert(write(s, vt) == PT_OK);
            pt_frame frame;
            assert(pt_target_draw(target, s, 0, &frame) == PT_OK);
            return readPixels(target, frame);
        };
        auto mono = paint("\x1b[?25l\x1b[?2027h\x1b[38;2;0;255;0;48;2;0;0;0m❤\ufe0e");
        // Only the first cell has a black background: unrelated gray pixels must not count as ink.
        assert(std::ranges::any_of(mono, [](auto p) { return (p & 0xff00) > 0x8000; }));
        assert(std::ranges::all_of(mono, [](auto p) { return p == 0xff0c0c0c || !(p & 0xff00ff); }));
        assert(!paintRequests);
        auto heart = paint("\r\x1b[38;2;255;255;255m❤\ufe0f");
        assert(paintRequests && std::ranges::any_of(heart, [](auto p) {
            return int((p >> 16) & 255) - int(p & 255) > 80;
        }));
        auto color = paint("\r❤\ufe0f😀");
        auto faint = paint("\r\x1b[2m❤\ufe0f😀");
        for (size_t i = 0; i < color.size(); ++i) {
            if (color[i] == 0xff0c0c0c) continue; // Outside the black owner boxes.
            for (int channel : {0, 8, 16}) {
                int full = (color[i] >> channel) & 255, dim = (faint[i] >> channel) & 255;
                assert(std::abs(full - 2 * dim) <= 4);
            }
        }
        // Selection changes the backdrop and text ink, not the font's intrinsic palette.
        appearance.custom_selection = 1;
        appearance.selection = {255, 255, 255};
        assert(pt_surface_set_appearance(s, &appearance, nullptr) == PT_OK);
        assert(write(s, "\r\n\x1b[2;38;2;0;0;0;48;2;255;255;255m❤\ufe0f😀") == PT_OK);
        selectCells(s, {0, 0}, {3, 0});
        pt_frame selected;
        assert(pt_target_draw(target, s, 0, &selected) == PT_OK && selected.outcome == PT_FRAME_DRAWN);
        auto highlighted = readPixels(target, selected);
        auto secondRow = highlighted.begin() + highlighted.size() / 2;
        assert(std::equal(highlighted.begin(), secondRow, secondRow, highlighted.end()));
        if (!legacy) automatic = color;
        // The installed Fluent palette uses gradients absent from its legacy layers.
        else if (havePaint) assert(color != automatic);
    }
    puts(havePaint ? "Color glyphs: paint and forced legacy." : "Color glyphs: legacy only.");
    forceLegacy = false;
    onlyFamily = extraFamily = thirdFamily = nullptr;
}

static void joinedFallback()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    // Segoe UI Historic covers tatweel but not the subscript alef. Reverse
    // fallback priority to exercise both whole-owner and mark-led retries.
    const uint32_t tatweel[]{0x640}, marked[]{0x640, 0x656}, beh[]{0x628, 0x64e};
    const text::Cluster input[]{{{0, 1}, tatweel}, {{2, 1}, marked}, {{3, 1}, beh}, {{5, 1}, beh}};
    for (bool primaryFirst : {true, false}) {
        onlyFamily = primaryFirst ? L"Segoe UI Historic" : L"Segoe UI";
        extraFamily = primaryFirst ? L"Segoe UI" : L"Segoe UI Historic";
        auto g = measure({{L"Segoe UI Historic", 32}});
        g.width = 80;
        text::Row row(g, input);
        auto runs = row.runs();
        assert(runs.size() == 4 && !runs[0].usedFallback);
        for (const auto& run : runs.subspan(1))
            assert(run.usedFallback && run.presentation == text::Presentation::Monochrome);
        auto width = [](const text::Run& run) { return run.inkBounds.right - run.inkBounds.left; };
        assert(std::abs(width(runs[2]) - width(runs[3])) > 0.1f);
    }
    onlyFamily = extraFamily = nullptr;
}

static void mixedScripts()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    auto checkPointBelow = [](CellGeometry g, uint32_t base, bool fallback) {
        g.width = 80;
        const uint32_t plain[]{base}, marked[]{base, 0x05b8};
        const text::Cluster input[]{{{0, 1}, plain}, {{1, 1}, marked}};
        text::Row row(g, input);
        auto runs = row.runs();
        assert(runs.size() == 2 && runs[1].usedFallback == fallback && runs[1].glyphCount == 2);
        assert(runs[1].presentation == text::Presentation::Monochrome);
        auto stroke = runs[0].inkBounds, combined = runs[1].inkBounds;
        assert(combined.bottom > stroke.bottom && combined.right <= g.width + stroke.right + 0.01f);
    };
    // A Latin base and Hebrew point share one grid owner and face, but not one script.
    checkPointBelow(measure({{L"Segoe UI", 32}}), 'W', false);
    // Only Consolas has the horizontal stroke, only Segoe UI the point below.
    onlyFamily = L"Consolas";
    extraFamily = L"Segoe UI";
    checkPointBelow(measure({{onlyFamily, 32}}), 0x2500, true);
    onlyFamily = extraFamily = nullptr;
}

static void restrictedFallback()
{
    GraphicsLifetime lifetime(GraphicsLifetime::Surface);
    onlyFamily = L"Consolas";
    const uint32_t han[]{0x754c};
    const text::Cluster cluster[]{{{0, 2}, han}};
    auto checkRow = [&](const CellGeometry& g, text::Presentation expected, bool fallback) {
        text::Row row(g, cluster);
        assert(!g.fallback && row.runs().size() == 1);
        const auto& run = row.runs().front();
        assert(run.presentation == expected && run.usedFallback == fallback && run.glyphCount == 1);
    };
    auto primary = measure({{onlyFamily, 24}});
    checkRow(primary, text::Presentation::Missing, false);
    auto draw = [] {
        const uint8_t family[] = "Consolas";
        pt_appearance appearance{family, sizeof family - 1};
        appearance.font_size_dip = 24;
        pt_config config{2, 1, &appearance};
        auto s = openSurface(&config);
        pt_target* target;
        assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
        assert(write(s, "\x1b[?25l界") == PT_OK);
        pt_frame frame;
        assert(pt_target_draw(target, s, 0, &frame) == PT_OK && !frame.state.font_fallback);
        auto pixels = readPixels(target, frame);
        assert(std::ranges::any_of(pixels, [](auto px) { return px != 0xff0c0c0c; }));
        pt_surface_destroy(&s);
        pt_target_destroy(&target);
        return pixels;
    };
    auto missing = draw();
    // The same primary family must not alias the previous filtered collection.
    auto factory = createWriteFactory();
    ComPtr<IDWriteFontCollection> system;
    checkHR(factory->GetSystemFontCollection(system.Put()));
    for (auto name : {L"Microsoft YaHei", L"Yu Gothic", L"Malgun Gothic", L"SimSun", L"MS Gothic"}) {
        UINT32 index;
        BOOL exists;
        checkHR(system->FindFamilyName(name, &index, &exists));
        if (exists) { extraFamily = name; break; }
    }
    assert(extraFamily);
    checkRow(measure({{onlyFamily, 24}}), text::Presentation::Monochrome, true);
    assert(draw() != missing);
    checkRow(primary, text::Presentation::Missing, false);
    onlyFamily = extraFamily = nullptr;
}

static void concurrentSelection()
{
    auto [s, other, target, sibling] = ShapingPair{};
    assert(write(s, "\x1b[?25lببب\r\n    ") == PT_OK);
    selectCells(s, {1, 1}, {2, 1});
    fallbackRequests = 0;
    // Pause on the first row, before the renderer has read the second row's selection.
    auto frame = drawWhilePaused(target, s, 0, [&] {
        applyDefaultsWithSelection(s, {18, 52, 86});
        selectCells(s, {2, 1}, {3, 1});
    }, pauseShaping);
    auto checkBlanks = [&](uint32_t first, uint32_t color) {
        auto pixels = readPixels(target, frame);
        for (uint32_t y = frame.state.cell_height_px; y < frame.viewport.height_px; ++y) {
            for (uint32_t x = 0; x < frame.viewport.width_px; ++x) {
                auto col = x / frame.state.cell_width_px;
                bool selected = col == first || col == first + 1;
                assert(pixels[y * frame.viewport.width_px + x] == (selected ? color : 0xff0c0c0c));
            }
        }
    };
    checkBlanks(1, 0xff264f78);
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    assert(frame.state.revision == stateOf(s).revision);
    checkBlanks(2, 0xff123456);

    // Neither a new selection color nor a paint boundary inside the Arabic run is a cache miss.
    selectCells(s, {1, 0}, {1, 0});
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    assert(frame.state.has_selection);
    assert(fallbackRequests == 1);
}

static void concurrentShaping()
{
    auto [s, other, target, sibling] = ShapingPair{};
    pt_frame frame, second;
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK);
    assert(pt_target_draw(sibling, other, 0, &second) == PT_OK && devices == 1);
    fallbackRequests = 0;
    assert(write(s, "界") == PT_OK);
    drawWhilePaused(target, s, 0, [&] {
        assert(replies(s, "!\x1b[6n") == "\x1b[1;4R");
        // Race the same cache miss. The second shaper must be able to publish
        // and draw before the first shaper finishes its DirectWrite work.
        pauseShaping = false;
        assert(write(other, "界") == PT_OK);
        assert(pt_target_draw(sibling, other, 0, &second) == PT_OK && second.outcome == PT_FRAME_DRAWN);
        assert(devices == 1);
    }, pauseShaping);
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    assert(frame.state.revision == stateOf(s).revision && fallbackRequests == 2);
}

static void missingFamily()
{
    for (std::string_view ascii : {"Consolas", "Courier New"}) {
        std::wstring family(ascii.begin(), ascii.end());
        onlyFamily = family.c_str();
        auto s = openSurface();
        auto fallback = stateOf(s);
        assert(fallback.measured && fallback.font_fallback);
        pt_appearance exact{reinterpret_cast<const uint8_t*>(ascii.data()), ascii.size()};
        pt_layout_result layout;
        assert(pt_surface_set_appearance(s, &exact, &layout) == PT_OK && !stateOf(s).font_fallback);
        assert(!(layout.changed & PT_CHANGED_CELL_SIZE));
        pt_surface_destroy(&s);
    }
    onlyFamily = L"No installed fonts";
    auto s = openSurface();
    assert(!stateOf(s).measured);
    pt_viewport vp{300, 200, 1, 1};
    pt_layout_result layout;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_RENDER_FAILED && layout.graphics_hr == DWRITE_E_NOFONT);
    onlyFamily = nullptr;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && stateOf(s).measured);
    pt_surface_destroy(&s);
}

static void writeDuringMeasurement()
{
    auto s = openSurface();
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
    auto s = openSurface();
    assert(!stateOf(s).measured);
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
    s = openSurface(&config);
    auto initial = stateOf(s);
    assert(!initial.measured && !initial.cell_width_px && !initial.cell_height_px && initial.cols == 10 && initial.rows == 3);
    pt_pointer_event press{.action = PT_POINTER_BEGIN, .mapping_epoch = initial.mapping_epoch, .buttons = PT_BUTTON_LEFT};
    pt_pointer_result result{};
    assert(pt_surface_pointer(s, &press, &result) == PT_OK && !result.effects && !result.changed);
    assert(replies(s, "\rX\x1b[6n") == "\x1b[1;2R");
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
    assert(replies(s, "\rX\x1b[6n") == "\x1b[1;2R");
    collectionFailure = S_OK;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && !layout.graphics_hr);
    assert(stateOf(s).cell_height_px > frame.state.cell_height_px && stateOf(s).cell_width_px == frame.state.cell_width_px);
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
    assert(!devices);
}

static void unmeasuredCheckpoint()
{
    Snapshot snapshot("initial", {16, 4});
    factoryFailure = E_ACCESSDENIED;
    auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(write(s, snapshot.bytes.substr(0, snapshot.ready)) == PT_OK);
    assert(stateOf(s).phase == PT_PHASE_READY && !stateOf(s).measured);
    factoryFailure = S_OK;
    pt_appearance next{.font_size_dip = 22, .custom_colors = 1, .background = {17, 34, 51}};
    assert(pt_surface_set_appearance(s, &next, nullptr) == PT_OK && stateOf(s).measured);
    pt_target* target;
    pt_frame frame;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_draw(target, s, PT_DRAW_INSPECT, &frame) == PT_RENDER_FAILED);
    assert(!frame.state.measured && frame.graphics_hr == E_ACCESSDENIED && !devices);
    assert(write(s, snapshot.bytes.substr(snapshot.ready)) == PT_OK);
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    assert(frame.state.measured && readPixels(target, frame).back() == 0xff112233);
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
    assert(!devices);
}

static void invalidateResizeDuringMeasurement(pt_surface* s, auto changeStream)
{
    pauseMeasurement = true;
    auto resize = std::async(std::launch::async, [&] {
        pt_changed_flags flags;
        return pt_surface_resize(s, 24, 8, 16, 32, &flags);
    });
    assert(paused.try_acquire_for(10s));
    changeStream();
    auto before = stateOf(s);
    resume.release();
    assert(resize.get() == PT_INVALID_STATE);
    pauseMeasurement = false;
    auto after = stateOf(s);
    assert(after.cols == before.cols && after.rows == before.rows && after.revision == before.revision);
}

static void streamChangeDuringMeasurement()
{
    auto s = openSurface();
    invalidateResizeDuringMeasurement(s, [&] { assert(pt_surface_end(s, PT_END_CANCEL, nullptr) == PT_OK); });
    pt_surface_destroy(&s);

    Snapshot snapshot("original", {16, 4});
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    invalidateResizeDuringMeasurement(s, [&] {
        assert(pt_surface_begin(s, PT_SOURCE_SNAPSHOT, nullptr) == PT_OK);
        assert(write(s, snapshot.bytes.substr(0, snapshot.ready)) == PT_OK);
    });
    assert(stateOf(s).cols == 16 && stateOf(s).rows == 4 && rowText(s, 0) == "original");
    pt_surface_destroy(&s);
}

static void delayedSnapshot()
{
    Snapshot snapshot(numberedHistory(68) + "\x1b[Hcheckpoint", {80, 4});
    auto bytes = std::string_view(snapshot.bytes);
    const size_t middle = snapshot.ready + (bytes.size() - snapshot.ready) / 2;
    for (size_t length : {size_t(0), snapshot.ready - 1, snapshot.ready, middle}) {
        auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
        pt_target *target, *panel;
        assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
        assert(pt_target_create(PT_TARGET_COMPOSITION, PT_DRIVER_WARP, &panel) == PT_OK);
        auto delivery = std::async(std::launch::async, [&] { return write(s, bytes.substr(0, length)); });
        assert(delivery.wait_for(10s) == std::future_status::ready && delivery.get() == PT_OK);
        auto inspect = std::async(std::launch::async, [&] {
            auto state = stateOf(s);
            pt_frame frame;
            pt_viewport viewport{500, 200, 1, 1};
            assert(pt_surface_set_viewport(s, &viewport, nullptr) == PT_OK);
            assert(pt_surface_set_appearance(s, nullptr, nullptr) == PT_OK);
            assert(pt_target_draw(panel, s, PT_DRAW_INSPECT, &frame) == PT_OK);
            assert(frame.outcome == PT_FRAME_WAITING && !frame.bind_swap_chain && !devices);
            assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_OK && frame.outcome == PT_FRAME_WAITING);
            assert(!devices);
            if (length >= snapshot.ready) {
                assert(state.phase == PT_PHASE_READY && rowText(s, 0).starts_with("checkpoint"));
                if (length == middle) {
                    // Delivery is partway through the next page, not parked at a record boundary.
                    assert(state.restored_primary_rows > 0 && state.snapshot_bytes < length);
                } else {
                    assert(!state.restored_primary_rows && state.snapshot_bytes == snapshot.ready);
                }
                assert(pt_target_draw(target, s, PT_DRAW_INSPECT, &frame) == PT_OK);
                assert(frame.outcome == PT_FRAME_DRAWN && devices == 1);
            }
        });
        assert(inspect.wait_for(10s) == std::future_status::ready);
        inspect.get();
        auto cancel = std::async(std::launch::async, [&] {
            auto before = stateOf(s);
            pt_changed_flags flags;
            assert(pt_surface_end(s, PT_END_CANCEL, &flags) == PT_OK && (flags & PT_CHANGED_STREAM));
            assert(pt_surface_end(s, PT_END_CANCEL, &flags) == PT_OK && !flags);
            assert(pt_surface_end(s, PT_END_EOF, &flags) == PT_INVALID_STATE && !flags);
            auto after = stateOf(s);
            assert(after.phase == PT_PHASE_CANCELLED && after.snapshot_bytes == before.snapshot_bytes);
            if (length >= snapshot.ready) assert(rowText(s, 0).starts_with("checkpoint"));
            assert(write(s, "late") == PT_INVALID_STATE);
        });
        assert(cancel.wait_for(10s) == std::future_status::ready);
        cancel.get();
        pt_target_destroy(&panel);
        pt_target_destroy(&target);
        pt_surface_destroy(&s);
        assert(!devices);
    }

    // Pin an inspected checkpoint inside a real draw while the stream replaces
    // it and retires the decoder. No GPU dependency may delay FINISH.
    auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(write(s, bytes.substr(0, snapshot.ready)) == PT_OK);
    pt_target* target;
    pt_frame frame;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    frame = drawWhilePaused(target, s, PT_DRAW_INSPECT, [&] {
        assert(write(s, bytes.substr(snapshot.ready)) == PT_OK && stateOf(s).phase == PT_PHASE_LIVE);
    });
    assert(frame.state.phase == PT_PHASE_READY && frame.state.snapshot_bytes == snapshot.ready);
    pt_target_destroy(&target);
    auto live = stateOf(s);
    pt_viewport vp{live.cols * live.cell_width_px, live.rows * live.cell_height_px, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    assert(pt_target_create(PT_TARGET_COMPOSITION, PT_DRIVER_WARP, &target) == PT_OK);
    failure = DXGI_ERROR_DEVICE_REMOVED;
    assert(pt_target_draw(target, s, 0, &frame) == PT_DEVICE_LOST && !frame.bind_swap_chain);
    pt_target_destroy(&target);
    failure = S_OK;
    assert(pt_target_create(PT_TARGET_COMPOSITION, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.bind_swap_chain);
    assert(frame.state.phase == PT_PHASE_LIVE && rowText(s, 0).starts_with("checkpoint"));
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
    assert(!devices);
}

static void interruptRestore()
{
    Snapshot snapshot(numberedHistory(68) + numberedHistory(68), {80, 128});
    // READY proves the writer has entered the real decoder. Whichever call
    // wins the surface lock determines the only valid result for the writer.
    auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    auto delivery = std::async(std::launch::async, [&] { return write(s, snapshot.bytes); });
    const auto deadline = std::chrono::steady_clock::now() + 10s;
    while (stateOf(s).phase == PT_PHASE_READING_SNAPSHOT) {
        assert(std::chrono::steady_clock::now() < deadline);
        std::this_thread::yield();
    }
    assert(pt_surface_end(s, PT_END_CANCEL, nullptr) == PT_OK);
    assert(delivery.wait_for(10s) == std::future_status::ready);
    auto after = stateOf(s);
    if (after.phase == PT_PHASE_CANCELLED) {
        assert(after.snapshot_bytes < snapshot.bytes.size() && delivery.get() == PT_CANCELLED);
    } else {
        assert(after.phase == PT_PHASE_ENDED && after.snapshot_bytes == snapshot.bytes.size());
        assert(delivery.get() == PT_OK);
    }
    pt_surface_destroy(&s);

    // Destroy also owns teardown when a source disappears without explicit EOF.
    s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(write(s, snapshot.bytes.substr(0, snapshot.ready)) == PT_OK);
    pt_surface_destroy(&s);
}

namespace {
    constexpr auto redImage = "\x1b[?25l\x1b_Ga=T,i=1,f=24,s=1,v=1,c=1,r=1,C=1;/wAA\x1b\\";
    constexpr auto blueImage = "\x1b[?25l\x1b_Ga=T,i=1,f=24,s=1,v=1,c=1,r=1,C=1;AAD/\x1b\\";

    uint32_t drawPixel(pt_target* target, pt_surface* s)
    {
        pt_frame frame;
        assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
        return readPixels(target, frame).front();
    }
}

static void sharedImages()
{
    uploads = 0;
    auto first = openSurface(), second = openSurface();
    assert(write(first, redImage) == PT_OK && write(second, blueImage) == PT_OK);
    pt_target *a, *b, *automatic;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &a) == PT_OK);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &b) == PT_OK);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_AUTO, &automatic) == PT_OK);
    assert(drawPixel(a, first) == 0xffff0000 && uploads == 1);
    assert(drawPixel(b, first) == 0xffff0000 && uploads == 1);
    assert(write(first, "\x1b_Ga=d,d=a\x1b\\") == PT_OK && drawPixel(a, first) == 0xff0c0c0c);
    assert(write(first, "\x1b_Ga=p,i=1,c=1,r=1,C=1\x1b\\") == PT_OK);
    assert(drawPixel(b, first) == 0xffff0000 && uploads == 1);
    assert(drawPixel(a, second) == 0xff0000ff && uploads == 2);
    assert(drawPixel(a, first) == 0xffff0000 && uploads == 2);
    assert(drawPixel(automatic, first) == 0xffff0000 && uploads == 3);
    assert(liveBitmaps == 3 && devices == 2);
    pt_target_destroy(&a);
    pt_target_destroy(&b);
    pt_target_destroy(&automatic);
    pt_surface_destroy(&first);
    pt_surface_destroy(&second);
    assert(liveBitmaps == 0 && devices == 0);
}

static void evictImages(GpuBitmapCachePolicy policy)
{
    uploads = 0;
    budget = policy;
    auto a = openSurface(), b = openSurface(), c = openSurface();
    assert(write(a, redImage) == PT_OK && write(b, blueImage) == PT_OK && write(c, redImage) == PT_OK);
    pt_target* target;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(drawPixel(target, a) == 0xffff0000 && drawPixel(target, b) == 0xff0000ff);
    assert(drawPixel(target, a) == 0xffff0000 && uploads == 2);
    assert(drawPixel(target, c) == 0xffff0000 && uploads == 3 && liveBitmaps == 2);
    assert(drawPixel(target, a) == 0xffff0000 && uploads == 3); // A was touched more recently than B.
    assert(drawPixel(target, b) == 0xff0000ff && uploads == 4 && liveBitmaps == 2);
    pt_surface_destroy(&a);
    pt_surface_destroy(&b);
    pt_surface_destroy(&c);
    pt_target_destroy(&target);
    assert(!liveBitmaps && !devices);
    budget = unlimited;
}

static void overBudgetFrame()
{
    uploads = peakBitmaps = 0;
    budget = {4, 1};
    auto s = openSurface();
    assert(write(s, "\x1b[?25l\x1b_Ga=T,i=1,f=24,s=1,v=1,c=1,r=1,C=1,z=-1073741825;/wAA\x1b\\"
        "\x1b[2G\x1b_Ga=T,i=2,f=24,s=1,v=1,c=1,r=1,C=1,z=-1;AP8A\x1b\\"
        "\x1b[3G\x1b_Ga=T,i=3,f=24,s=1,v=1,c=1,r=1,C=1;AAD/\x1b\\"
        "\x1b[4G\x1b_Ga=p,i=1,c=1,r=1,C=1,z=1\x1b\\") == PT_OK);
    pt_target* target;
    pt_frame frame;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK);
    auto pixels = readPixels(target, frame);
    auto cw = frame.state.cell_width_px;
    assert(pixels[0] == 0xffff0000 && pixels[cw] == 0xff00ff00 && pixels[2 * cw] == 0xff0000ff && pixels[3 * cw] == 0xffff0000);
    assert(uploads == 3 && peakBitmaps == 3 && liveBitmaps == 1);
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
    assert(!liveBitmaps && !devices);
    budget = unlimited;
}

static void captureFailure()
{
    auto live = openSurface();
    assert(write(live, redImage) == PT_OK);
    pt_target *target, *sibling;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &sibling) == PT_OK);
    pt_frame frame;
    assert(drawPixel(target, live) == 0xffff0000);
    assert(pt_target_draw(sibling, live, 0, &frame) == PT_OK);
    auto before = readPixels(sibling, frame);
    auto count = uploads;

    // Switching surfaces fails during capture, before the renderer is entered.
    collectionFailure = DWRITE_E_FILEACCESS;
    auto unmeasured = openSurface();
    collectionFailure = S_OK;
    pt_frame failed;
    assert(pt_target_draw(target, unmeasured, 0, &failed) == PT_RENDER_FAILED);
    assert(!failed.state.measured && failed.graphics_hr == DWRITE_E_FILEACCESS);
    size_t len;
    assert(pt_target_read_bgra(target, nullptr, 0, 0, &len) == PT_INVALID_ARG);
    assert(readPixels(sibling, frame) == before);
    assert(replies(unmeasured, "live\x1b[14t\x1b[16t\x1b[6n") == "\x1b[1;5R");
    assert(pt_target_draw(target, live, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    assert(readPixels(target, frame) == before && uploads == count && devices == 1);
    pt_surface_destroy(&unmeasured);
    pt_surface_destroy(&live);
    pt_target_destroy(&target);
    pt_target_destroy(&sibling);
    assert(!liveBitmaps && !devices);
}

static void imageFailures()
{
    uploads = 0;
    auto s = openSurface();
    pt_target *target, *sibling;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &sibling) == PT_OK);
    assert(write(s, redImage) == PT_OK);
    assert(drawPixel(target, s) == 0xffff0000 && drawPixel(sibling, s) == 0xffff0000);
    assert(write(s, blueImage) == PT_OK);
    pt_frame frame;
    failAllocation = true;
    assert(pt_target_draw(target, s, 0, &frame) == PT_OUT_OF_MEMORY);
    failAllocation = false;
    assert(readPixels(sibling, frame).front() == 0xffff0000 && !failedBuffers);
    uploadFailure = E_FAIL;
    assert(pt_target_draw(target, s, 0, &frame) == PT_RENDER_FAILED && frame.graphics_hr == uploadFailure);
    assert(liveBitmaps == 1 && readPixels(sibling, frame).front() == 0xffff0000);
    uploadFailure = S_OK;
    // No new VT or force flag: the failed draw must not mark the revision clean.
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    assert(readPixels(target, frame).front() == 0xff0000ff && uploads == 2);
    assert(drawPixel(sibling, s) == 0xff0000ff && uploads == 2);

    assert(write(s, redImage) == PT_OK);
    uploadFailure = DXGI_ERROR_DEVICE_REMOVED;
    assert(pt_target_draw(target, s, 0, &frame) == PT_DEVICE_LOST && frame.graphics_hr == uploadFailure);
    flushReleases();
    assert(devices == 1);
    uploadFailure = S_OK;
    assert(pt_target_draw(sibling, s, 0, &frame) == PT_DEVICE_LOST);
    assert(replies(s, "\x1b[6n") == "\x1b[1;1R");
    pt_target_destroy(&target);
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(drawPixel(target, s) == 0xffff0000 && uploads == 3 && devices == 2);
    // Outside the GPU lock even a clean draw must retire its generation's cache.
    removal = DXGI_ERROR_DEVICE_RESET;
    assert(pt_target_draw(target, s, 0, &frame) == PT_DEVICE_LOST);
    flushReleases();
    assert(replies(s, "ok\x1b[6n") == "\x1b[1;3R");
    pt_target_destroy(&target);
    pt_target_destroy(&sibling);
    pt_surface_destroy(&s);
    assert(!devices && !liveBitmaps);
}

static void concurrentImages()
{
    pt_config config{8, 2};
    pt_target* target;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    auto s = openSurface(&config);
    auto whileDrawing = [&](auto mutate, uint32_t nextColor) {
        auto frame = drawWhilePaused(target, s, PT_DRAW_INSPECT, mutate);
        auto after = stateOf(s);
        auto checkImage = [&](uint32_t color) {
            auto pixels = readPixels(target, frame);
            for (uint32_t y = 0; y < frame.viewport.height_px; ++y) {
                for (uint32_t x = 0; x < frame.viewport.width_px; ++x) {
                    auto inside = x < frame.state.cell_width_px && y < frame.state.cell_height_px;
                    assert(pixels[y * frame.viewport.width_px + x] == (inside ? color : 0xff0c0c0c));
                }
            }
        };
        checkImage(0xffff0000);
        assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
        assert(frame.state.revision == after.revision && frame.state.phase == PT_PHASE_LIVE);
        checkImage(nextColor);
    };
    assert(write(s, redImage) == PT_OK);
    whileDrawing([&] { assert(write(s, blueImage) == PT_OK); }, 0xff0000ff);
    assert(write(s, redImage) == PT_OK);
    whileDrawing([&] { assert(write(s, "\x1b_Ga=d,d=I,i=1\x1b\\") == PT_OK); }, 0xff0c0c0c);
    assert(write(s, redImage) == PT_OK);
    whileDrawing([&] {
        pt_changed_flags changed;
        assert(pt_surface_reset(s, &changed) == PT_OK && write(s, "\x1b[?25l") == PT_OK);
    }, 0xff0c0c0c);
    pt_surface_destroy(&s);

    Snapshot snapshot(redImage, config);
    s = openSurface(&config, PT_SOURCE_SNAPSHOT);
    std::string_view bytes = snapshot.bytes;
    assert(write(s, bytes.substr(0, snapshot.ready)) == PT_OK);
    auto remaining = advanceRecord(s, bytes.substr(snapshot.ready));
    whileDrawing([&] { assert(write(s, std::string(remaining) + blueImage) == PT_OK); }, 0xff0000ff);
    pt_surface_destroy(&s);
    pt_target_destroy(&target);
    assert(!devices && !liveBitmaps);
}

static void hardwareIfAvailable()
{
    allowHardware = true;
    pt_surface* s;
    pt_target* target;
    pt_config config{10, 1};
    s = openSurface(&config);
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
    measuredGeometry();
    asciiRows();
    evictText({SIZE_MAX, 2});
    evictText({1350, SIZE_MAX}); // Room for two small outline entries, but not three.
    cacheKeys();
    textLifetime();
    unicodeRows();
    emojiRows();
    scriptRows();
    uniformFit();
    pngFailure();
    pt_surface* s;
    pt_target *a, *b;
    pt_frame frame;
    pt_config config{10, 1};
    s = openSurface(&config);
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
    selectorFallback();
    monochromeEmoji();
    colorPaths();
    textAdmission(defaultTextBudget, 64, true);
    textAdmission(defaultTextBudget, 65, false);
    textAdmission({1, SIZE_MAX}, 2, false);
    privatePreeditShaping();
    cachedAfterLoss();
    joinedFallback();
    mixedScripts();
    restrictedFallback();
    textBudget = {}; // Force both draws of the same revision through the fault seam.
    shapingErrors();
    textBudget = defaultTextBudget;
    concurrentShaping();
    concurrentSelection();
    hardwareIfAvailable();
    lossAfterSubmission(true);
    lossAfterSubmission(false);
    measurementFailure();
    resizeUnmeasuredGrid();
    missingFamily();
    writeDuringMeasurement();
    unmeasuredCheckpoint();
    streamChangeDuringMeasurement();
    delayedSnapshot();
    interruptRestore();
    sharedImages();
    evictImages({9, unlimited.maxEntries}); // Three RGB bytes expand to four resident BGRA bytes.
    evictImages({unlimited.maxBytes, 2});
    overBudgetFrame();
    captureFailure();
    imageFailures();
    concurrentImages();
    puts("Terminal graphics tests passed.");
}
