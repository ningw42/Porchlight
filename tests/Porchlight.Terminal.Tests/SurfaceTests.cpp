#include "Test.h"

void renderTests();

static void lifecycle()
{
    assert(pt_abi_version() == 2);
    pt_surface* surface = nullptr;
    assert(pt_surface_create(nullptr, &surface) == PT_OK);
    pt_state state{};
    assert(pt_surface_get_state(surface, &state) == PT_OK);
    assert(state.cols == 80 && state.rows == 30 && state.cursor_visible);
    assert(state.cell_width_px && state.cell_height_px);
    pt_surface_destroy(&surface);
    assert(surface == nullptr);
    pt_surface_destroy(&surface);
    pt_surface_destroy(nullptr);
}

static void splitStream()
{
    pt_surface* s{};
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    auto initial = stateOf(s);
    assert(write(s, {}) == PT_OK && stateOf(s).revision == initial.revision);
    for (char c : std::string_view("\x1b[2;1Hé界e\u0301"))
        assert(write(s, {&c, 1}) == PT_OK);
    auto state = stateOf(s);
    assert(state.cursor_col == 4 && state.cursor_row == 1 && state.revision > initial.revision);
    size_t length{};
    assert(pt_surface_read_row_utf8(s, 1, nullptr, 0, &length) == PT_BUFFER_TOO_SMALL && length == 8);
    uint8_t row[9]{};
    row[8] = '!';
    assert(pt_surface_read_row_utf8(s, 1, row, 7, &length) == PT_BUFFER_TOO_SMALL && length == 8);
    assert(pt_surface_read_row_utf8(s, 1, row, 9, &length) == PT_OK && length == 8);
    assert(std::string_view(reinterpret_cast<char*>(row), 9) == "é界e\u0301!");
    assert(pt_surface_read_row_utf8(s, 0, nullptr, 0, &length) == PT_OK && length == 0);
    assert(pt_surface_read_row_utf8(s, 30, row, 9, &length) == PT_INVALID_ARG);
    pt_surface_destroy(&s);
}

static void orderedReplies()
{
    pt_surface* s{};
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    pt_write_result out{};
    uint8_t buf[4];
    assert(write(s, "x", &out, nullptr, 1) == PT_INVALID_ARG);
    assert(pt_surface_write(s, nullptr, 1, buf, 4, &out, nullptr) == PT_INVALID_ARG);
    assert(write(s, "\x1b[6n") == PT_OK); // discard
    assert(write(s, "\x1b[6", &out) == PT_OK && !out.reply_remaining);
    pt_changed_flags changed{};
    assert(write(s, "n\x1b[4;7H\x1b[6n", &out, buf, 4, &changed) == PT_OK);
    assert(out.reply_len == 4 && out.reply_remaining == 8 && (changed & PT_CHANGED_CURSOR));
    std::string reply(reinterpret_cast<char*>(buf), out.reply_len);
    assert(write(s, "x\x1b[6n", &out) == PT_OK && out.reply_remaining == 14);
    while (out.reply_remaining) {
        assert(pt_surface_drain_replies(s, buf, 4, &out) == PT_OK);
        assert(out.reply_len);
        reply.append(reinterpret_cast<char*>(buf), out.reply_len);
    }
    assert(reply == "\x1b[1;1R\x1b[4;7R\x1b[4;8R");
    std::string flood;
    for (int i = 0; i < 12000; ++i) flood += "\x1b[6n";
    assert(write(s, flood) == PT_OK); // discarded replies don't consume queue space
    auto before = stateOf(s);
    assert(write(s, "x" + flood, &out) == PT_FAULTED);
    auto after = stateOf(s);
    assert(after.revision > before.revision && after.cursor_col == before.cursor_col + 1);
    assert(write(s, "x") == PT_FAULTED);
    assert(pt_surface_reset(s, &changed) == PT_FAULTED);
    assert(pt_surface_resize(s, 5, 5, 0, 0, &changed) == PT_FAULTED);
    assert(pt_surface_drain_replies(s, buf, 4, &out) == PT_FAULTED);
    pt_viewport vp{640, 480, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_FAULTED);
    assert(pt_surface_set_focused(s, 1, nullptr) == PT_FAULTED);
    pt_target* target;
    pt_frame frame;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_draw(target, s, 0, &frame) == PT_FAULTED);
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
}

