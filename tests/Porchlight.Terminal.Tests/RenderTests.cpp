#include "Test.h"
#include <algorithm>
#define NOMINMAX
#include <dxgi1_3.h>
#include <filesystem>
#include <fstream>
#include <vector>

namespace {
    constexpr uint32_t dark = 0xff0c0c0c, white = 0xffffffff, rgb = 0xff123456;

    struct Pixels {
        uint32_t width, height, cw, ch;
        std::vector<uint32_t> data;

        Pixels(pt_target* target, const pt_frame& frame) : width(frame.viewport.width_px), height(frame.viewport.height_px),
            cw(frame.state.cell_width_px), ch(frame.state.cell_height_px), data(readPixels(target, frame)) {}

        uint32_t at(uint32_t x, uint32_t y) const { return data.at(size_t(y) * width + x); }

        std::vector<uint32_t> cell(uint32_t col, uint32_t row) const
        {
            std::vector<uint32_t> values;
            for (auto y = row * ch; y < (row + 1) * ch; ++y)
                for (auto x = col * cw; x < (col + 1) * cw; ++x) values.push_back(at(x, y));
            return values;
        }

        bool solid(uint32_t col, uint32_t row, uint32_t color) const
        {
            return std::ranges::all_of(cell(col, row), [=](auto p) { return p == color; });
        }
    };

    struct OffscreenFixture {
        pt_surface* s{};
        pt_target* target{};

        explicit OffscreenFixture(uint8_t cursor = PT_CURSOR_BLOCK, uint32_t driver = PT_DRIVER_WARP)
        {
            pt_appearance appearance{.default_cursor_style = cursor};
            pt_config config{16, 4, &appearance};
            assert(pt_surface_create(&config, &s) == PT_OK);
            assert(pt_target_create(PT_TARGET_OFFSCREEN, driver, &target) == PT_OK);
        }

        ~OffscreenFixture() { pt_target_destroy(&target); pt_surface_destroy(&s); }

        pt_frame draw(uint32_t outcome = PT_FRAME_DRAWN, uint32_t flags = 0)
        {
            pt_frame frame{};
            auto status = pt_target_draw(target, s, flags, &frame);
            if (status) std::fprintf(stderr, "%s (hr=%08x)\n", pt_result_string(status), unsigned(frame.graphics_hr));
            assert(status == PT_OK && frame.outcome == outcome && !frame.bind_swap_chain && !frame.graphics_hr);
            return frame;
        }

        Pixels paint(std::string_view vt)
        {
            assert(write(s, vt) == PT_OK);
            return Pixels(target, draw());
        }
    };

    void readback()
    {
        OffscreenFixture fixture;
        auto target = fixture.target;
        size_t len;
        assert(pt_target_read_bgra(target, nullptr, 0, 0, &len) == PT_INVALID_ARG);
        auto pixels = fixture.paint("\x1b[?25l");
        assert(pixels.width == pixels.cw * 16 && pixels.height == pixels.ch * 4);
        assert(std::ranges::all_of(pixels.data, [](auto p) { return p == dark; }));
        auto clean = fixture.draw(PT_FRAME_UNCHANGED);
        assert(Pixels(target, clean).data == pixels.data);
        fixture.draw(PT_FRAME_DRAWN, PT_DRAW_FORCE);
        assert(pt_target_read_bgra(target, nullptr, 1, 0, &len) == PT_INVALID_ARG);
        assert(pt_target_read_bgra(target, nullptr, 0, 0, nullptr) == PT_INVALID_ARG);
        assert(pt_target_read_bgra(target, nullptr, 0, pixels.width * 4 - 1, &len) == PT_INVALID_ARG);
        auto stride = pixels.width * 4 + 3;
        std::vector<uint8_t> bytes(size_t(stride) * pixels.height, 42);
        assert(pt_target_read_bgra(target, bytes.data(), bytes.size() - 1, stride, &len) == PT_BUFFER_TOO_SMALL);
        assert(len == bytes.size() && std::ranges::all_of(bytes, [](auto b) { return b == 42; }));
        assert(pt_target_read_bgra(target, bytes.data(), bytes.size(), stride, &len) == PT_OK && len == bytes.size());
        for (size_t i = 0; i < bytes.size(); i += stride)
            assert(bytes[i] == 12 && bytes[i + stride - 4] == 255 && bytes[i + stride - 3] == 42);
    }

