#include "Test.h"
#include <algorithm>
#define NOMINMAX
#include <dxgi1_3.h>
#include <filesystem>
#include <fstream>
#include <vector>

std::string_view kittyGraysSnapshot()
{
    auto resource = FindResource(nullptr, TEXT("KITTY_GRAYS"), RT_RCDATA);
    assert(resource);
    auto data = static_cast<const char*>(LockResource(LoadResource(nullptr, resource)));
    assert(data);
    return {data, SizeofResource(nullptr, resource)};
}

namespace {
    constexpr uint32_t dark = 0xff0c0c0c, white = 0xffffffff, rgb = 0xff123456;
    constexpr uint32_t defaultSelection = 0xff264f78;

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

        explicit OffscreenFixture(uint8_t cursor = PT_CURSOR_BLOCK, uint32_t driver = PT_DRIVER_WARP,
            uint32_t source = PT_SOURCE_EMPTY)
        {
            pt_appearance appearance{.default_cursor_style = cursor};
            pt_config config{16, 4, &appearance};
            s = openSurface(&config, source);
            assert(pt_target_create(PT_TARGET_OFFSCREEN, driver, &target) == PT_OK);
        }

        void focus(bool focused = true)
        {
            pt_focus_result result;
            assert(pt_surface_set_focused(s, focused, 0, &result) == PT_OK);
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

        pt_frame show(const pt_preedit* next)
        {
            pt_composition_edit edit{.next = next};
            assert(pt_surface_get_reset_epoch(s, &edit.reset_epoch) == PT_OK);
            pt_composition_result result{};
            assert(pt_surface_apply_composition(s, &edit, nullptr, 0, &result) == PT_OK);
            assert(!result.written && (result.changed & PT_CHANGED_FRAME));
            auto frame = draw();
            assert(frame.text.preedit_revision == result.preedit_revision && frame.text.reset_epoch == edit.reset_epoch);
            return frame;
        }

        void clearAndCheckRestored(const Pixels& before)
        {
            pt_changed_flags flags;
            assert(pt_surface_clear_selection(s, &flags) == PT_OK);
            assert(Pixels(target, draw()).data == before.data);
        }

        Pixels paint(std::string_view vt)
        {
            assert(write(s, vt) == PT_OK);
            return Pixels(target, draw());
        }
    };

    pt_pointer_result linkPointer(pt_surface* s, const pt_state& displayed, uint32_t action, uint32_t x, uint32_t y)
    {
        pt_pointer_event input{.x_px = x * displayed.cell_width_px + 1., .y_px = y * displayed.cell_height_px + 1.,
            .presented_scroll_offset = displayed.scroll_offset, .action = action, .mapping_epoch = displayed.mapping_epoch,
            .mods = PT_CTRL, .flags = PT_POINTER_FLAG_CHECK_SCROLL_OFFSET | PT_POINTER_FLAG_ALLOW_LINK,
            .presented_revision = displayed.revision};
        if (action == PT_POINTER_BEGIN) input.buttons = PT_BUTTON_LEFT;
        if (action != PT_POINTER_UPDATE) input.flags |= PT_POINTER_FLAG_LINK_ONLY;
        pt_pointer_result result{};
        assert(pt_surface_pointer(s, &input, &result) == PT_OK && !result.byte_count);
        return result;
    }

    void linkUnderline()
    {
        OffscreenFixture f;
        auto before = f.paint("\x1b[?25l\x1b[1;14H\x1b]8;id=1;https://a.test\a 界"
            "\x1b]8;id=2;https://a.test\a x\x1b]8;;\a \x1b]8;;https://a.test\a \x1b]8;;\a");
        auto state = f.draw(PT_FRAME_UNCHANGED).state;
        auto hover = linkPointer(f.s, state, PT_POINTER_HOVER, 15, 0);
        assert((hover.effects & PT_POINTER_LINK_HOVER) && (hover.changed & PT_CHANGED_FRAME));
        auto next = f.draw();
        Pixels after(f.target, next);
        OffscreenFixture control;
        auto underlined = control.paint("\x1b[?25l\x1b[1;14H\x1b[4m 界 x\x1b[0m  ");
        assert(after.data == underlined.data);
        for (uint32_t y = 0; y < 4; ++y) {
            for (uint32_t x = 0; x < 16; ++x) {
                bool inRun = (y == 0 && x >= 13) || (y == 1 && x < 2);
                assert((before.cell(x, y) != after.cell(x, y)) == inRun);
            }
        }
        assert(!linkPointer(f.s, next.state, PT_POINTER_HOVER, 0, 1).changed);
        assert(linkPointer(f.s, next.state, PT_POINTER_HOVER, 2, 1).changed & PT_CHANGED_FRAME);
        auto cleared = f.draw();
        assert(Pixels(f.target, cleared).data == before.data);
        assert(linkPointer(f.s, cleared.state, PT_POINTER_HOVER, 13, 0).effects & PT_POINTER_LINK_HOVER);
        auto highlighted = f.draw().state;
        pt_pointer_event discard{.action = PT_POINTER_DISCARD_FRAME};
        pt_pointer_result result{};
        assert(pt_surface_pointer(f.s, &discard, &result) == PT_OK);
        assert(!result.effects && (result.changed & PT_CHANGED_FRAME) && result.mapping_epoch == highlighted.mapping_epoch);
        assert(stateOf(f.s).revision == highlighted.revision + 1);
        assert(linkPointer(f.s, highlighted, PT_POINTER_BEGIN, 13, 0).effects == PT_POINTER_HANDLED);
        assert(Pixels(f.target, f.draw()).data == before.data);
    }

    void linkBounds()
    {
        for (auto length : {16u, 512u}) {
            OffscreenFixture f;
            pt_changed_flags flags;
            assert(pt_surface_resize(f.s, 100, 45, 0, 0, &flags) == PT_OK);
            // Reuse two explicit IDs to exercise our limits, not Ghostty's per-page ID storage.
            auto link = [length](char ch) {
                return "\x1b]8;id=shared;https://" + std::string(length - 8, ch) + "\aX\x1b]8;;\a";
            };
            auto pair = link('a') + link('b');
            std::string vt;
            for (auto i = 0; i < (length == 16 ? 2048 : 1024); ++i) vt += pair;
            assert(write(f.s, vt) == PT_OK);
            auto frame = f.draw().state;
            assert(linkPointer(f.s, frame, PT_POINTER_HOVER, frame.cursor_col - 1, frame.cursor_row).effects & PT_POINTER_LINK_HOVER);
            assert(linkPointer(f.s, frame, PT_POINTER_HOVER, 0, 0).effects & PT_POINTER_LINK_HOVER);
            assert(write(f.s, link('a')) == PT_OK);
            auto overflow = f.draw();
            assert(!Pixels(f.target, overflow).solid(0, 0, dark));
            assert(!linkPointer(f.s, overflow.state, PT_POINTER_HOVER, 0, 0).effects);
            assert(linkPointer(f.s, overflow.state, PT_POINTER_BEGIN, 0, 0).effects == PT_POINTER_HANDLED);
            assert(write(f.s, "\x1b[2J\x1b[H" + link('b')) == PT_OK);
            assert(linkPointer(f.s, f.draw().state, PT_POINTER_HOVER, 0, 0).effects & PT_POINTER_LINK_HOVER);
        }
    }

    void linkEvidence()
    {
        OffscreenFixture f;
        const std::string link = "\x1b]8;;https://a.test\aA\x1b]8;;\a";
        assert(write(f.s, link) == PT_OK);
        auto inspection = f.draw(PT_FRAME_DRAWN, PT_DRAW_INSPECT);
        assert(linkPointer(f.s, inspection.state, PT_POINTER_BEGIN, 0, 0).effects == PT_POINTER_HANDLED);
        auto frame = f.draw(PT_FRAME_DRAWN, PT_DRAW_FORCE);
        assert(linkPointer(f.s, frame.state, PT_POINTER_HOVER, 0, 0).effects & PT_POINTER_LINK_HOVER);
        assert(write(f.s, "\x1b]8;;https://a.test/\xc0\x80\aX\x1b]8;;\a") == PT_OK);
        auto malformed = f.draw();
        assert(!linkPointer(f.s, malformed.state, PT_POINTER_HOVER, 1, 0).effects);
        assert(linkPointer(f.s, malformed.state, PT_POINTER_BEGIN, 1, 0).effects == PT_POINTER_HANDLED);
        assert(write(f.s, "\x1b[H  ") == PT_OK);
        assert(linkPointer(f.s, malformed.state, PT_POINTER_BEGIN, 1, 0).effects == PT_POINTER_HANDLED);

        Snapshot snapshot(link + "\r\n2\r\n3\r\n4\r\n5", {16, 4});
        OffscreenFixture restored(PT_CURSOR_BLOCK, PT_DRIVER_WARP, PT_SOURCE_SNAPSHOT);
        assert(write(restored.s, snapshot.bytes) == PT_OK);
        auto bottom = restored.draw().state;
        assert(!linkPointer(restored.s, bottom, PT_POINTER_BEGIN, 0, 0).effects);
        pt_changed_flags flags;
        assert(pt_surface_scroll_to(restored.s, 0, &flags) == PT_OK);
        assert(linkPointer(restored.s, bottom, PT_POINTER_BEGIN, 0, 0).effects == PT_POINTER_HANDLED);
        auto history = restored.draw().state;
        assert(linkPointer(restored.s, history, PT_POINTER_BEGIN, 0, 0).effects & PT_POINTER_CAPTURE);
        assert(pt_surface_scroll_by(restored.s, 1, &flags) == PT_OK);
        // A revision cannot be paired with the offset of a different frame.
        assert(write(restored.s, "\x1b[H" + link) == PT_OK);
        auto mixed = stateOf(restored.s);
        mixed.revision = history.revision;
        assert(linkPointer(restored.s, mixed, PT_POINTER_BEGIN, 0, 0).effects == PT_POINTER_HANDLED);
        assert(pt_surface_scroll_to(restored.s, 0, &flags) == PT_OK);
        assert(!linkPointer(restored.s, history, PT_POINTER_UPDATE, 0, 0).effects);
        assert(linkPointer(restored.s, history, PT_POINTER_BEGIN, 0, 0).effects & PT_POINTER_CAPTURE);
        assert(linkPointer(restored.s, history, PT_POINTER_UPDATE, 0, 0).effects & PT_POINTER_LINK);
    }