static void gridAndModes()
{
    pt_surface* s{};
    pt_config config{65536, 1, 0};
    assert(pt_surface_create(&config, &s) == PT_INVALID_ARG && !s);
    config = {8, 3, 0};
    assert(pt_surface_create(&config, &s) == PT_OK);
    assert(stateOf(s).cols == 8 && stateOf(s).rows == 3);
    pt_changed_flags changed{};
    assert(pt_surface_resize(s, 0, 1, 0, 0, &changed) == PT_INVALID_ARG);
    assert(pt_surface_resize(s, 1, 65536, 0, 0, &changed) == PT_INVALID_ARG);
    assert(pt_surface_resize(s, 5, 2, 9, 17, &changed) == PT_OK && (changed & PT_CHANGED_GRID_SIZE));
    auto state = stateOf(s);
    assert(state.cols == 5 && state.rows == 2 && state.cell_width_px == 9 && state.cell_height_px == 17);

    assert(write(s, "\x1b[?1049h\x1b[?1;66;1000;1004;2004;2026;9001h\x1b[?25l12345", nullptr, nullptr, 0, &changed) == PT_OK);
    assert(changed & PT_CHANGED_MODES);
    state = stateOf(s);
    assert(state.active_screen == PT_ALTERNATE && state.render_hold && !state.cursor_visible && state.cursor_pending_wrap);
    assert(state.input_modes == (PT_DECCKM | PT_DECKPAM | PT_MOUSE_TRACKING | PT_FOCUS_REPORTING | PT_BRACKETED_PASTE | PT_WIN32_INPUT));
    assert(pt_surface_reset(s, &changed) == PT_OK && (changed & PT_CHANGED_MODES) && (changed & PT_CHANGED_FRAME));
    assert(!stateOf(s).render_hold && !stateOf(s).input_modes && stateOf(s).active_screen == PT_PRIMARY);
    assert(write(s, "\x1b[?1h\x1b[4;") == PT_OK);
    pt_surface_destroy(&s);
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    assert(write(s, std::string(2029, '\n')) == PT_OK);
    state = stateOf(s);
    assert(state.scroll_offset == 2000 && state.total_rows == 2030);
    // The first over-limit line evicts a whole history page.
    assert(write(s, "\n") == PT_OK && stateOf(s).scroll_offset < 2000);
    pt_surface_destroy(&s);
    config = {0, 0, 1};
    assert(pt_surface_create(&config, &s) == PT_OK);
    assert(write(s, "3H") == PT_OK && !stateOf(s).input_modes && stateOf(s).cursor_col == 2);
    assert(write(s, std::string(60, '\n')) == PT_OK && stateOf(s).total_rows == 30);
    pt_surface_destroy(&s);
}

static std::string encode(pt_surface* s, const pt_key_event& key)
{
    size_t len{};
    auto status = pt_surface_encode_key(s, &key, nullptr, 0, &len);
    if (status == PT_OK && !len) return {};
    assert(status == PT_BUFFER_TOO_SMALL && len);
    std::string result(len, ' ');
    auto buf = reinterpret_cast<uint8_t*>(result.data());
    assert(pt_surface_encode_key(s, &key, buf, len - 1, &len) == PT_BUFFER_TOO_SMALL && len == result.size());
    assert(pt_surface_encode_key(s, &key, buf, len, &len) == PT_OK && len == result.size());
    return result;
}