    void specimen(uint32_t driver)
    {
        OffscreenFixture fixture(PT_CURSOR_BLOCK, driver);
        auto initial = stateOf(fixture.s);
        pt_viewport vp{initial.cell_width_px * 16 + 1, initial.cell_height_px * 4 + 1, 1, 1};
        assert(pt_surface_set_viewport(fixture.s, &vp, nullptr) == PT_OK);
        wchar_t* exe;
        assert(!_get_wpgmptr(&exe));
        std::ifstream file(std::filesystem::path(exe).parent_path() / "TerminalSpecimen.vt", std::ios::binary);
        std::string data(std::istreambuf_iterator<char>(file), {});
        assert(data.starts_with("\x1b[48;2;18;52;86m  \x1b[0m \x1b[44m  \x1b[0m"));
        assert(data.ends_with("\x1b[?2004h\x1b[3;1H\x1b[1;36mHello, 界!\x1b[0m\x1b[6n"));
        auto split = data.find("界") + 1;
        pt_write_result reply;
        uint8_t buf[32];
        assert(write(fixture.s, data.substr(0, split), &reply) == PT_OK && !reply.reply_remaining);
        assert(write(fixture.s, data.substr(split), &reply, buf, sizeof buf) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(buf), reply.reply_len) == "\x1b[3;11R");
        size_t len;
        assert(pt_surface_read_row_utf8(fixture.s, 2, buf, sizeof buf, &len) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(buf), len) == "Hello, 界!");
        auto frame = fixture.draw();
        assert(frame.state.cursor_col == 10 && frame.state.cursor_row == 2 && frame.state.input_modes == PT_BRACKETED_PASTE);
        assert(frame.state.active_screen == PT_PRIMARY && !frame.state.kitty_keyboard_flags && !frame.state.render_hold);
        Pixels p(fixture.target, frame);
        assert(p.solid(0, 0, rgb) && p.solid(1, 0, rgb) && p.solid(2, 0, dark));
        assert(p.solid(3, 0, 0xff81a2be) && p.solid(4, 0, 0xff81a2be));
        // Compare ink envelopes, not individual antialiased edge pixels.
        auto ink = [&](uint32_t col, uint32_t row, int red, int green, int blue) {
            int r = 0, g = 0, b = 0;
            for (auto pixel : p.cell(col, row)) {
                r = std::max(r, int((pixel >> 16) & 255));
                g = std::max(g, int((pixel >> 8) & 255));
                b = std::max(b, int(pixel & 255));
            }
            return std::abs(r - red) < 32 && std::abs(g - green) < 32 && std::abs(b - blue) < 32;
        };
        assert(ink(6, 1, 255, 135, 0) && ink(7, 1, 255, 120, 90));
        assert(ink(0, 2, 138, 190, 183));
        assert(p.solid(6, 2, dark));
        for (auto col : {0u, 7u, 8u, 9u}) assert(!p.solid(col, 2, dark));
        assert(p.solid(10, 2, white) && p.solid(11, 2, dark));
        for (uint32_t y = 0; y < vp.height_px; ++y) assert(p.at(vp.width_px - 1, y) == dark);
        for (uint32_t x = 0; x < vp.width_px; ++x) assert(p.at(x, vp.height_px - 1) == dark);
    }

    void recolor()
    {
        OffscreenFixture fixture;
        auto before = fixture.paint("\x1b[44m \x1b[48;5;196m \x1b[0;7m \x1b[0m \x1b[6");
        assert(before.solid(0, 0, 0xff81a2be) && before.solid(1, 0, 0xffff0000));
        pt_rgb palette[256]{};
        palette[4] = {18, 52, 86};
        pt_appearance appearance{.palette = palette, .palette_count = 16, .custom_colors = 1,
            .foreground = {1, 2, 3}, .background = {4, 5, 6}, .cursor = {7, 8, 9}};
        pt_layout_result layout;
        assert(pt_surface_set_appearance(fixture.s, &appearance, &layout) == PT_OK);
        assert(layout.changed == (PT_CHANGED_STATE | PT_CHANGED_FRAME) && !layout.graphics_hr);
        palette[4] = {};
        Pixels ansi(fixture.target, fixture.draw());
        assert(ansi.solid(0, 0, rgb) && ansi.solid(1, 0, 0xffff0000));
        assert(ansi.solid(2, 0, 0xff010203) && ansi.solid(3, 0, 0xff040506) && ansi.solid(4, 0, 0xff070809));
        // The unfinished DECSCUSR crosses an appearance change, not a VT reset.
        auto bar = fixture.paint(" q\x1b]4;4;#654321\x07\x1b]11;#abcdef\x07");
        assert(bar.solid(0, 0, 0xff654321) && bar.solid(3, 0, 0xffabcdef));
        palette[196] = {18, 52, 86};
        appearance.palette_count = 256;
        appearance.default_cursor_style = PT_CURSOR_UNDERLINE;
        assert(pt_surface_set_appearance(fixture.s, &appearance, &layout) == PT_OK);
        Pixels full(fixture.target, fixture.draw());
        assert(full.solid(0, 0, 0xff654321) && full.solid(1, 0, rgb) && full.solid(3, 0, 0xffabcdef));
        assert(full.cell(4, 0) == bar.cell(4, 0));
        auto reset = fixture.paint("\x1b[0 q\x1b]104\x07\x1b]111\x07");
        assert(reset.solid(0, 0, 0xff000000) && reset.solid(3, 0, 0xff040506));
        assert(reset.at(4 * reset.cw, 0) == 0xff040506 && reset.at(4 * reset.cw, reset.ch - 1) == 0xff070809);
        assert(pt_surface_set_appearance(fixture.s, nullptr, &layout) == PT_OK);
        auto defaults = fixture.paint("\x1b[0 q");
        assert(defaults.data == before.data);
    }

    void fonts()
    {
        OffscreenFixture fixture;
        auto initial = fixture.paint("\x1b[?25lM\x1b[1mM\x1b[0;3mM\x1b[1mM");
        pt_layout_result layout;
        auto change = [&](const pt_appearance& appearance) {
            assert(pt_surface_set_appearance(fixture.s, &appearance, &layout) == PT_OK);
            assert((layout.changed & PT_CHANGED_FRAME) && !layout.graphics_hr);
            return Pixels(fixture.target, fixture.draw());
        };
        const uint8_t missing[] = "Porchlight No Such Font";
        auto fallback = change({missing, sizeof missing - 1});
        assert(stateOf(fixture.s).font_fallback && fallback.data == initial.data);
        uint8_t family[] = "Consolas";
        pt_appearance appearance{family, sizeof family - 1};
        // Compare the glyph ink, not the amount of background in each cell box.
        auto ink = [](const Pixels& pixels) {
            auto glyph = pixels.cell(0, 0);
            std::erase(glyph, dark);
            assert(!glyph.empty() && glyph.size() < pixels.cw * pixels.ch);
            return glyph;
        };
        auto regular = change(appearance);
        assert(!stateOf(fixture.s).font_fallback);
        const uint8_t courier[] = "Courier New";
        auto other = change({courier, sizeof courier - 1});
        assert(!stateOf(fixture.s).font_fallback && ink(regular) != ink(other));
        assert(change(appearance).data == regular.data);
        appearance.font_weight = 700;
        auto bold = change(appearance);
        assert(regular.cw == bold.cw && regular.ch == bold.ch && !(layout.changed & PT_CHANGED_CELL_SIZE));
        assert(bold.cell(0, 0) != regular.cell(0, 0) && bold.cell(0, 0) == regular.cell(1, 0));
        assert(bold.cell(2, 0) == regular.cell(3, 0));
        pt_appearance maximum{.font_size_dip = 256, .font_weight = 1000};
        assert(pt_surface_set_appearance(fixture.s, &maximum, &layout) == PT_OK);
        appearance.font_size_dip = 24;
        auto larger = change(appearance);
        assert(larger.cw > bold.cw && larger.ch > bold.ch && (layout.changed & PT_CHANGED_CELL_SIZE));
        assert(ink(larger).size() > ink(bold).size());
        family[0] = '!'; // The next measurement must use our own copy.
        pt_viewport vp{larger.width, larger.height, 1.5f, 1.5f};
        assert(pt_surface_set_viewport(fixture.s, &vp, &layout) == PT_OK);
        auto scaled = fixture.draw().state;
        assert(!scaled.font_fallback && scaled.cell_height_px > larger.ch && scaled.cell_width_px > larger.cw);
        assert(scaled.cols == vp.width_px / scaled.cell_width_px && scaled.rows == vp.height_px / scaled.cell_height_px);
        auto restored = change({});
        assert(restored.cw < scaled.cell_width_px && restored.ch < scaled.cell_height_px);
        assert(stateOf(fixture.s).cols == vp.width_px / restored.cw);
        assert(stateOf(fixture.s).rows == vp.height_px / restored.ch);
    }

    void textStyles()
    {
        OffscreenFixture fixture;
        auto p = fixture.paint("\x1b[?25lM\x1b[1mM\x1b[0;3mM\x1b[0;2mM\x1b[0;1;3mM"
            "\x1b[0;38;2;18;52;86;48;2;255;255;255;7m M\x1b[0;8;4;48;2;18;52;86mM\x1b[0;48;5;196m ");
        auto normal = p.cell(0, 0);
        assert(!p.solid(0, 0, dark));
        for (auto col : {1u, 2u, 3u, 4u}) assert(!p.solid(col, 0, dark) && normal != p.cell(col, 0));
        assert(p.cell(1, 0) != p.cell(4, 0) && p.cell(2, 0) != p.cell(4, 0));
        auto light = [](const auto& cell) {
            uint32_t total = 0;
            for (auto px : cell) total += (px & 255) + ((px >> 8) & 255) + ((px >> 16) & 255) - 36;
            return total;
        };
        assert(light(p.cell(3, 0)) < light(normal));
        assert(p.solid(5, 0, rgb) && !p.solid(6, 0, rgb) && p.solid(7, 0, rgb));
        assert(p.solid(8, 0, 0xffff0000));
    }

    void decorations()
    {
        OffscreenFixture fixture;
        auto p = fixture.paint("\x1b[?25l\x1b[4:1m \x1b[4:2m \x1b[4:3m \x1b[4:4m \x1b[4:5m \x1b[0;9m \x1b[0;53m ");
        for (uint32_t col = 0; col < 7; ++col) {
            assert(!p.solid(col, 0, dark));
            for (uint32_t prev = 0; prev < col; ++prev) assert(p.cell(col, 0) != p.cell(prev, 0));
        }
        for (uint32_t x = 0; x < p.cw; ++x) {
            assert(p.at(6 * p.cw + x, 0) != dark);
            int single = 0, twice = 0;
            for (uint32_t y = p.ch / 2; y < p.ch; ++y) {
                single += p.at(x, y) != dark;
                twice += p.at(p.cw + x, y) != dark;
            }
            assert(single > 0 && twice == 2 * single);
        }
        assert(p.solid(7, 0, dark) && p.solid(2, 1, dark));
    }

    void cursors()
    {
        for (uint8_t style = 0; style <= PT_CURSOR_BLOCK_HOLLOW; ++style) {
            OffscreenFixture fixture(style);
            Pixels p(fixture.target, fixture.draw());
            for (uint32_t y = 0; y < p.ch; ++y) {
                for (uint32_t x = 0; x < p.cw; ++x) {
                    bool on = style == PT_CURSOR_BLOCK || (style == PT_CURSOR_BAR && x < 2) ||
                        (style == PT_CURSOR_UNDERLINE && y + 2 >= p.ch) ||
                        (style == PT_CURSOR_BLOCK_HOLLOW && (!x || !y || x + 1 == p.cw || y + 1 == p.ch));
                    assert(p.at(x, y) == (on ? white : dark));
                }
            }
            assert(p.solid(1, 0, dark) && p.solid(0, 1, dark));
            auto overrideStyle = style == PT_CURSOR_BAR ? "\x1b[2 q" : "\x1b[6 q";
            assert(fixture.paint(overrideStyle).data != p.data);
            assert(fixture.paint("\x1b[0 q").data == p.data);
            assert(fixture.paint("\x1b[?25l").solid(0, 0, dark));
        }
        OffscreenFixture fixture;
        auto block = fixture.paint("M\r");
        assert(block.at(0, 0) == white && !block.solid(0, 0, white));
        assert(std::ranges::any_of(block.cell(0, 0), [](auto p) { return (p & 255) < 128; }));
        assert(pt_surface_set_focused(fixture.s, 0, nullptr) == PT_OK);
        auto unfocused = fixture.paint("\x1b[2K");
        assert(unfocused.at(0, 0) == white && unfocused.at(1, 1) == dark);
        assert(pt_surface_set_focused(fixture.s, 1, nullptr) == PT_OK);
        auto wide = fixture.paint(" 界\x1b[1;2H");
        assert(wide.at(wide.cw, 0) == white && wide.at(3 * wide.cw - 1, 0) == white);
        assert(wide.solid(0, 0, dark) && wide.solid(3, 0, dark));
        assert(fixture.paint("\x1b[1;3H").data == wide.data);
        auto bar = fixture.paint("\x1b[6 q");
        assert(bar.at(bar.cw, 0) == white && bar.at(bar.cw + 2, 0) != white);
        auto wrapped = fixture.paint("\x1b[2J\x1b[1;16H界\x1b[1;16H\x1b[2 q");
        assert(wrapped.solid(15, 0, white));
    }

    void synchronizedOutput()
    {
        OffscreenFixture fixture;
        auto before = fixture.paint("\x1b[?25l\x1b[48;2;18;52;86m ");
        pt_changed_flags flags;
        assert(write(fixture.s, "\x1b[?2026h\r\x1b[44m ", nullptr, nullptr, 0, &flags) == PT_OK);
        assert((flags & PT_CHANGED_STATE) && !(flags & PT_CHANGED_FRAME));
        auto held = fixture.draw(PT_FRAME_HELD, PT_DRAW_FORCE);
        assert(Pixels(fixture.target, held).data == before.data);
        pt_viewport vp{before.width + 7, before.height + 3, 1.5f, 1.5f};
        pt_layout_result layout;
        assert(pt_surface_set_viewport(fixture.s, &vp, &layout) == PT_OK && !(layout.changed & PT_CHANGED_FRAME));
        auto resized = fixture.draw(PT_FRAME_HELD);
        assert(resized.viewport.width_px == vp.width_px && resized.viewport.height_px == vp.height_px);
        assert(resized.state.render_hold && resized.state.revision > held.state.revision);
        assert(resized.state.cell_height_px > before.ch && resized.state.cell_width_px > before.cw);
        assert(Pixels(fixture.target, held).data == before.data);
        assert(write(fixture.s, "\x1b[?2026l", nullptr, nullptr, 0, &flags) == PT_OK && (flags & PT_CHANGED_FRAME));
        auto frame = fixture.draw();
        Pixels after(fixture.target, frame);
        assert(after.width == vp.width_px && after.height == vp.height_px && after.solid(0, 0, 0xff81a2be));
        assert(pt_surface_resize(fixture.s, 8, 2, 0, 0, &flags) == PT_OK);
        auto tight = fixture.draw();
        assert(tight.viewport.scale_x == 1 && tight.viewport.scale_y == 1);
        assert(tight.viewport.width_px == 8 * after.cw && tight.viewport.height_px == 2 * after.ch);
        assert(pt_surface_resize(fixture.s, 8, 2, 4096, 1, &flags) == PT_OK);
        assert(pt_target_draw(fixture.target, fixture.s, 0, &frame) == PT_INVALID_ARG);
    }

    void composition()
    {
        pt_surface* s;
        pt_target* target;
        pt_frame frame;
        assert(pt_surface_create(nullptr, &s) == PT_OK);
        assert(pt_target_create(PT_TARGET_COMPOSITION, PT_DRIVER_WARP, &target) == PT_OK);
        assert(pt_target_draw(target, s, 0, &frame) == PT_INVALID_ARG);
        pt_viewport vp{400, 180, 1.25f, 2};
        assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
        assert(write(s, "\x1b[?2026hhello") == PT_OK);
        assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_OK);
        assert(frame.outcome == PT_FRAME_HELD && !frame.bind_swap_chain);
        assert(write(s, "\x1b[?2026l") == PT_OK);
        assert(pt_target_draw(target, s, 0, &frame) == PT_OK);
        assert(frame.outcome == PT_FRAME_DRAWN && frame.bind_swap_chain);
        auto chain = static_cast<IDXGISwapChain2*>(frame.bind_swap_chain);
        DXGI_SWAP_CHAIN_DESC1 desc;
        DXGI_MATRIX_3X2_F matrix;
        UINT presents;
        assert(SUCCEEDED(chain->GetLastPresentCount(&presents)) && presents == 1);
        assert(SUCCEEDED(chain->GetDesc1(&desc)) && desc.Width == 400 && desc.Height == 180);
        assert(desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM && desc.BufferCount == 2);
        assert(desc.AlphaMode == DXGI_ALPHA_MODE_PREMULTIPLIED && desc.SwapEffect == DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL);
        assert(SUCCEEDED(chain->GetMatrixTransform(&matrix)) && matrix._11 == 0.8f && matrix._22 == 0.5f);
        size_t len;
        assert(pt_target_read_bgra(target, nullptr, 0, 0, &len) == PT_INVALID_ARG);
        assert(pt_target_draw(target, s, 0, &frame) == PT_OK && !frame.bind_swap_chain && frame.outcome == PT_FRAME_UNCHANGED);
        assert(write(s, "\x1b[?2026h") == PT_OK);
        vp = {500, 200, 2, 1};
        assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
        assert(pt_target_draw(target, s, 0, &frame) == PT_OK && !frame.bind_swap_chain && frame.outcome == PT_FRAME_HELD);
        assert(SUCCEEDED(chain->GetDesc1(&desc)) && desc.Width == 400 && desc.Height == 180);
        assert(SUCCEEDED(chain->GetLastPresentCount(&presents)) && presents == 1);
        assert(write(s, "\x1b[?2026l") == PT_OK);
        assert(pt_target_draw(target, s, 0, &frame) == PT_OK && !frame.bind_swap_chain && frame.outcome == PT_FRAME_DRAWN);
        assert(SUCCEEDED(chain->GetDesc1(&desc)) && desc.Width == 500 && desc.Height == 200);
        assert(SUCCEEDED(chain->GetMatrixTransform(&matrix)) && matrix._11 == 0.5f && matrix._22 == 1);
        vp.scale_x = 1;
        assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
        assert(pt_target_draw(target, s, 0, &frame) == PT_OK && !frame.bind_swap_chain);
        assert(SUCCEEDED(chain->GetMatrixTransform(&matrix)) && matrix._11 == 1 && matrix._22 == 1);
        pt_changed_flags changed;
        assert(pt_surface_resize(s, 10, 4, 0, 0, &changed) == PT_OK);
        assert(pt_target_draw(target, s, 0, &frame) == PT_INVALID_ARG);
        pt_target_destroy(&target);
        pt_surface_destroy(&s);
    }

    void contracts()
    {
        static_assert(PT_DEVICE_LOST == 6 && PT_RENDER_FAILED == 7 && PT_CHANGED_CELL_SIZE == 128 && PT_CHANGED_STATE == 256);
        static_assert(PT_INVALID_STATE == 8 && PT_CANCELLED == 9 && PT_CHANGED_STREAM == 512);
        static_assert(PT_SOURCE_SNAPSHOT == 2 && PT_PHASE_CANCELLED == 6 && PT_END_CANCEL == 1);
        static_assert(PT_DRAW_INSPECT == 2 && PT_FRAME_WAITING == 3);
        static_assert(sizeof(pt_rgb) == 3 && alignof(pt_rgb) == 1);
        static_assert(offsetof(pt_rgb, r) == 0 && offsetof(pt_rgb, g) == 1 && offsetof(pt_rgb, b) == 2);
        static_assert(sizeof(pt_appearance) == 56 && alignof(pt_appearance) == 8);
        static_assert(offsetof(pt_appearance, font_family_utf8) == 0 && offsetof(pt_appearance, font_family_len) == 8);
        static_assert(offsetof(pt_appearance, palette) == 16 && offsetof(pt_appearance, font_size_dip) == 24);
        static_assert(offsetof(pt_appearance, scrollback_rows) == 28 && offsetof(pt_appearance, font_weight) == 32);
        static_assert(offsetof(pt_appearance, palette_count) == 34 && offsetof(pt_appearance, default_cursor_style) == 36);
        static_assert(offsetof(pt_appearance, disable_scrollback) == 37 && offsetof(pt_appearance, custom_colors) == 38);
        static_assert(offsetof(pt_appearance, _reserved0) == 39 && offsetof(pt_appearance, foreground) == 40);
        static_assert(offsetof(pt_appearance, _reserved1) == 43 && offsetof(pt_appearance, background) == 44);
        static_assert(offsetof(pt_appearance, _reserved2) == 47);
        static_assert(offsetof(pt_appearance, cursor) == 48 && offsetof(pt_appearance, _reserved3) == 51);
        static_assert(sizeof(pt_config) == 16 && alignof(pt_config) == 8 && offsetof(pt_config, appearance) == 8);
        static_assert(offsetof(pt_config, cols) == 0 && offsetof(pt_config, rows) == 4);
        static_assert(sizeof(pt_layout_result) == 8 && alignof(pt_layout_result) == 4);
        static_assert(offsetof(pt_layout_result, changed) == 0 && offsetof(pt_layout_result, graphics_hr) == 4);
        static_assert(sizeof(pt_state) == 88 && alignof(pt_state) == 8 && offsetof(pt_state, viewport_active) == 12);
        static_assert(offsetof(pt_state, cols) == 0 && offsetof(pt_state, rows) == 2);
        static_assert(offsetof(pt_state, cursor_col) == 4 && offsetof(pt_state, cursor_row) == 6);
        static_assert(offsetof(pt_state, cursor_visible) == 8 && offsetof(pt_state, cursor_pending_wrap) == 9);
        static_assert(offsetof(pt_state, active_screen) == 10 && offsetof(pt_state, render_hold) == 11);
        static_assert(offsetof(pt_state, measured) == 13 && offsetof(pt_state, font_fallback) == 14);
        static_assert(offsetof(pt_state, _reserved0) == 15 && offsetof(pt_state, _reserved1) == 36);
        static_assert(offsetof(pt_state, input_modes) == 20 && offsetof(pt_state, cell_height_px) == 28);
        static_assert(offsetof(pt_state, kitty_keyboard_flags) == 16 && offsetof(pt_state, cell_width_px) == 24);
        static_assert(offsetof(pt_state, phase) == 32 && offsetof(pt_state, total_rows) == 40);
        static_assert(offsetof(pt_state, scroll_offset) == 48 && offsetof(pt_state, visible_rows) == 56);
        static_assert(offsetof(pt_state, revision) == 64 && offsetof(pt_state, snapshot_bytes) == 72);
        static_assert(offsetof(pt_state, restored_primary_rows) == 80);
        static_assert(sizeof(pt_viewport) == 16 && alignof(pt_viewport) == 4);
        static_assert(offsetof(pt_viewport, width_px) == 0 && offsetof(pt_viewport, height_px) == 4);
        static_assert(offsetof(pt_viewport, scale_x) == 8 && offsetof(pt_viewport, scale_y) == 12);
        static_assert(offsetof(pt_frame, state) == 0 && offsetof(pt_snapshot_info, total_len) == 0);
        static_assert(sizeof(pt_frame) == 120 && alignof(pt_frame) == 8 && offsetof(pt_frame, viewport) == 88);
        static_assert(offsetof(pt_frame, bind_swap_chain) == 104 && offsetof(pt_frame, outcome) == 112);
        static_assert(offsetof(pt_frame, graphics_hr) == 116);
        static_assert(sizeof(pt_snapshot_info) == 16 && alignof(pt_snapshot_info) == 8 && offsetof(pt_snapshot_info, ready_len) == 8);
        assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_AUTO, nullptr) == PT_INVALID_ARG);
        pt_target* t = reinterpret_cast<pt_target*>(1);
        assert(pt_target_create(2, 0, &t) == PT_INVALID_ARG && !t);
        assert(pt_target_create(PT_TARGET_OFFSCREEN, 2, &t) == PT_INVALID_ARG && !t);
        OffscreenFixture fixture;
        pt_frame frame{};
        frame.outcome = PT_FRAME_DRAWN;
        frame.graphics_hr = -1;
        assert(pt_target_draw(nullptr, fixture.s, 0, &frame) == PT_INVALID_ARG && !frame.outcome && !frame.graphics_hr);
        assert(pt_target_draw(fixture.target, nullptr, 0, &frame) == PT_INVALID_ARG);
        assert(pt_target_draw(fixture.target, fixture.s, 0, nullptr) == PT_INVALID_ARG);
        assert(pt_target_draw(fixture.target, fixture.s, 4, &frame) == PT_INVALID_ARG);
        size_t len;
        assert(pt_target_read_bgra(nullptr, nullptr, 0, 0, &len) == PT_INVALID_ARG);
        OffscreenFixture second;
        fixture.draw();
        assert(pt_target_draw(fixture.target, second.s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
        assert(write(second.s, "\x1b[?2026h") == PT_OK);
        second.draw(PT_FRAME_HELD);
        assert(pt_target_read_bgra(second.target, nullptr, 0, 0, &len) == PT_INVALID_ARG);
        pt_target_destroy(&second.target);
        assert(!second.target);
        pt_target_destroy(nullptr);
    }

    void explicitGrid()
    {
        OffscreenFixture fixture(PT_CURSOR_BAR);
        auto initial = fixture.paint("\x1b[4mW!");
        pt_viewport scaled{initial.width * 2, initial.height * 2, 2, 2};
        assert(pt_surface_set_viewport(fixture.s, &scaled, nullptr) == PT_OK);
        auto scaledState = fixture.draw().state;
        pt_changed_flags flags;
        assert(pt_surface_resize(fixture.s, 16, 4, 0, 0, &flags) == PT_OK && !(flags & PT_CHANGED_CELL_SIZE));
        auto tight = fixture.draw();
        assert(tight.viewport.scale_x == 1 && tight.viewport.scale_y == 1);
        assert(tight.state.cell_width_px == scaledState.cell_width_px && tight.state.cell_height_px == scaledState.cell_height_px);
        auto preserved = fixture.paint("\x1b[H\x1b[4mW!");
        assert(preserved.at(2 * preserved.cw + 1, 0) == white && preserved.at(2 * preserved.cw + 2, 0) == dark);
        assert(pt_surface_resize(fixture.s, 16, 4, preserved.cw, preserved.ch, &flags) == PT_OK);
        auto explicitSize = Pixels(fixture.target, fixture.draw());
        assert(preserved.cell(0, 0) == explicitSize.cell(0, 0));
        assert(pt_surface_set_viewport(fixture.s, &scaled, nullptr) == PT_OK);
        assert(pt_surface_resize(fixture.s, 16, 4, initial.cw, initial.ch, &flags) == PT_OK);
        auto after = fixture.paint("\x1b[H\x1b[4mW!");
        assert(after.cell(0, 0) == initial.cell(0, 0));
        assert(after.cell(2, 0) == initial.cell(2, 0));
        assert(pt_surface_resize(fixture.s, 16, 4, 0, initial.ch, &flags) == PT_OK);
        assert(!stateOf(fixture.s).cell_width_px && stateOf(fixture.s).cell_height_px == initial.ch);
        pt_frame frame;
        assert(pt_target_draw(fixture.target, fixture.s, 0, &frame) == PT_INVALID_ARG);
        assert(pt_surface_resize(fixture.s, 16, 4, initial.cw, 0, &flags) == PT_OK);
        assert(stateOf(fixture.s).cell_width_px == initial.cw && !stateOf(fixture.s).cell_height_px);
        assert(pt_target_draw(fixture.target, fixture.s, 0, &frame) == PT_INVALID_ARG);
    }
}

void renderTests()
{
    composition();
    explicitGrid();
    synchronizedOutput();
    cursors();
    decorations();
    textStyles();
    recolor();
    fonts();
    specimen(PT_DRIVER_WARP);
    specimen(PT_DRIVER_AUTO);
    contracts();
    readback();
}