    void linkRemap()
    {
        OffscreenFixture f;
        assert(write(f.s, "\x1b[1;14H\x1b]8;;https://a.test\aX\x1b]8;;\a") == PT_OK);
        auto original = f.draw().state;
        assert(linkPointer(f.s, original, PT_POINTER_HOVER, 13, 0).effects & PT_POINTER_LINK_HOVER);
        pt_changed_flags flags;
        assert(pt_surface_resize(f.s, 8, 4, 0, 0, &flags) == PT_OK);
        assert(linkPointer(f.s, original, PT_POINTER_BEGIN, 13, 0).effects == PT_POINTER_HANDLED);
        assert(!linkPointer(f.s, f.draw().state, PT_POINTER_BEGIN, 13, 0).effects);
    }

    void linkActivation()
    {
        OffscreenFixture f;
        assert(write(f.s, "\x1b]8;;https://example.org/a\aLabel\x1b]8;;\a") == PT_OK);
        auto frame = f.draw().state;
        pt_pointer_event right{.action = PT_POINTER_BEGIN, .mapping_epoch = frame.mapping_epoch, .mods = PT_CTRL,
            .flags = PT_POINTER_FLAG_CHECK_SCROLL_OFFSET | PT_POINTER_FLAG_ALLOW_LINK, .buttons = PT_BUTTON_RIGHT,
            .presented_revision = frame.revision};
        pt_pointer_result result{};
        assert(pt_surface_pointer(f.s, &right, &result) == PT_OK && !(result.effects & PT_POINTER_CAPTURE));
        assert(write(f.s, "\r\nother output") == PT_OK);
        assert(linkPointer(f.s, frame, PT_POINTER_BEGIN, 1, 0).effects == (PT_POINTER_HANDLED | PT_POINTER_CAPTURE));
        assert(linkPointer(f.s, frame, PT_POINTER_UPDATE, 1, 0).effects == (PT_POINTER_HANDLED | PT_POINTER_LINK));
        assert(write(f.s, "\x1b[H\x1b]8;;https://example.org/b\aLabel\x1b]8;;\a") == PT_OK);
        uint8_t bytes[64];
        size_t len;
        uint32_t disposition;
        auto take = [&](size_t cap) {
            return pt_surface_take_request(f.s, PT_REQUEST_LINK, cap ? bytes : nullptr, cap, &len, &disposition);
        };
        assert(take(0) == PT_BUFFER_TOO_SMALL && len == 21);
        assert(take(20) == PT_BUFFER_TOO_SMALL && len == 21);
        assert(take(sizeof bytes) == PT_OK && disposition == PT_REQUEST_TEXT);
        assert(std::string_view(reinterpret_cast<char*>(bytes), len) == "https://example.org/a");
        assert(take(sizeof bytes) == PT_OK && disposition == PT_REQUEST_ABSENT);
        assert(linkPointer(f.s, frame, PT_POINTER_BEGIN, 1, 0).effects == PT_POINTER_HANDLED);
        auto replacement = f.draw().state;
        assert(linkPointer(f.s, replacement, PT_POINTER_BEGIN, 1, 0).effects & PT_POINTER_CAPTURE);
        assert(linkPointer(f.s, replacement, PT_POINTER_UPDATE, 1, 0).effects & PT_POINTER_LINK);
        assert(write(f.s, "\x1b" "c") == PT_OK);
        assert(take(sizeof bytes) == PT_OK && disposition == PT_REQUEST_ABSENT);
    }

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

    constexpr uint32_t red = 0xffff0000, blue = 0xff0000ff;

    void kittyLifecycle(uint32_t driver)
    {
        OffscreenFixture fixture(PT_CURSOR_BLOCK, driver);
        auto control = fixture.paint("\x1b[?25lBEFORE\x1b[4;1HAFTER\x1b[2;1H");
        const auto png = std::string("\x1b_Ga=T,f=100,i=1,c=4,r=2,C=1;") + redPng + "\x1b\\";
        auto placed = fixture.paint(png);
        assert(placed.solid(0, 1, red) && placed.solid(3, 2, red) && placed.solid(4, 1, dark));
        for (auto row : {0u, 3u}) {
            assert(!placed.solid(0, row, dark));
            for (uint32_t col = 0; col < 16; ++col) assert(placed.cell(col, row) == control.cell(col, row));
        }
        const auto place = "\x1b_Ga=p,i=1,c=4,r=2,C=1\x1b\\";
        assert(fixture.paint("\x1b_Ga=d,d=a\x1b\\").data == control.data);
        assert(fixture.paint(place).data == placed.data);
        auto replaced = fixture.paint("\x1b_Ga=T,f=32,i=1,s=1,v=1,c=4,r=2,C=1;AAD//w==\x1b\\");
        assert(replaced.solid(0, 1, blue) && replaced.solid(3, 2, blue));
        assert(fixture.paint("\x1b_Ga=d,d=I,i=1\x1b\\").data == control.data);
        assert(fixture.paint(place).data == control.data);
        assert(fixture.paint("\x1b_Ga=t,f=32,i=1,s=1,v=1;/wAA/w==\x1b\\").data == control.data);
        assert(fixture.paint(place).data == placed.data);
        assert(fixture.paint("\x1b_Ga=d,d=A\x1b\\").data == control.data);
        assert(fixture.paint(place).data == control.data);
    }

    void kittyFormats()
    {
        OffscreenFixture fixture;
        // Half-alpha red over the default (12, 12, 12) and opaque RGB.
        auto pixels = fixture.paint("\x1b[?25l"
            "\x1b_Ga=T,i=1,f=32,s=1,v=1,c=1,r=1,C=1;/wAAgA==\x1b\\"
            "\x1b[2G\x1b_Ga=T,i=2,f=24,s=1,v=1,c=1,r=1,C=1;EjRW\x1b\\");
        assert(pixels.solid(0, 0, 0xff860606));
        assert(pixels.solid(1, 0, rgb));
        // Ghostty 1.1.0 only accepts gray via snapshot. This synthetic 16x4
        // snapshot places gray 127 with alpha 128 (format 3) and opaque (4).
        OffscreenFixture restored(PT_CURSOR_BLOCK, PT_DRIVER_WARP, PT_SOURCE_SNAPSHOT);
        auto gray = restored.paint(kittyGraysSnapshot());
        assert(gray.solid(0, 0, 0xff464646) && gray.solid(1, 0, 0xff7f7f7f));
    }

    void kittyLayers()
    {
        OffscreenFixture fixture;
        // Red below backgrounds. Cells 1 and 2 explicitly resolve to the
        // default background via a true color and an inverse foreground.
        auto below = fixture.paint("\x1b[?25l\x1b_Ga=T,f=24,i=1,s=1,v=1,c=8,r=1,C=1,z=-1073741825;/wAA\x1b\\"
            "\x1b[2G\x1b[48;2;12;12;12m \x1b[0;7;38;2;12;12;12m \x1b[0;42m M\x1b[4m M\x1b[0m");
        assert(below.solid(0, 0, red) && below.solid(1, 0, dark) && below.solid(2, 0, dark));
        assert(!below.solid(3, 0, red) && below.solid(7, 0, red));
        // Blue covers the explicit background but not glyphs or underlines.
        auto middle = fixture.paint("\x1b[4G\x1b_Ga=T,f=24,i=2,s=1,v=1,c=5,r=1,C=1,z=-1;AAD/\x1b\\"
            "\x1b_Ga=p,i=1,c=5,r=1,C=1,z=-2\x1b\\");
        assert(middle.solid(3, 0, blue) && middle.solid(7, 0, blue));
        assert(!middle.solid(4, 0, blue) && !middle.solid(5, 0, blue));
        // Above-text red wins by z even when blue arrives last. Cursor is last.
        fixture.focus();
        auto top = fixture.paint("\x1b_Ga=p,i=1,c=5,r=1,C=1,z=2\x1b\\"
            "\x1b_Ga=p,i=2,c=5,r=1,C=1,z=1\x1b\\\x1b[?25h\x1b[8G");
        for (uint32_t col = 3; col < 7; ++col) assert(top.solid(col, 0, red));
        assert(top.solid(7, 0, white));
        auto tie = fixture.paint("\r\x1b[?25l\x1b_Ga=p,i=2,c=1,r=1,C=1,z=3\x1b\\"
            "\x1b_Ga=p,i=1,c=1,r=1,C=1,z=3\x1b\\");
        assert(tie.solid(0, 0, blue));
    }

    void selectionLayers()
    {
        OffscreenFixture f;
        f.focus();
        // A selection matching the default background still obscures the lowest image.
        applyDefaultsWithSelection(f.s, {12, 12, 12});
        auto before = f.paint("   M\x1b[4m \x1b[0mMM\r"
            "\x1b_Ga=T,f=24,i=1,s=1,v=1,c=7,r=1,C=1,z=-1073741825;/wAA\x1b\\"
            "\x1b[3G\x1b_Ga=T,f=24,i=2,s=1,v=1,c=3,r=1,C=1,z=-1;AAD/\x1b\\"
            "\x1b[6G\x1b_Ga=p,i=1,c=2,r=1,C=1,z=1\x1b\\\x1b[7G");
        assert(before.solid(1, 0, red));
        selectCells(f.s, {1, 0}, {6, 0});
        Pixels selected(f.target, f.draw());
        assert(selected.solid(0, 0, red) && selected.solid(1, 0, dark));
        assert(selected.solid(2, 0, blue) && !selected.solid(3, 0, blue) && !selected.solid(4, 0, blue));
        assert(selected.solid(5, 0, red));
        assert(selected.at(6 * selected.cw, 0) == white && !selected.solid(6, 0, white));
        for (uint32_t x = 2; x <= 6; ++x) assert(selected.cell(x, 0) == before.cell(x, 0));
        f.clearAndCheckRestored(before);
    }