static void userInput()
{
    pt_surface* s{};
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    pt_key_event key{};
    key.code = PT_KEY_ARROW_UP;
    key.action = PT_PRESS;
    key.virtual_key = 38;
    key.scan_code = 72;
    key.extended = true;
    key.has_unicode_char = true;
    key.allow_win32_input = true;
    assert(encode(s, key) == "\x1b[A");
    assert(write(s, "\x1b[?1h") == PT_OK && encode(s, key) == "\x1bOA");
    assert(write(s, "\x1b[?1l") == PT_OK && encode(s, key) == "\x1b[A");
    key.action = PT_RELEASE;
    assert(encode(s, key).empty());
    key.action = PT_PRESS;
    assert(write(s, "\x1b[?9001h") == PT_OK);
    key.allow_win32_input = false;
    assert(encode(s, key) == "\x1b[A");
    key.allow_win32_input = true;
    assert(encode(s, key) == "\x1b[38;72;0;1;256;1_");
    assert(write(s, "\x1b[>1u") == PT_OK && stateOf(s).kitty_keyboard_flags == 1);
    assert(encode(s, key) == "\x1b[A");
    pt_key_event escape{};
    escape.code = PT_KEY_ESCAPE;
    escape.action = PT_PRESS;
    escape.virtual_key = 27;
    escape.scan_code = 1;
    escape.allow_win32_input = true;
    assert(encode(s, escape) == "\x1b[27u");
    escape.mods = PT_SHIFT | PT_CTRL;
    assert(encode(s, escape) == "\x1b[27;6u");
    assert(write(s, "\x1b[<u") == PT_OK && encode(s, key) == "\x1b[38;72;0;1;256;1_");
    assert(write(s, "\x1b[?9001l") == PT_OK && encode(s, key) == "\x1b[A");
    size_t len{};
    key.consumed_mods = 0x8000;
    assert(pt_surface_encode_key(s, &key, nullptr, 0, &len) == PT_INVALID_ARG);
    key.consumed_mods = 0;
    key.code = 0xffff;
    assert(pt_surface_encode_key(s, &key, nullptr, 0, &len) == PT_INVALID_ARG);
    pt_surface_destroy(&s);
}

static void paste()
{
    pt_surface* s{};
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    pt_write_result out{};
    assert(write(s, "\x1b[6n", &out) == PT_OK && out.reply_remaining == 6);
    auto checkPaste = [&](std::string_view expected) {
        auto input = reinterpret_cast<const uint8_t*>("字");
        size_t len{};
        auto rev = stateOf(s).revision;
        assert(pt_surface_encode_paste(s, input, 3, nullptr, 0, &len) == PT_BUFFER_TOO_SMALL && len == expected.size());
        uint8_t bytes[32];
        assert(pt_surface_encode_paste(s, input, 3, bytes, len, &len) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(bytes), len) == expected && stateOf(s).revision == rev);
    };
    checkPaste("字");
    assert(write(s, "\x1b[?2004h") == PT_OK);
    checkPaste("\x1b[200~字\x1b[201~");
    assert(write(s, "\x1b[?2004l") == PT_OK);
    checkPaste("字");
    uint8_t buf[32];
    assert(pt_surface_drain_replies(s, buf, sizeof buf, &out) == PT_OK && !out.reply_remaining);
    assert(std::string_view(reinterpret_cast<char*>(buf), out.reply_len) == "\x1b[1;1R");
    pt_surface_destroy(&s);
}

static void resetReplies()
{
    pt_surface* s{};
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    pt_write_result out{};
    assert(write(s, "\x1b[6n", &out) == PT_OK && out.reply_remaining == 6);
    pt_changed_flags changed{};
    assert(pt_surface_reset(s, &changed) == PT_OK);
    assert(pt_surface_drain_replies(s, nullptr, 0, &out) == PT_OK && !out.reply_remaining);
    pt_surface_destroy(&s);
}

static void layout()
{
    pt_surface* s{};
    pt_config config{0, 0, 0, 4};
    assert(pt_surface_create(&config, &s) == PT_INVALID_ARG && !s);
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    auto before = stateOf(s);
    pt_changed_flags flags{};
    pt_viewport vp{before.cell_width_px * 11 + 1, before.cell_height_px * 4 + 1, 1, 1};
    assert(pt_surface_set_viewport(nullptr, &vp, nullptr) == PT_INVALID_ARG);
    assert(pt_surface_set_viewport(s, nullptr, nullptr) == PT_INVALID_ARG);
    for (auto invalid : {pt_viewport{0, 1, 1, 1}, {1, 0, 1, 1}, {16385, 1, 1, 1}, {1, 16385, 1, 1},
                         {1, 1, NAN, 1}, {1, 1, 1, INFINITY}, {1, 1, 0, 1}, {1, 1, 1, -1}, {1, 1, 17, 1}})
        assert(pt_surface_set_viewport(s, &invalid, nullptr) == PT_INVALID_ARG);
    assert(stateOf(s).revision == before.revision);
    assert(pt_surface_set_viewport(s, &vp, &flags) == PT_OK && (flags & PT_CHANGED_GRID_SIZE));
    auto first = stateOf(s);
    assert(first.cols == 11 && first.rows == 4 && first.revision > before.revision);
    assert(pt_surface_set_viewport(s, &vp, &flags) == PT_OK && !flags && stateOf(s).revision == first.revision);
    assert(pt_surface_set_focused(nullptr, 1, nullptr) == PT_INVALID_ARG);
    assert(pt_surface_set_focused(s, 2, nullptr) == PT_INVALID_ARG);
    assert(pt_surface_set_focused(s, 1, &flags) == PT_OK && !flags);
    assert(pt_surface_set_focused(s, 0, &flags) == PT_OK && flags == (PT_CHANGED_STATE | PT_CHANGED_CURSOR | PT_CHANGED_FRAME));
    assert(stateOf(s).revision == first.revision + 1);
    assert(pt_surface_set_focused(s, 0, &flags) == PT_OK && !flags);
    assert(write(s, "\x1b[?2026h", nullptr, nullptr, 0, &flags) == PT_OK);
    assert((flags & PT_CHANGED_STATE) && !(flags & PT_CHANGED_FRAME));
    assert(pt_surface_set_focused(s, 1, &flags) == PT_OK && flags == (PT_CHANGED_CURSOR | PT_CHANGED_STATE));
    vp.scale_x = 2;
    assert(pt_surface_set_viewport(s, &vp, &flags) == PT_OK && (flags & PT_CHANGED_CELL_SIZE));
    auto scaled = stateOf(s);
    assert(scaled.cell_width_px > first.cell_width_px && scaled.cell_height_px == first.cell_height_px);
    assert(scaled.cols == vp.width_px / scaled.cell_width_px && scaled.rows == first.rows);
    assert(scaled.render_hold && !(flags & PT_CHANGED_FRAME) && (flags & PT_CHANGED_STATE));
    assert(write(s, "\x1b[?2026l", nullptr, nullptr, 0, &flags) == PT_OK && (flags & PT_CHANGED_FRAME));
    assert(!stateOf(s).render_hold);
    vp = {1, 1, 2, 2};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    auto tiny = stateOf(s);
    assert(tiny.cols == 1 && tiny.rows == 1 && tiny.cell_height_px > first.cell_height_px);
    assert(pt_surface_resize(s, 1, 1, 0, 0, &flags) == PT_OK && !(flags & PT_CHANGED_CELL_SIZE));
    assert(stateOf(s).cell_width_px == tiny.cell_width_px && stateOf(s).cell_height_px == tiny.cell_height_px);
    assert(pt_surface_resize(s, 1, 1, 5, 6, &flags) == PT_OK);
    assert(flags == (PT_CHANGED_FRAME | PT_CHANGED_STATE | PT_CHANGED_CELL_SIZE));
    pt_surface_destroy(&s);
}

int wmain()
{
    layout();
    renderTests();
    lifecycle();
    splitStream();
    orderedReplies();
    gridAndModes();
    userInput();
    paste();
    resetReplies();
    puts("Terminal surface tests passed.");
}