    void kittyPlaceholders()
    {
        OffscreenFixture fixture;
        pt_changed_flags flags;
        assert(pt_surface_resize(fixture.s, 16, 4, 16, 16, &flags) == PT_OK);
        // Virtual image 1 at the placeholder, image 2 relative to its anchor.
        auto p = fixture.paint("\x1b[?25l\x1b_Ga=T,i=1,f=24,s=1,v=1,c=1,r=1,U=1;/wAA\x1b\\"
            "\x1b[38;2;0;0;1m\U0010eeee\u0305\u0305\x1b[0mM"
            "\x1b_Ga=T,i=2,f=24,s=1,v=1,c=1,r=1,C=1,P=1,H=3;AAD/\x1b\\");
        assert(p.solid(0, 0, red) && !p.solid(1, 0, dark) && p.solid(3, 0, blue));
        fixture.focus();
        assert(fixture.paint("\r\x1b[?25h").solid(0, 0, white));
    }

    void kittyGeometry()
    {
        OffscreenFixture fixture;
        // Right-hand column of a 2x2 image at native resolution with pixel offsets.
        auto crop = fixture.paint("\x1b[?25l\x1b_Ga=T,i=1,f=24,s=2,v=2,x=1,y=0,w=1,h=2,X=2,Y=3,C=1;/wAAAP8AAAD/////\x1b\\");
        assert(crop.at(2, 3) == 0xff00ff00 && crop.at(2, 4) == white);
        assert(crop.at(1, 3) == dark && crop.at(3, 3) == dark && crop.at(2, 2) == dark && crop.at(2, 5) == dark);

        pt_viewport vp{crop.width + 2, crop.height + 2, 1, 1};
        assert(pt_surface_set_viewport(fixture.s, &vp, nullptr) == PT_OK);
        auto edge = fixture.paint("\x1b[4;16H\x1b_Ga=T,i=2,f=24,s=1,v=1,c=2,r=2,C=1;/wAA\x1b\\");
        assert(edge.solid(15, 3, red));
        for (uint32_t y = 0; y < edge.height; ++y) assert(edge.at(crop.width, y) == dark);
        for (uint32_t x = 0; x < edge.width; ++x) assert(edge.at(x, crop.height) == dark);

        auto original = fixture.paint("\x1b_Ga=d,d=A\x1b\\\x1b[H\x1b_Ga=T,i=3,f=24,s=1,v=2,c=2,r=2,C=1;/wAAAAD/\x1b\\");
        assert(original.at(0, 0) == red && original.at(0, 2 * crop.ch - 1) == blue);
        // The first pixel of the lower cell blends both texels under linear filtering.
        auto blend = original.at(0, crop.ch);
        assert(((blend >> 16) & 255) > 96 && (blend & 255) > 96);
        // The visible half must be clipped, not rescaled into the remaining row.
        auto clipped = fixture.paint("\x1b[4;1H\r\n");
        assert(clipped.cell(0, 0) == original.cell(0, 1) && clipped.solid(0, 1, dark));
        auto hidden = fixture.paint("\r\n");
        assert(hidden.solid(0, 0, dark));
        pt_changed_flags changed;
        assert(pt_surface_scroll_to(fixture.s, 0, &changed) == PT_OK);
        assert(Pixels(fixture.target, fixture.draw()).data == original.data);
        vp = {crop.width * 2, crop.height * 2, 2, 2};
        assert(pt_surface_set_viewport(fixture.s, &vp, nullptr) == PT_OK);
        Pixels scaled(fixture.target, fixture.draw());
        assert(scaled.cw > crop.cw && scaled.ch > crop.ch);
        assert(scaled.at(2 * scaled.cw - 1, 2 * scaled.ch - 1) == blue && scaled.solid(2, 1, dark));
        assert(pt_surface_reset(fixture.s, &changed) == PT_OK);
        auto reset = fixture.paint("\x1b[?25l");
        assert(std::ranges::all_of(reset.data, [](auto pixel) { return pixel == dark; }));
    }

    void kittyCheckpoints()
    {
        Snapshot snapshot("\x1b[?25l\x1b_Ga=T,i=1,f=24,s=1,v=1,c=2,r=2,C=1;/wAA\x1b\\", {16, 4});
        OffscreenFixture fixture(PT_CURSOR_BLOCK, PT_DRIVER_WARP, PT_SOURCE_SNAPSHOT);
        std::string_view bytes = snapshot.bytes;
        assert(write(fixture.s, bytes.substr(0, snapshot.ready)) == PT_OK);
        auto ready = fixture.draw(PT_FRAME_DRAWN, PT_DRAW_INSPECT);
        assert(ready.state.phase == PT_PHASE_READY && ready.state.snapshot_bytes == snapshot.ready);
        assert(Pixels(fixture.target, ready).solid(0, 0, dark));

        pt_viewport vp{800, 330, 2, 2};
        assert(pt_surface_set_viewport(fixture.s, &vp, nullptr) == PT_OK);
        auto remaining = advanceRecord(fixture.s, bytes.substr(snapshot.ready));
        auto image = fixture.draw(PT_FRAME_DRAWN, PT_DRAW_INSPECT);
        assert(image.state.cols == 16 && image.state.rows == 4);
        assert(image.state.restored_primary_rows == ready.state.restored_primary_rows);
        Pixels restored(fixture.target, image);
        assert(restored.cw > ready.state.cell_width_px && restored.ch > ready.state.cell_height_px);
        assert(restored.solid(0, 0, red) && restored.solid(1, 1, red) && restored.solid(2, 1, dark));

        assert(replies(fixture.s, std::string(remaining) + "\x1b[3;1Hlive\x1b[6n") == "\x1b[3;5R");
        auto live = fixture.draw();
        assert(live.state.phase == PT_PHASE_LIVE && live.state.snapshot_bytes == bytes.size());
        assert(live.state.cols == vp.width_px / restored.cw && live.state.rows == vp.height_px / restored.ch);
        Pixels adopted(fixture.target, live);
        assert(adopted.solid(1, 1, red) && !adopted.solid(0, 2, dark));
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
        fixture.focus();
        pt_write_result reply;
        uint8_t buf[32];
        assert(write(fixture.s, data.substr(0, split), &reply) == PT_OK && !reply.reply_remaining);
        assert(write(fixture.s, data.substr(split), &reply, buf, sizeof buf) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(buf), reply.reply_len) == "\x1b[3;11R");
        size_t len;
        assert(pt_surface_read_row_utf8(fixture.s, 2, buf, sizeof buf, &len) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(buf), len) == "Hello, 界!");
        auto frame = fixture.draw();
        assert(frame.state.cursor_col == 10 && frame.state.cursor_row == 2 && frame.state.input_modes == (PT_BRACKETED_PASTE | PT_AUTOREPEAT));
        assert(frame.state.active_screen == PT_PRIMARY && !frame.state.kitty_keyboard_flags && !frame.state.render_hold);
        Pixels p(fixture.target, frame);
        assert(p.solid(0, 0, rgb) && p.solid(1, 0, rgb) && p.solid(2, 0, dark));
        assert(p.solid(3, 0, 0xff81a2be) && p.solid(4, 0, 0xff81a2be));
        // Compare ink envelopes, not individual antialiased edge pixels.
        auto ink = [&](uint32_t col, uint32_t row, int expectedR, int expectedG, int expectedB) {
            int r = 0, g = 0, b = 0;
            for (auto pixel : p.cell(col, row)) {
                r = std::max(r, int((pixel >> 16) & 255));
                g = std::max(g, int((pixel >> 8) & 255));
                b = std::max(b, int(pixel & 255));
            }
            return std::abs(r - expectedR) < 32 && std::abs(g - expectedG) < 32 && std::abs(b - expectedB) < 32;
        };
        assert(ink(6, 1, 255, 135, 0) && ink(7, 1, 255, 120, 90));
        assert(ink(0, 2, 138, 190, 183));
        assert(p.solid(6, 2, dark));
        for (auto col : {0u, 7u, 8u, 9u}) assert(!p.solid(col, 2, dark));
        assert(p.solid(10, 2, white) && p.solid(11, 2, dark));
        for (uint32_t y = 0; y < vp.height_px; ++y) assert(p.at(vp.width_px - 1, y) == dark);
        for (uint32_t x = 0; x < vp.width_px; ++x) assert(p.at(x, vp.height_px - 1) == dark);
    }

    void wideSelection()
    {
        OffscreenFixture f;
        applyDefaultsWithSelection(f.s, {18, 52, 86});
        // On the first row both ink and explicit underline match the dark highlight.
        auto before = f.paint("\x1b[?25la\x1b[4;38;2;18;52;86;58;2;18;52;86m界\x1b[0mb\r\nc\x1b[4m広\x1b[0md"
            "\r\na\x1b[4;38;2;255;255;255;48;2;18;52;86m界\x1b[0mb\r\nc\x1b[4;48;2;18;52;86m広\x1b[0md");
        for (bool rectangle : {false, true}) for (auto col : {1u, 2u}) {
            selectCells(f.s, {col, 0}, {col, rectangle ? 1u : 0u}, rectangle);
            assert(selectionText(f.s) == (rectangle ? "界\n広" : "界"));
            Pixels selected(f.target, f.draw());
            for (uint32_t x = 0; x < 4; ++x) {
                assert(selected.cell(x, 0) == selected.cell(x, 2));
                assert(selected.cell(x, 1) == (rectangle ? selected.cell(x, 3) : before.cell(x, 1)));
            }
            f.clearAndCheckRestored(before);
        }
    }

    void staggeredRectangle()
    {
        OffscreenFixture f;
        applyDefaultsWithSelection(f.s, {18, 52, 86});
        // Columns 2..3 touch a tail and a lead. Ghostty expands the middle row's
        // selection to include the first owner; the second owner still needs its tail.
        auto before = f.paint("\x1b[?25labcdef\r\na界広b\r\nghijkl\r\na\x1b[48;2;18;52;86m界広\x1b[0mb");
        selectCells(f.s, {2, 0}, {3, 2}, true);
        Pixels selected(f.target, f.draw());
        for (uint32_t x = 0; x < 6; ++x) assert(selected.cell(x, 1) == selected.cell(x, 3));
        assert(selectionText(f.s) == "cd\n界広\nij");
        f.clearAndCheckRestored(before);
    }

    void selectionContrast()
    {
        OffscreenFixture f;
        pt_appearance appearance{.font_size_dip = 24, .custom_selection = 1, .selection = {255, 255, 255}};
        assert(pt_surface_set_appearance(f.s, &appearance, nullptr) == PT_OK);
        // Compare with explicit black-on-white ink, including a half-strength stroke and
        // both halves of a decorated wide owner. Already legible blue must stay blue.
        auto before = f.paint("\x1b[?25lM\x1b[2mM\x1b[22;4;38;2;255;255;255m界\x1b[24;38;2;0;0;160mM"
            "\r\n\x1b[48;2;255;255;255;38;2;0;0;0mM\x1b[2mM\x1b[22;4m界\x1b[24;38;2;0;0;160mM"
            "\r\n\x1b[48;2;204;204;204;38;2;0;0;0mM\x1b[2mM");
        selectCells(f.s, {0, 0}, {4, 0});
        Pixels bright(f.target, f.draw());
        for (uint32_t x = 0; x < 5; ++x) assert(bright.cell(x, 0) == bright.cell(x, 1));
        assert(!bright.solid(1, 0, white) && bright.cell(1, 0) != bright.cell(0, 0));
        appearance.selection = {204, 204, 204}; // Matches the default foreground exactly.
        assert(pt_surface_set_appearance(f.s, &appearance, nullptr) == PT_OK);
        Pixels matching(f.target, f.draw());
        for (auto x : {0u, 1u}) assert(matching.cell(x, 0) == matching.cell(x, 2));
        f.clearAndCheckRestored(before);
    }

    void selectionAppearance()
    {
        OffscreenFixture f;
        auto before = f.paint("\x1b[?25lA\x1b[3G\x1b[44m \x1b[7m \x1b[0mZ");
        selectCells(f.s, {1, 0}, {3, 0});
        Pixels selected(f.target, f.draw());
        for (auto col : {1u, 2u, 3u}) assert(selected.solid(col, 0, defaultSelection));
        for (auto col : {0u, 4u}) assert(selected.cell(col, 0) == before.cell(col, 0));
        assert(selected.solid(1, 1, dark));

        applyDefaultsWithSelection(f.s, {18, 52, 86});
        Pixels changed(f.target, f.draw());
        for (auto col : {1u, 2u, 3u}) assert(changed.solid(col, 0, rgb));
        f.clearAndCheckRestored(before);
    }

    void recolor()
    {
        OffscreenFixture fixture;
        fixture.focus();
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

    void underlineColors(uint32_t driver)
    {
        OffscreenFixture fixture(PT_CURSOR_BLOCK, driver);
        auto p = fixture.paint("\x1b[?25l\x1b[4;58;5;4m \x1b[58;2;18;52;86m \x1b[2m \x1b[0;4;8;58;5;4m "
            "\x1b[0;4;9;53;38;2;18;52;86;58;5;4m \x1b[59m ");
        auto has = [&](uint32_t col, uint32_t ink) { return std::ranges::count(p.cell(col, 0), ink) >= p.cw; };
        assert(has(0, 0xff81a2be) && has(1, rgb) && has(2, 0xff0f2031));
        assert(p.solid(3, 0, dark));
        assert(has(4, rgb) && has(4, 0xff81a2be) && has(5, rgb) && !has(5, 0xff81a2be));
    }

    void cursors()
    {
        for (uint8_t style = 0; style <= PT_CURSOR_BLOCK_HOLLOW; ++style) {
            OffscreenFixture fixture(style);
            fixture.focus();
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
        Pixels initial(fixture.target, fixture.draw());
        assert(initial.at(0, 0) == white && initial.at(1, 1) == dark);
        fixture.focus();
        assert(Pixels(fixture.target, fixture.draw()).solid(0, 0, white));
        auto block = fixture.paint("M\r");
        assert(block.at(0, 0) == white && !block.solid(0, 0, white));
        assert(std::ranges::any_of(block.cell(0, 0), [](auto p) { return (p & 255) < 128; }));
        fixture.focus(false);
        auto unfocused = fixture.paint("\x1b[2K");
        assert(unfocused.at(0, 0) == white && unfocused.at(1, 1) == dark);
        fixture.focus();
        auto wide = fixture.paint(" 界\x1b[1;2H");
        assert(wide.at(wide.cw, 0) == white && wide.at(3 * wide.cw - 1, 0) == white);
        assert(wide.solid(0, 0, dark) && wide.solid(3, 0, dark));
        assert(fixture.paint("\x1b[1;3H").data == wide.data);
        auto bar = fixture.paint("\x1b[6 q");
        assert(bar.at(bar.cw, 0) == white && bar.at(bar.cw + 2, 0) != white);
        auto wrapped = fixture.paint("\x1b[2J\x1b[1;16H界\x1b[1;16H\x1b[2 q");
        assert(wrapped.solid(15, 0, white));
    }

    void unicode(uint32_t driver)
    {
        OffscreenFixture f(PT_CURSOR_BLOCK, driver);
        pt_appearance appearance{.font_size_dip = 24};
        assert(pt_surface_set_appearance(f.s, &appearance, nullptr) == PT_OK);
        auto grid = [&] {
            auto p = f.paint("\x1b[?25l\x1b[2J\x1b[H I I  I I I\r\n"
                " 界I漢IＡIｱI\r\n e\u0301I \u0301I eI\r\n \x1b[1;3m界\x1b[0mI");
            for (auto col : {3u, 6u, 9u, 11u}) {
                assert(!p.solid(col, 1, dark));
                assert(p.cell(col, 1) == p.cell(1, 0));
            }
            assert(!p.solid(10, 1, dark) && p.solid(12, 1, dark));
            assert(!p.solid(1, 1, dark) && !p.solid(2, 1, dark));
            assert(p.cell(1, 2) != p.cell(6, 2) && !p.solid(3, 2, dark));
            assert(p.cell(2, 2) == p.cell(1, 0) && p.cell(4, 2) == p.cell(1, 0));
            assert(!p.solid(1, 3, dark) && p.cell(3, 3) == p.cell(1, 0));
            for (auto col : {3u, 6u, 8u, 10u}) assert(p.cell(col, 0) == p.cell(1, 0));
        };
        grid();
        for (auto vp : {pt_viewport{560, 320, 1.25f, 2}, pt_viewport{560, 320, 2, 1}}) {
            assert(pt_surface_set_viewport(f.s, &vp, nullptr) == PT_OK);
            grid();
        }

        pt_changed_flags flags;
        assert(pt_surface_resize(f.s, 16, 4, 6, 10, &flags) == PT_OK);
        std::string marks = "e";
        for (int i = 0; i < 20; ++i) marks += "\u0301"; // Exceed the stack buffer.
        auto tight = f.paint("\x1b[2J\x1b[2;2H界 W " + marks + " I\x1b[3;9HI\x1b[4;7He");
        assert(tight.cell(6, 1) != tight.cell(6, 3));
        assert(tight.cw == 6 && tight.ch == 10);
        for (auto col : {1u, 2u, 4u, 6u, 8u}) assert(!tight.solid(col, 1, dark));
        for (auto col : {0u, 3u, 5u, 7u, 9u}) assert(tight.solid(col, 1, dark));
        for (uint32_t col = 0; col < 8; ++col) assert(tight.solid(col, 0, dark) && tight.solid(col, 2, dark));
        assert(tight.cell(8, 1) == tight.cell(8, 2));
    }

    bool chromatic(uint32_t pixel)
    {
        auto r = (pixel >> 16) & 255, g = (pixel >> 8) & 255, b = pixel & 255;
        return std::max({r, g, b}) - std::min({r, g, b}) > 64;
    }

    void adjacentAsciiSelection()
    {
        const uint8_t consolas[] = "Consolas";
        for (auto font : {pt_appearance{}, pt_appearance{consolas, sizeof consolas - 1}}) for (bool bright : {false, true}) {
            OffscreenFixture f;
            font.custom_selection = bright;
            font.selection = {255, 255, 255};
            assert(pt_surface_set_appearance(f.s, &font, nullptr) == PT_OK);
            auto before = f.paint("\x1b[?25lWWWW\r\n\x1b[2mWWWW\x1b[0m\r\nYYYY\r\n____");
            for (auto row : {0u, 1u, 2u, 3u}) {
                selectCells(f.s, {1, row}, {1, row});
                Pixels selected(f.target, f.draw());
                assert(selected.cell(1, row) != before.cell(1, row));
                for (auto x : {0u, 2u, 3u}) assert(selected.cell(x, row) == before.cell(x, row));
                f.clearAndCheckRestored(before);
            }
        }
    }

    void selectionShaping()
    {
        OffscreenFixture f;
        pt_appearance appearance{.font_size_dip = 28, .custom_selection = 1, .selection = {0, 0, 0}};
        assert(pt_surface_set_appearance(f.s, &appearance, nullptr) == PT_OK);
        // The middle beh must stay medial with its mark, not be reshaped in isolation.
        auto before = f.paint("\x1b[?25l\x1b[?2027hIبب\u064eبI\r\nIب\x1b[48;2;0;0;0mب\u064e\x1b[0mبI"
            "\r\nIe\u0301😀I\r\nI\x1b[48;2;0;0;0me\u0301😀\x1b[0mI");
        auto check = [&](uint32_t row, uint32_t first, uint32_t last) {
            selectCells(f.s, {first, row}, {last, row});
            Pixels selected(f.target, f.draw());
            for (uint32_t x = 0; x < 5; ++x) {
                bool inside = first <= x && x <= last;
                assert(selected.cell(x, row) == (inside ? selected.cell(x, row + 1) : before.cell(x, row)));
                if (inside) assert(selected.cell(x, row) != before.cell(x, row));
            }
            f.clearAndCheckRestored(before);
            return selected;
        };
        check(0, 2, 2);
        auto emoji = check(2, 1, 3);
        assert(std::ranges::any_of(emoji.cell(2, 2), chromatic));
    }

    void emoji(uint32_t driver)
    {
        OffscreenFixture f(PT_CURSOR_BLOCK, driver);
        pt_appearance appearance{.font_size_dip = 32};
        assert(pt_surface_set_appearance(f.s, &appearance, nullptr) == PT_OK);
        auto check = [&](std::string sample, bool color) {
            // Request grapheme clusters from Ghostty; its default wcwidth mode may split a sequence.
            // Match the foreground to the background so ClearType cannot fake intrinsic color.
            auto p = f.paint("\x1b[?2027h\x1b[?25l\x1b[2J\x1b[4;2HI\x1b[2;2H\x1b[38;2;12;12;12m" + sample + "\x1b[0mI");
            auto sentinel = stateOf(f.s).cursor_col - 1;
            assert(sentinel == 3);
            assert(p.cell(sentinel, 1) == p.cell(1, 3));
            assert(p.solid(0, 1, dark) && p.solid(sentinel + 1, 1, dark));
            bool colored = false;
            for (int col = 1; col < sentinel; ++col) {
                assert(p.solid(col, 0, dark) && p.solid(col, 2, dark));
                if (color && p.solid(col, 1, dark)) std::fprintf(stderr, "Empty column %d in %s\n", col, sample.c_str());
                if (color) assert(!p.solid(col, 1, dark));
                else assert(p.solid(col, 1, dark));
                colored |= std::ranges::any_of(p.cell(col, 1), chromatic);
            }
            if (colored != color) std::fprintf(stderr, "Unexpected color for %s\n", sample.c_str());
            assert(colored == color);
        };
        for (auto sample : {"😀", "🚀", "❤\ufe0f", "▶\ufe0f", "👍🏽", "☝🏻", "1\ufe0f\u20e3",
            "👨‍👩‍👧‍👦", "👩‍💻", "🏳️‍🌈"}) check(sample, true);
        check("क्\u200dष", false);
        // Overlapping layers must dim as one image, not show through each other.
        auto dim = f.paint("\x1b[2J\x1b[H😀 I\r\n\x1b[2m😀\x1b[0m I");
        assert(dim.cell(3, 0) == dim.cell(3, 1));
        for (uint32_t y = 0; y < dim.ch; ++y) {
            for (uint32_t x = 0; x < 2 * dim.cw; ++x) {
                auto full = dim.at(x, y), faint = dim.at(x, dim.ch + y);
                for (int shift : {0, 8, 16}) {
                    int channel = (full >> shift) & 255, half = (faint >> shift) & 255;
                    assert(std::abs(2 * half - channel - 12) <= 4);
                }
            }
        }
        // Windows may supply regional letters rather than a national flag palette.
        auto flag = f.paint("\x1b[2J\x1b[H 🇺🇸I\r\n   I");
        assert(!flag.solid(1, 0, dark) && !flag.solid(2, 0, dark));
        assert(flag.solid(0, 0, dark) && flag.solid(4, 0, dark) && flag.cell(3, 0) == flag.cell(3, 1));
        for (auto sample : {"❤\ufe0e", "☺\ufe0e"}) {
            auto p = f.paint(std::string("\x1b[2J\x1b[H\x1b[38;2;0;255;0;48;2;0;0;0m") + sample +
                "\r\n\x1b[2m" + sample + "\r\n\x1b[22;7m" + sample + "\x1b[0m");
            for (auto row : {0u, 1u, 2u}) {
                auto cell = p.cell(0, row);
                auto [low, high] = std::ranges::minmax(cell);
                assert(low < high && (row != 1 || high <= 0xff008000));
                assert(std::ranges::all_of(cell, [](auto px) { return !(px & 0xff00ff); }));
            }
        }
        pt_viewport vp{800, 400, 2, 1};
        assert(pt_surface_set_viewport(f.s, &vp, nullptr) == PT_OK);
        check("😀", true);
        pt_changed_flags flags;
        assert(pt_surface_resize(f.s, 16, 4, 7, 12, &flags) == PT_OK);
        check("❤\ufe0f", true);
    }

    void longAscii(uint32_t driver)
    {
        OffscreenFixture f(PT_CURSOR_BLOCK, driver);
        const uint8_t family[] = "Consolas";
        pt_appearance appearance{family, sizeof family - 1};
        appearance.font_size_dip = 6;
        assert(pt_surface_set_appearance(f.s, &appearance, nullptr) == PT_OK);
        pt_viewport vp{16384, 80, 1, 2.2f};
        assert(pt_surface_set_viewport(f.s, &vp, nullptr) == PT_OK);
        // At 4 px per cell each advance is 8.8 DirectWrite units. Summing that
        // rounded step 4,000 times moves the final glyph by over half a pixel.
        auto row = std::string(4000, 'I') + "   I";
        auto p = f.paint("\x1b[?25l" + row + "\x1b[2;4004HI");
        assert(p.cw == 4 && !p.solid(4003, 1, dark));
        assert(p.cell(4003, 0) == p.cell(4003, 1));
        assert(p.solid(4002, 0, dark) && p.solid(4004, 0, dark));
    }

    void scripts(uint32_t driver)
    {
        OffscreenFixture f(PT_CURSOR_BLOCK, driver);
        pt_appearance appearance{.font_size_dip = 28};
        assert(pt_surface_set_appearance(f.s, &appearance, nullptr) == PT_OK);
        auto joined = f.paint("\x1b[?25l بببI\r\n ب ب ب I\r\n ب\u064eببI\r\n ب\x1b[31mب\x1b[0mبI");
        for (auto row : {0u, 2u, 3u}) {
            assert(joined.solid(0, row, dark) && joined.solid(5, row, dark));
            assert(joined.cell(4, row) == joined.cell(7, 1));
            for (uint32_t col = 1; col <= 3; ++col) assert(!joined.solid(col, row, dark));
        }
        // Context changes initial, medial and final forms without reordering cells.
        for (uint32_t col = 1; col <= 3; ++col) assert(joined.cell(col, 0) != joined.cell(1, 1));
        assert(joined.cell(1, 0) != joined.cell(1, 2));
        assert(joined.cell(1, 0) == joined.cell(1, 3) && joined.cell(3, 0) == joined.cell(3, 3));
        // A required lam-alef substitution must not disconnect earlier letters.
        const uint8_t family[] = "Arial";
        pt_appearance arabic{family, sizeof family - 1};
        arabic.font_size_dip = 28;
        assert(pt_surface_set_appearance(f.s, &arabic, nullptr) == PT_OK);
        auto ligature = f.paint("\x1b[2J\x1b[H ببلاI\r\n ب     I\r\n ببب");
        assert(ligature.cell(1, 0) == ligature.cell(1, 2));
        assert(ligature.cell(1, 0) != ligature.cell(1, 1));
        assert(ligature.cell(5, 0) == ligature.cell(7, 1));
        assert(pt_surface_set_appearance(f.s, &appearance, nullptr) == PT_OK);
        struct Script { const char* sample; const char* control; };
        const Script samples[]{{"कि", "क"}, {"क्ष", "क्\u200dष"}, {"क्\u200dष", "क"}, {"ש\u05b8", "ש"},
            {"ก\u0e34", "ก"}, {"ก\u0e34\u0e49", "ก\u0e34"}, {"ب\u0651", "ب"}, {"ب\u0651\u064e", "ب\u0651"}};
        for (auto [sample, control] : samples) {
            auto p = f.paint(std::string("\x1b[2J\x1b[4;2H") + control + "\x1b[2;2H" + sample + "I");
            // Ask Ghostty, not a separate width table, where the sentinel landed.
            uint32_t last = stateOf(f.s).cursor_col - 1;
            assert(last > 1 && last < 15 && !p.solid(1, 1, dark));
            // Ghostty can give a spacing vowel its own column. Compare the entire owner range.
            assert(p.cell(1, 1) != p.cell(1, 3) || (last > 2 && p.cell(2, 1) != p.cell(2, 3)));
            assert(p.solid(0, 1, dark) && p.solid(last + 1, 1, dark));
            assert(p.cell(last, 1) == joined.cell(7, 1));
            for (uint32_t col = 0; col < last; ++col) assert(p.solid(col, 0, dark) && p.solid(col, 2, dark));
        }
    }

    void cursorReplay(uint32_t driver)
    {
        OffscreenFixture f(PT_CURSOR_BLOCK, driver);
        f.focus();
        for (std::string sample : {"I", "e\u0301", "界", "❤\ufe0e", "❤\ufe0f", "😀"}) {
            auto p = f.paint("\x1b[?2027h\x1b[2J\x1b[HII" + sample + "II\r\nII\x1b[48;2;255;255;255;38;2;12;12;12m" +
                sample + "\x1b[0mII\x1b[1;3H");
            assert(!p.solid(2, 0, white) && !p.solid(2, 0, dark));
            for (uint32_t col = 0; col < 8; ++col) assert(p.cell(col, 0) == p.cell(col, 1));
            if (sample == "界" || sample == "❤\ufe0f" || sample == "😀")
                assert(f.paint("\x1b[1;4H").data == p.data);
            if (sample == "❤\ufe0f" || sample == "😀")
                assert(std::ranges::any_of(p.cell(2, 0), chromatic));
        }
        auto gap = f.paint("\x1b[2J\x1b[HW W\x1b[1;2H");
        assert(gap.solid(1, 0, white));
        auto hidden = f.paint("\x1b[2J\x1b[H\x1b[8;4m界\x1b[1;2H");
        assert(hidden.solid(0, 0, white) && hidden.solid(1, 0, white) && hidden.solid(2, 0, dark));
    }

    void selectionCursor()
    {
        OffscreenFixture f;
        f.focus();
        applyDefaultsWithSelection(f.s, {255, 255, 255});
        auto before = f.paint("  M \r\n  \x1b[38;2;255;255;255;48;2;0;0;0mM\x1b[0m\x1b[1;2H");
        selectCells(f.s, {0, 0}, {3, 0});
        Pixels blank(f.target, f.draw());
        assert(blank.solid(0, 0, white) && blank.solid(1, 0, 0xff000000));
        auto glyph = f.paint("\x1b[1;3H");
        assert(glyph.solid(1, 0, white) && glyph.cell(2, 0) == glyph.cell(2, 1));
        assert(f.paint("\x1b[1;2H").data == blank.data);
        f.clearAndCheckRestored(before);
    }

    void heldSelection()
    {
        OffscreenFixture f;
        auto before = f.paint("\x1b[?25lA B");
        selectCells(f.s, {0, 0}, {2, 0});
        // A hold starts before the pending selection frame can be submitted.
        assert(write(f.s, "\x1b[?2026h") == PT_OK);
        auto held = f.draw(PT_FRAME_HELD, PT_DRAW_FORCE);
        assert(held.state.has_selection && Pixels(f.target, held).data == before.data);
        auto visible = f.paint("\x1b[?2026l");
        assert(visible.solid(1, 0, defaultSelection));

        assert(write(f.s, "\x1b[?2026h") == PT_OK);
        pt_changed_flags flags;
        assert(pt_surface_clear_selection(f.s, &flags) == PT_OK && !(flags & PT_CHANGED_FRAME));
        held = f.draw(PT_FRAME_HELD, PT_DRAW_FORCE);
        assert(!held.state.has_selection && Pixels(f.target, held).data == visible.data);
        assert(f.paint("\x1b[?2026l").data == before.data);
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
        s = openSurface();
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
        static_assert(PT_INVALID_STATE == 8 && PT_CANCELLED == 9 && PT_REJECTED == 10 && PT_CHANGED_STREAM == 512);
        static_assert(PT_CHANGED_SELECTION == 1024 && PT_WHEEL_PAGE == UINT32_MAX);
        static_assert(PT_POINTER_BEGIN == 1 && PT_POINTER_UPDATE == 2 && PT_POINTER_HOVER == 3 && PT_POINTER_WHEEL == 4);
        static_assert(PT_POINTER_EXIT == 5 && PT_POINTER_AUTOSCROLL_TICK == 6 && PT_POINTER_SYNC == 7 && PT_POINTER_CANCEL == 8);
        static_assert(PT_BUTTON_LEFT == 1 && PT_BUTTON_MIDDLE == 2 && PT_BUTTON_RIGHT == 4 && PT_BUTTON_X1 == 8 && PT_BUTTON_X2 == 16);
        static_assert(PT_POINTER_FLAG_ALLOW_REPORT == 2 && PT_POINTER_FLAG_HORIZONTAL == 4);
        static_assert(PT_POINTER_FLAG_ALLOW_COPY == 8 && PT_POINTER_FLAG_ALLOW_PASTE == 16 && PT_POINTER_FLAG_COPY_ON_SELECTION == 32);
        static_assert(PT_POINTER_COPY == 8 && PT_POINTER_PASTE == 16 && PT_REQUEST_POINTER_COPY == 1 && PT_REQUEST_PROGRAM_WRITE == 2);
        static_assert(PT_POINTER_DISCARD_FRAME == 9 && PT_POINTER_FLAG_ALLOW_LINK == 64 && PT_POINTER_FLAG_LINK_ONLY == 128);
        static_assert(PT_POINTER_LINK_HOVER == 32 && PT_POINTER_LINK == 64 && PT_REQUEST_LINK == 3);
        static_assert(PT_REQUEST_ABSENT == 0 && PT_REQUEST_CLEAR == 1 && PT_REQUEST_TEXT == 2);
        static_assert(PT_POINTER_PACKET_BYTES == 256 && PT_POINTER_MAX_COPIES == 512);
        static_assert(PT_POINTER_FLAG_CHECK_SCROLL_OFFSET == 1 && PT_POINTER_HANDLED == 1 &&
                      PT_POINTER_CAPTURE == 2 && PT_POINTER_AUTOSCROLL == 4);
        static_assert(sizeof(pt_pointer_event) == 72 && alignof(pt_pointer_event) == 8);
        static_assert(offsetof(pt_pointer_event, x_px) == 0 && offsetof(pt_pointer_event, y_px) == 8);
        static_assert(offsetof(pt_pointer_event, time_ns) == 16 && offsetof(pt_pointer_event, repeat_interval_ns) == 24);
        static_assert(offsetof(pt_pointer_event, presented_scroll_offset) == 32 && offsetof(pt_pointer_event, action) == 40);
        static_assert(offsetof(pt_pointer_event, mapping_epoch) == 44 && offsetof(pt_pointer_event, wheel_delta) == 48);
        static_assert(offsetof(pt_pointer_event, wheel_lines) == 52 && offsetof(pt_pointer_event, repeat_width_px) == 56);
        static_assert(offsetof(pt_pointer_event, repeat_height_px) == 58 && offsetof(pt_pointer_event, mods) == 60);
        static_assert(offsetof(pt_pointer_event, flags) == 62 && offsetof(pt_pointer_event, buttons) == 63);
        static_assert(offsetof(pt_pointer_event, presented_revision) == 64);
        static_assert(sizeof(pt_pointer_result) == 276 && alignof(pt_pointer_result) == 4);
        static_assert(offsetof(pt_pointer_result, byte_count) == 16 && offsetof(pt_pointer_result, copies) == 18);
        static_assert(offsetof(pt_pointer_result, bytes) == 20 && sizeof(pt_pointer_result::bytes) == 256);
        static_assert(offsetof(pt_pointer_result, changed) == 0 && offsetof(pt_pointer_result, effects) == 4);
        static_assert(offsetof(pt_pointer_result, mapping_epoch) == 8 && offsetof(pt_pointer_result, autoscroll_interval_ms) == 12);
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
        static_assert(offsetof(pt_appearance, cursor) == 48 && offsetof(pt_appearance, custom_selection) == 51);
        static_assert(offsetof(pt_appearance, selection) == 52 && offsetof(pt_appearance, _reserved3) == 55);
        static_assert(sizeof(pt_config) == 16 && alignof(pt_config) == 8 && offsetof(pt_config, appearance) == 8);
        static_assert(offsetof(pt_config, cols) == 0 && offsetof(pt_config, rows) == 4);
        static_assert(PT_MODIFY_OTHER_KEYS_2 == 64 && PT_AUTOREPEAT == 128);
        static_assert(PT_KEY_FLAG_EXTENDED == 1 && PT_KEY_FLAG_COMPOSING == 2 && PT_KEY_FLAG_HAS_UNICODE_CHAR == 4);
        static_assert(PT_KEY_FLAG_ALLOW_WIN32_INPUT == 8 && PT_KEY_FLAG_COMPOSED_TEXT == 16 && PT_KEY_FLAG_ALT_NUMPAD_CANDIDATE == 32);
        static_assert(PT_KEY_OUTCOME_SCROLL_TO_BOTTOM == 1 && PT_KEY_OUTCOME_ALT_NUMPAD == 2 && PT_KEY_OUTCOME_SUPPRESSED_REPEAT == 4);
        static_assert(sizeof(pt_key_event) == 40 && offsetof(pt_key_event, code) == 0 && offsetof(pt_key_event, action) == 4);
        static_assert(offsetof(pt_key_event, unshifted_codepoint) == 8 && offsetof(pt_key_event, mods) == 12);
        static_assert(offsetof(pt_key_event, consumed_mods) == 14 && offsetof(pt_key_event, utf8) == 16);
        static_assert(offsetof(pt_key_event, utf8_len) == 24 && offsetof(pt_key_event, virtual_key) == 32);
        static_assert(offsetof(pt_key_event, scan_code) == 34 && offsetof(pt_key_event, unicode_char) == 36);
        static_assert(offsetof(pt_key_event, flags) == 38);
        static_assert(sizeof(pt_key_result) == 16 && offsetof(pt_key_result, written) == 0);
        static_assert(offsetof(pt_key_result, outcome) == 8 && offsetof(pt_key_result, _reserved) == 12);
        static_assert(sizeof(pt_focus_result) == 8 && offsetof(pt_focus_result, changed) == 0);
        static_assert(offsetof(pt_focus_result, report) == 4 && offsetof(pt_focus_result, report_len) == 7);
        static_assert(sizeof(pt_layout_result) == 8 && alignof(pt_layout_result) == 4);
        static_assert(offsetof(pt_layout_result, changed) == 0 && offsetof(pt_layout_result, graphics_hr) == 4);
        static_assert(sizeof(pt_state) == 88 && alignof(pt_state) == 8 && offsetof(pt_state, viewport_active) == 12);
        static_assert(offsetof(pt_state, cols) == 0 && offsetof(pt_state, rows) == 2);
        static_assert(offsetof(pt_state, cursor_col) == 4 && offsetof(pt_state, cursor_row) == 6);
        static_assert(offsetof(pt_state, cursor_visible) == 8 && offsetof(pt_state, cursor_pending_wrap) == 9);
        static_assert(offsetof(pt_state, active_screen) == 10 && offsetof(pt_state, render_hold) == 11);
        static_assert(offsetof(pt_state, measured) == 13 && offsetof(pt_state, font_fallback) == 14);
        static_assert(offsetof(pt_state, has_selection) == 15 && offsetof(pt_state, mapping_epoch) == 36);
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
        static_assert(sizeof(pt_frame) == 184 && alignof(pt_frame) == 8 && offsetof(pt_frame, viewport) == 88);
        static_assert(offsetof(pt_frame, bind_swap_chain) == 104 && offsetof(pt_frame, outcome) == 112);
        static_assert(offsetof(pt_frame, graphics_hr) == 116 && offsetof(pt_frame, text) == 120);
        static_assert(PT_CHANGED_INPUT_RESET == 2048 && PT_TEXT_HAS_POSITION == 1 && PT_TEXT_CURSOR_VISIBLE == 2);
        static_assert(PT_TEXT_GRAPHEME_CLUSTERING == 4 && PT_TEXT_PENDING_WRAP == 8 && PT_TEXT_PREEDIT_ACTIVE == 16);
        static_assert(PT_CLAUSE_INPUT == 0 && PT_CLAUSE_CONVERTED == 1 && PT_CLAUSE_TARGET_CONVERTED == 2);
        static_assert(PT_CLAUSE_TARGET_UNCONVERTED == 3 && PT_CLAUSE_ERROR == 4 && PT_CLAUSE_FIXED == 5);
        static_assert(PT_ACTIVE_END == 0 && PT_ACTIVE_START == 1 && PT_ACTIVE_NONE == 2);
        static_assert(sizeof(pt_text_basis) == 64 && offsetof(pt_text_basis, reset_epoch) == 0);
        static_assert(offsetof(pt_text_basis, revision) == 8 && offsetof(pt_text_basis, preedit_revision) == 16);
        static_assert(offsetof(pt_text_basis, viewport) == 24 && offsetof(pt_text_basis, cell_width_px) == 40);
        static_assert(offsetof(pt_text_basis, cell_height_px) == 44 && offsetof(pt_text_basis, bar_width_px) == 48);
        static_assert(offsetof(pt_text_basis, cols) == 52 && offsetof(pt_text_basis, rows) == 54);
        static_assert(offsetof(pt_text_basis, column) == 56 && offsetof(pt_text_basis, row) == 58 && offsetof(pt_text_basis, flags) == 60);
        static_assert(sizeof(pt_preedit_clause) == 12 && offsetof(pt_preedit_clause, start) == 0);
        static_assert(offsetof(pt_preedit_clause, end) == 4 && offsetof(pt_preedit_clause, style) == 8);
        static_assert(sizeof(pt_preedit) == 40 && offsetof(pt_preedit, text) == 0 && offsetof(pt_preedit, clauses) == 8);
        static_assert(offsetof(pt_preedit, length) == 16 && offsetof(pt_preedit, clause_count) == 20);
        static_assert(offsetof(pt_preedit, selection_start) == 24 && offsetof(pt_preedit, selection_end) == 28);
        static_assert(offsetof(pt_preedit, active_end) == 32 && offsetof(pt_preedit, interim) == 33);
        static_assert(sizeof(pt_composition_edit) == 32 && offsetof(pt_composition_edit, reset_epoch) == 0);
        static_assert(offsetof(pt_composition_edit, commit) == 8 && offsetof(pt_composition_edit, next) == 16);
        static_assert(offsetof(pt_composition_edit, commit_length) == 24 && sizeof(pt_composition_result) == 24);
        static_assert(offsetof(pt_composition_result, written) == 0 && offsetof(pt_composition_result, preedit_revision) == 8);
        static_assert(offsetof(pt_composition_result, changed) == 16 && sizeof(pt_text_extent) == 20);
        static_assert(offsetof(pt_text_extent, left_px) == 0 && offsetof(pt_text_extent, top_px) == 4);
        static_assert(offsetof(pt_text_extent, right_px) == 8 && offsetof(pt_text_extent, bottom_px) == 12);
        static_assert(offsetof(pt_text_extent, clipped) == 16);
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

    pt_text_extent extent(const pt_frame& frame, const pt_preedit* next, uint32_t start, uint32_t end)
    {
        pt_text_extent box{};
        auto& b = frame.text;
        assert(pt_text_measure(&b, b.reset_epoch, b.preedit_revision, next, start, end, &box) == PT_OK);
        return box;
    }

    void narrowInterim()
    {
        OffscreenFixture f;
        f.focus();
        pt_changed_flags changed{};
        assert(pt_surface_resize(f.s, 1, 2, 0, 0, &changed) == PT_OK);
        for (auto text : {L"界a", L"a界b", L"a界"}) {
            auto next = preview(text);
            next.selection_start = text[0] == L'界' ? 0 : 1;
            next.active_end = PT_ACTIVE_NONE;
            next.interim = 1;
            auto frame = f.show(&next);
            Pixels pixels(f.target, frame);
            auto range = extent(frame, &next, next.selection_start, next.selection_end);
            assert(range.clipped && !range.left_px && !range.top_px);
            if (text[next.length - 1] == L'界') {
                // No selected owner fits. Don't substitute the unselected prefix.
                assert(!range.right_px && !range.bottom_px && pixels.solid(0, 0, dark));
                assert(!extent(frame, &next, 0, 1).right_px);
            } else {
                assert(range.right_px == int(pixels.cw) && range.bottom_px == int(pixels.ch));
                assert(pixels.at(0, 0) == defaultSelection);
                assert(!extent(frame, &next, next.length - 1, next.length).clipped);
            }
        }
    }

    void clippedCheckpointCaret()
    {
        Snapshot snapshot("abc", {16, 4});
        for (uint32_t visible : {0u, 1u}) {
            OffscreenFixture f(PT_CURSOR_BLOCK, PT_DRIVER_WARP, PT_SOURCE_SNAPSHOT);
            auto state = stateOf(f.s);
            auto left = 3 * state.cell_width_px;
            pt_viewport vp{left + visible, 4 * state.cell_height_px, 1, 1};
            assert(pt_surface_set_viewport(f.s, &vp, nullptr) == PT_OK);
            assert(write(f.s, snapshot.bytes.substr(0, snapshot.ready)) == PT_OK);
            auto frame = f.draw(PT_FRAME_DRAWN, PT_DRAW_INSPECT);
            assert(frame.text.cols == 16 && frame.text.column == 3 && frame.text.bar_width_px > visible);
            auto bar = extent(frame, nullptr, 0, 0);
            assert(bar.clipped && !bar.top_px);
            if (!visible) assert(!bar.left_px && !bar.right_px && !bar.bottom_px);
            else assert(bar.left_px == int(left) && bar.right_px == int(vp.width_px) && bar.bottom_px == int(state.cell_height_px));
        }
    }

    void invalidTextScale()
    {
        OffscreenFixture f;
        auto basis = f.draw().text;
        pt_text_extent box{};
        for (float scale : {0.f, -1.f, 17.f, NAN}) {
            for (bool horizontal : {false, true}) {
                auto invalid = basis;
                (horizontal ? invalid.viewport.scale_x : invalid.viewport.scale_y) = scale;
                assert(pt_text_measure(&invalid, 0, 0, nullptr, 0, 0, &box) == PT_INVALID_STATE);
            }
        }
    }

    void preeditHighlightContrast()
    {
        OffscreenFixture f;
        f.focus();
        auto next = preview(L"  ");
        next.selection_start = 0;
        next.selection_end = 1;
        next.active_end = PT_ACTIVE_NONE;
        next.interim = 1;
        pt_preedit_clause clause{1, 2, PT_CLAUSE_TARGET_CONVERTED};
        next.clauses = &clause;
        next.clause_count = 1;
        applyDefaultsWithSelection(f.s, {13, 13, 13});
        Pixels fallback(f.target, f.show(&next));
        assert(fallback.solid(0, 0, 0xffcccccc) && fallback.at(fallback.cw, 0) == 0xffcccccc);
        applyDefaultsWithSelection(f.s, {0x12, 0x34, 0x56});
        Pixels custom(f.target, f.draw());
        assert(custom.solid(0, 0, rgb) && custom.at(custom.cw, 0) == rgb);
    }

    void preeditGeometry()
    {
        OffscreenFixture f;
        f.focus();
        // Neither ClearType on green ink nor the green bar can contribute red.
        constexpr uint32_t black = 0xff000000, green = 0xff00ff00;
        pt_appearance appearance{.custom_colors = 1, .foreground = {0, 255, 0}, .cursor = {0, 255, 0}};
        assert(pt_surface_set_appearance(f.s, &appearance, nullptr) == PT_OK);
        pt_text_extent box{};
        pt_text_basis missing{};
        assert(pt_text_measure(&missing, 0, 0, nullptr, 0, 0, &box) == PT_INVALID_STATE);
        auto idle = f.draw();
        auto caret = extent(idle, nullptr, 0, 0);
        assert(caret.left_px == 0 && caret.right_px > 0 && !caret.clipped);
        auto empty = preview(L"");
        auto active = f.show(&empty);
        assert(active.text.flags & PT_TEXT_PREEDIT_ACTIVE);
        assert(pt_text_measure(&active.text, 0, active.text.preedit_revision, nullptr, 0, 0, &box) == PT_INVALID_STATE);
        assert(extent(active, &empty, 0, 0).right_px == caret.right_px);
        // Use same-frame grid ink as an independent control, without underline pixels.
        assert(write(f.s, "\x1b[?25l界e\u0301 e\x1b[2;16Hx") == PT_OK);
        for (bool clustering : {false, true}) {
            assert(write(f.s, clustering ? "\x1b[?2027h" : "\x1b[?2027l") == PT_OK);
            auto next = preview(L"界e\u0301❤️👩‍💻😀");
            pt_preedit_clause fixed{0, next.length, PT_CLAUSE_FIXED};
            next.clauses = &fixed;
            next.clause_count = 1;
            auto frame = f.show(&next);
            const auto& b = frame.text;
            assert(b.column == 15 && b.row == 1 && (b.flags & PT_TEXT_PENDING_WRAP));
            assert((b.flags & PT_TEXT_HAS_POSITION) && !(b.flags & PT_TEXT_CURSOR_VISIBLE));
            assert(bool(b.flags & PT_TEXT_GRAPHEME_CLUSTERING) == clustering);
            assert(b.viewport.width_px == frame.viewport.width_px && b.revision == frame.state.revision);
            int w = int(b.cell_width_px), h = int(b.cell_height_px);
            auto check = [&](uint32_t start, uint32_t end, int left, int right) {
                auto r = extent(frame, &next, start, end);
                assert(r.left_px == left * w && r.right_px == right * w && !r.clipped);
                assert(r.top_px == h && r.bottom_px == 2 * h);
            };
            int first = clustering ? 7 : 6;
            check(0, 1, first, first + 2);
            check(2, 3, first + 2, first + 3); // Combining mark belongs to the same owner.
            check(3, 5, first + 3, clustering ? 12 : 10);
            check(5, 10, clustering ? 12 : 10, 14);
            check(10, 12, 14, 16);
            auto bar = extent(frame, &next, 12, 12);
            assert(bar.right_px == 16 * w && bar.left_px == 16 * w - int(b.bar_width_px));
            Pixels pixels(f.target, frame);
            for (int y = h; y < 2 * h; ++y) assert(pixels.at(bar.left_px, y) == green);
            assert(pixels.solid(first - 1, 1, black) && !pixels.solid(first, 1, black));
            for (uint32_t i = 0; i < 3; ++i) assert(pixels.cell(first + i, 1) == pixels.cell(i, 0));
            assert(pixels.cell(first + 2, 1) != pixels.cell(4, 0));
            for (int x = first + 3; x < 16; ++x)
                assert(std::ranges::any_of(pixels.cell(x, 1), [](auto pixel) { return (pixel & 0xff0000) != 0; }));
            assert(pt_text_measure(&b, 0, b.preedit_revision, &next, 10, 11, &box) == PT_INVALID_ARG);
            assert(pt_text_measure(&b, 0, b.preedit_revision - 1, &next, 0, 0, &box) == PT_INVALID_STATE);
            assert(pt_text_measure(&b, 1, b.preedit_revision, &next, 0, 0, &box) == PT_INVALID_STATE);
        }
        auto next = preview(L"\u0301");
        auto isolated = f.show(&next);
        auto range = extent(isolated, &next, 0, 1);
        assert(range.right_px - range.left_px == int(isolated.state.cell_width_px));
        assert(write(f.s, "\r\n1\r\n2\r\n3\r\n4\r\n5") == PT_OK);
        pt_changed_flags changed{};
        assert(pt_surface_scroll_to(f.s, 0, &changed) == PT_OK);
        auto history = f.show(&next);
        assert(!(history.text.flags & PT_TEXT_HAS_POSITION));
        auto invisible = extent(history, &next, 0, 1);
        assert(invisible.clipped && !invisible.left_px && !invisible.right_px && !invisible.top_px && !invisible.bottom_px);
    }

    void preeditLayers()
    {
        OffscreenFixture f(PT_CURSOR_BLOCK, PT_DRIVER_WARP, PT_SOURCE_SNAPSHOT);
        Snapshot snapshot("scroll\r\na\r\nb\r\nc\r\nunderlay\r", {16, 4});
        assert(write(f.s, snapshot.bytes) == PT_OK);
        f.focus();
        assert(write(f.s, "\x1b_Ga=T,f=24,i=1,s=1,v=1,c=8,r=1,C=1,z=2;/wAA\x1b\\") == PT_OK);
        selectCells(f.s, {0, 3}, {4, 3});
        auto before = f.draw();
        Pixels original(f.target, before);
        assert(original.solid(1, 3, red) && selectionText(f.s) == "under");
        auto next = preview(L"      ");
        pt_preedit_clause clauses[]{{0, 1, PT_CLAUSE_INPUT}, {1, 2, PT_CLAUSE_CONVERTED},
            {2, 3, PT_CLAUSE_TARGET_CONVERTED}, {3, 4, PT_CLAUSE_TARGET_UNCONVERTED},
            {4, 5, PT_CLAUSE_ERROR}, {5, 6, PT_CLAUSE_FIXED}};
        next.clauses = clauses;
        next.clause_count = 6;
        auto frame = f.show(&next);
        Pixels overlay(f.target, frame);
        for (uint32_t x = 0; x < 6; ++x) {
            assert(overlay.at(x * overlay.cw, 3 * overlay.ch) == (x == 2 || x == 3 ? defaultSelection : dark));
            for (uint32_t j = 0; j < x; ++j) assert(overlay.cell(j, 3) != overlay.cell(x, 3));
        }
        assert(overlay.at(6 * overlay.cw, 3 * overlay.ch) == white && overlay.solid(7, 3, red));
        next = preview(L"한 ");
        next.interim = 1;
        next.active_end = PT_ACTIVE_NONE;
        next.selection_start = 0;
        next.selection_end = 1;
        auto interim = f.show(&next);
        Pixels block(f.target, interim);
        auto r = extent(interim, &next, 0, 1);
        assert(r.left_px == 0 && r.right_px == 2 * int(block.cw));
        for (auto x = r.left_px; x < r.right_px; ++x) assert(block.at(x, r.top_px) == defaultSelection);
        assert(block.at(r.right_px, r.top_px) == dark); // No bar after the interim syllable.
        assert(rowText(f.s, 3) == "underlay" && selectionText(f.s) == "under");
        assert(interim.state.total_rows == before.state.total_rows && interim.state.snapshot_bytes == before.state.snapshot_bytes);
        assert(Pixels(f.target, f.show(nullptr)).data == original.data);
    }

    void finalCommitRestoresImage()
    {
        OffscreenFixture f;
        f.focus();
        auto image = f.paint("\x1b[?25l\x1b_Ga=T,f=24,i=1,s=1,v=1,c=8,r=1,C=1,z=2;////\x1b\\");
        assert(image.solid(1, 0, white));
        auto next = preview(L"a");
        auto frame = f.show(&next);
        auto bar = extent(frame, &next, 1, 1);
        Pixels pixels(f.target, frame);
        for (int y = bar.top_px; y < bar.bottom_px; ++y)
            assert(pixels.at(bar.left_px, y) != pixels.at(bar.right_px, y));
        pt_composition_edit edit{0, units(L"あ"), nullptr, 1};
        pt_composition_result result{};
        uint8_t bytes[3];
        assert(pt_surface_apply_composition(f.s, &edit, bytes, 3, &result) == PT_OK);
        assert(result.written == 3 && std::string_view(reinterpret_cast<char*>(bytes), 3) == "あ");
        auto committed = f.draw();
        assert(!(committed.text.flags & PT_TEXT_PREEDIT_ACTIVE) && (result.changed & PT_CHANGED_FRAME));
        assert(Pixels(f.target, committed).data == image.data);
    }

    void preeditClipping()
    {
        OffscreenFixture f;
        f.focus();
        pt_changed_flags changed{};
        assert(pt_surface_resize(f.s, 5, 2, 0, 0, &changed) == PT_OK);
        auto next = preview(L"界界界界");
        auto frame = f.show(&next);
        int w = int(frame.state.cell_width_px);
        auto hidden = extent(frame, &next, 0, 2);
        assert(hidden.clipped && !hidden.right_px && !hidden.bottom_px);
        auto partial = extent(frame, &next, 1, 3);
        assert(partial.clipped && !partial.left_px && partial.right_px == w * 2);
        auto last = extent(frame, &next, 3, 4);
        assert(!last.clipped && last.left_px == w * 2 && last.right_px == w * 4);
        auto caret = extent(frame, &next, 4, 4);
        assert(caret.left_px == 4 * w && Pixels(f.target, frame).at(caret.left_px, 0) == white);
        next.selection_start = 0;
        next.active_end = PT_ACTIVE_START;
        auto first = f.show(&next);
        assert(extent(first, &next, 0, 0).left_px == 0 && extent(first, &next, 3, 4).clipped);
        next.selection_start = 1;
        next.selection_end = 3;
        next.interim = 1;
        next.active_end = PT_ACTIVE_NONE;
        auto middle = f.show(&next);
        auto block = extent(middle, &next, 1, 3);
        assert(!block.clipped && !block.left_px && block.right_px == 4 * w);
        Pixels pixels(f.target, middle);
        assert(pixels.solid(4, 0, dark) && pixels.at(0, 0) == defaultSelection);

        // At one column no wide owner can be shown, only the active caret.
        assert(pt_surface_resize(f.s, 1, 2, 0, 0, &changed) == PT_OK);
        next = preview(L"界界");
        auto narrow = f.show(&next);
        assert(extent(narrow, &next, 0, 2).clipped);
        assert(extent(narrow, &next, 0, 0).clipped && !extent(narrow, &next, 0, 0).right_px);
        assert(extent(narrow, &next, 2, 2).right_px > 0);
        assert(write(f.s, "\x1b[?2027l") == PT_OK);
        next = preview(L"a界\u0301");
        next.selection_start = next.selection_end = 2;
        auto inside = f.show(&next);
        auto active = extent(inside, &next, 2, 2);
        assert(active.right_px > active.left_px && Pixels(f.target, inside).at(active.left_px, 0) == white);
    }

    void heldPreedit()
    {
        OffscreenFixture f;
        f.focus();
        auto next = preview(L"語");
        auto frame = f.show(&next);
        Pixels original(f.target, frame);
        assert(write(f.s, "\x1b[?2026h\x1b[3;5H") == PT_OK);
        pt_viewport vp{original.width + 1, original.height, 1, 1};
        assert(pt_surface_set_viewport(f.s, &vp, nullptr) == PT_OK);
        auto suffix = preview(L"字");
        pt_composition_edit edit{0, units(L"日"), &suffix, 1};
        pt_composition_result result{};
        uint8_t bytes[3];
        assert(pt_surface_apply_composition(f.s, &edit, bytes, 3, &result) == PT_OK);
        assert(result.written == 3 && std::string_view(reinterpret_cast<char*>(bytes), 3) == "日");
        assert(result.changed == PT_CHANGED_STATE);
        pt_text_extent box{};
        assert(pt_text_measure(&frame.text, 0, result.preedit_revision, &suffix, 0, 1, &box) == PT_INVALID_STATE);
        assert(!f.draw(PT_FRAME_HELD, PT_DRAW_FORCE).text.revision);
        assert(Pixels(f.target, frame).data == original.data);
        edit = {};
        assert(pt_surface_apply_composition(f.s, &edit, nullptr, 0, &result) == PT_OK && !result.written);
        assert(result.changed == PT_CHANGED_STATE && !f.draw(PT_FRAME_HELD).text.revision);
        assert(Pixels(f.target, frame).data == original.data);
        assert(write(f.s, "\x1b[?2026l") == PT_OK);
        auto released = f.draw();
        assert(!(released.text.flags & PT_TEXT_PREEDIT_ACTIVE) && released.text.column == 4 && released.text.row == 2);
        assert(released.text.viewport.width_px == vp.width_px && released.text.preedit_revision == result.preedit_revision);
        assert(Pixels(f.target, released).solid(0, 0, dark));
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
    kittyLifecycle(PT_DRIVER_WARP);
    kittyLifecycle(PT_DRIVER_AUTO);
    kittyFormats();
    kittyLayers();
    selectionLayers();
    kittyPlaceholders();
    kittyGeometry();
    kittyCheckpoints();
    composition();
    narrowInterim();
    clippedCheckpointCaret();
    invalidTextScale();
    preeditHighlightContrast();
    preeditGeometry();
    preeditLayers();
    preeditClipping();
    finalCommitRestoresImage();
    heldPreedit();
    explicitGrid();
    unicode(PT_DRIVER_WARP);
    unicode(PT_DRIVER_AUTO);
    emoji(PT_DRIVER_WARP);
    emoji(PT_DRIVER_AUTO);
    longAscii(PT_DRIVER_WARP);
    longAscii(PT_DRIVER_AUTO);
    scripts(PT_DRIVER_WARP);
    scripts(PT_DRIVER_AUTO);
    cursorReplay(PT_DRIVER_WARP);
    cursorReplay(PT_DRIVER_AUTO);
    selectionCursor();
    heldSelection();
    synchronizedOutput();
    cursors();
    decorations();
    underlineColors(PT_DRIVER_WARP);
    underlineColors(PT_DRIVER_AUTO);
    textStyles();
    selectionAppearance();
    wideSelection();
    staggeredRectangle();
    selectionContrast();
    adjacentAsciiSelection();
    selectionShaping();
    recolor();
    fonts();
    specimen(PT_DRIVER_WARP);
    specimen(PT_DRIVER_AUTO);
    contracts();
    linkUnderline();
    linkBounds();
    linkEvidence();
    linkRemap();
    linkActivation();
    readback();
}
