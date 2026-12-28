#define PT_BUILD
#include "Porchlight.Terminal.h"
#include <ghostty/vt/formatter.h>
extern "C" {
#include <ghostty/vt/key.h>
#include <ghostty/vt/paste.h>
}
#include <algorithm>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <utility>

namespace {
    void check(GhosttyResult result)
    {
        switch (result) {
        case GHOSTTY_SUCCESS: return;
        case GHOSTTY_OUT_OF_MEMORY: throw PT_OUT_OF_MEMORY;
        case GHOSTTY_INVALID_VALUE: throw PT_INVALID_ARG;
        case GHOSTTY_OUT_OF_SPACE: throw PT_BUFFER_TOO_SMALL;
        default: throw PT_INTERNAL;
        }
    }

    GhosttyMods modifiers(uint16_t bits)
    {
        if (bits & ~(PT_SHIFT | PT_CTRL | PT_ALT | PT_SUPER | PT_CAPS_LOCK | PT_NUM_LOCK |
                     PT_RIGHT_SHIFT | PT_RIGHT_CTRL | PT_RIGHT_ALT | PT_RIGHT_SUPER)) throw PT_INVALID_ARG;
        GhosttyMods mods = 0;
        if (bits & PT_SHIFT) mods |= GHOSTTY_MODS_SHIFT;
        if (bits & PT_CTRL) mods |= GHOSTTY_MODS_CTRL;
        if (bits & PT_ALT) mods |= GHOSTTY_MODS_ALT;
        if (bits & PT_SUPER) mods |= GHOSTTY_MODS_SUPER;
        if (bits & PT_CAPS_LOCK) mods |= GHOSTTY_MODS_CAPS_LOCK;
        if (bits & PT_NUM_LOCK) mods |= GHOSTTY_MODS_NUM_LOCK;
        if (bits & PT_RIGHT_SHIFT) mods |= GHOSTTY_MODS_SHIFT_SIDE;
        if (bits & PT_RIGHT_CTRL) mods |= GHOSTTY_MODS_CTRL_SIDE;
        if (bits & PT_RIGHT_ALT) mods |= GHOSTTY_MODS_ALT_SIDE;
        if (bits & PT_RIGHT_SUPER) mods |= GHOSTTY_MODS_SUPER_SIDE;
        return mods;
    }

    template<typename F>
    pt_status boundary(F operation) noexcept
    {
        try {
            operation();
            return PT_OK;
        } catch (decltype(PT_OK) status) {
            return status;
        } catch (const std::bad_alloc&) {
            return PT_OUT_OF_MEMORY;
        } catch (...) {
            return PT_INTERNAL;
        }
    }
}

struct pt_surface {
    mutable std::mutex mutex;
    GhosttyTerminal terminal{};
    pt_state state{};

    GhosttyFormatter formatter{};
    GhosttyKeyEncoder encoder{};
    std::deque<uint8_t> replies;
    bool held{};
    bool retainReplies{};
    bool faulted{};

    // Ghostty invokes both effects synchronously under the caller's lock.
    static void writePty(GhosttyTerminal, void* data, const uint8_t* bytes, size_t len) noexcept
    {
        auto& s = *static_cast<pt_surface*>(data);
        if (!s.retainReplies || s.faulted || !len) return;
        if (len > 65536 - s.replies.size()) {
            s.faulted = true;
            return;
        }
        try {
            s.replies.insert(s.replies.end(), bytes, bytes + len);
        } catch (...) {
            s.faulted = true;
        }
    }

    static void renderHold(GhosttyTerminal, void* data, bool held) noexcept
    {
        static_cast<pt_surface*>(data)->held = held;
    }

    void drain(uint8_t* buf, size_t cap, pt_write_result& out)
    {
        out.reply_len = std::min(replies.size(), cap);
        for (size_t i = 0; i < out.reply_len; ++i) {
            buf[i] = replies.front();
            replies.pop_front();
        }
        out.reply_remaining = replies.size();
    }

    ~pt_surface()
    {
        ghostty_key_encoder_free(encoder);
        ghostty_formatter_free(formatter);
        ghostty_terminal_free(terminal);
    }

    template<typename T>
    T get(GhosttyTerminalData key) const
    {
        T value{};
        check(ghostty_terminal_get(terminal, key, &value));
        return value;
    }

    bool mode(GhosttyMode key) const
    {
        GhosttyTerminalModeConfig config{key, false};
        check(ghostty_terminal_get(terminal, GHOSTTY_TERMINAL_DATA_MODE, &config));
        return config.value;
    }

    pt_changed_flags refresh(const pt_state& before) try
    {
        state.render_hold = held;
        state.cols = get<uint16_t>(GHOSTTY_TERMINAL_DATA_COLS);
        state.rows = get<uint16_t>(GHOSTTY_TERMINAL_DATA_ROWS);
        state.cursor_col = get<uint16_t>(GHOSTTY_TERMINAL_DATA_CURSOR_X);
        state.cursor_row = get<uint16_t>(GHOSTTY_TERMINAL_DATA_CURSOR_Y);
        state.cursor_visible = get<bool>(GHOSTTY_TERMINAL_DATA_CURSOR_VISIBLE);
        state.cursor_pending_wrap = get<bool>(GHOSTTY_TERMINAL_DATA_CURSOR_PENDING_WRAP);
        state.active_screen = get<GhosttyTerminalScreen>(GHOSTTY_TERMINAL_DATA_ACTIVE_SCREEN) ==
            GHOSTTY_TERMINAL_SCREEN_ALTERNATE ? uint8_t(PT_ALTERNATE) : uint8_t(PT_PRIMARY);
        state.kitty_keyboard_flags = get<uint8_t>(GHOSTTY_TERMINAL_DATA_KITTY_KEYBOARD_FLAGS);
        state.input_modes = 0;
        if (mode(GHOSTTY_MODE_CURSOR_KEYS)) state.input_modes |= PT_DECCKM;
        if (mode(GHOSTTY_MODE_KEYPAD_KEYS)) state.input_modes |= PT_DECKPAM;
        if (mode(GHOSTTY_MODE_BRACKETED_PASTE)) state.input_modes |= PT_BRACKETED_PASTE;
        if (mode(GHOSTTY_MODE_FOCUS_EVENT)) state.input_modes |= PT_FOCUS_REPORTING;
        if (get<bool>(GHOSTTY_TERMINAL_DATA_MOUSE_TRACKING)) state.input_modes |= PT_MOUSE_TRACKING;
        if (mode(GHOSTTY_MODE_WIN32_INPUT)) state.input_modes |= PT_WIN32_INPUT;
        auto scrollbar = get<GhosttyTerminalScrollbar>(GHOSTTY_TERMINAL_DATA_SCROLLBAR);
        state.total_rows = scrollbar.total;
        state.scroll_offset = scrollbar.offset;
        ++state.revision;

        pt_changed_flags changed = PT_CHANGED_FRAME;
        if (before.cursor_col != state.cursor_col || before.cursor_row != state.cursor_row ||
            before.cursor_visible != state.cursor_visible || before.cursor_pending_wrap != state.cursor_pending_wrap)
            changed |= PT_CHANGED_CURSOR;
        if (before.cols != state.cols || before.rows != state.rows) changed |= PT_CHANGED_GRID_SIZE;
        if (before.total_rows != state.total_rows || before.scroll_offset != state.scroll_offset)
            changed |= PT_CHANGED_SCROLLBAR;
        if (before.input_modes != state.input_modes || before.kitty_keyboard_flags != state.kitty_keyboard_flags ||
            before.active_screen != state.active_screen || before.render_hold != state.render_hold)
            changed |= PT_CHANGED_MODES;
        return changed;
    } catch (...) {
        // A failed snapshot must never make consumed VT look retryable.
        state = before;
        faulted = true;
        throw PT_FAULTED;
    }
};

uint32_t __cdecl pt_abi_version() { return 1; }

const char* __cdecl pt_result_string(pt_status status)
{
    switch (status) {
    case PT_OK: return "Success";
    case PT_INVALID_ARG: return "Invalid argument";
    case PT_OUT_OF_MEMORY: return "Out of memory";
    case PT_BUFFER_TOO_SMALL: return "Buffer too small";
    case PT_FAULTED: return "Terminal surface faulted";
    default: return "Internal terminal error";
    }
}

pt_status __cdecl pt_surface_create(const pt_config* config, pt_surface** out)
{
    if (!out) return PT_INVALID_ARG;
    *out = nullptr;
    auto cols = config && config->cols ? config->cols : 80;
    auto rows = config && config->rows ? config->rows : 30;
    if (cols > UINT16_MAX || rows > UINT16_MAX) return PT_INVALID_ARG;
    return boundary([&] {
        auto s = std::make_unique<pt_surface>();
        check(ghostty_terminal_new(nullptr, &s->terminal, uint16_t(cols), uint16_t(rows)));
        size_t lines = config && config->disable_scrollback ? 0 : 2000;
        // The default 10,000-byte cap would prune history before the line limit.
        size_t bytes = lines ? SIZE_MAX : 0;
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_SCROLLBACK_MAX_BYTES, &bytes));
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_SCROLLBACK_MAX_LINES, &lines));
        check(ghostty_formatter_terminal_new(nullptr, &s->formatter, s->terminal));
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_USERDATA, s.get()));
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_WRITE_PTY,
            reinterpret_cast<const void*>(&pt_surface::writePty)));
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_RENDER_HOLD,
            reinterpret_cast<const void*>(&pt_surface::renderHold)));
        check(ghostty_key_encoder_new(nullptr, &s->encoder));
        s->refresh({});
        *out = s.release();
    });
}

void __cdecl pt_surface_destroy(pt_surface** surface)
{
    if (surface) delete std::exchange(*surface, nullptr);
}

pt_status __cdecl pt_surface_get_state(const pt_surface* s, pt_state* out)
{
    if (!s || !out) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        *out = s->state;
    });
}

pt_status __cdecl pt_surface_write(pt_surface* s, const uint8_t* data, size_t len,
    uint8_t* reply_buf, size_t reply_cap, pt_write_result* out, pt_changed_flags* changed)
{
    if (!s || (!data && len) || (out && !reply_buf && reply_cap)) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        if (out) *out = {0, s->replies.size()};
        if (changed) *changed = 0;
        if (!len) return;
        auto before = s->state;
        s->retainReplies = out != nullptr;
        ghostty_terminal_vt_write(s->terminal, data, len);
        s->retainReplies = false;
        auto flags = s->refresh(before);
        if (s->faulted) throw PT_FAULTED;
        if (changed) *changed = flags;
        if (out) s->drain(reply_buf, reply_cap, *out);
    });
}

pt_status __cdecl pt_surface_read_row_utf8(const pt_surface* s, uint32_t row,
    uint8_t* out_buf, size_t cap, size_t* out_len)
{
    if (!s || (!out_buf && cap) || !out_len) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (row >= s->state.rows) throw PT_INVALID_ARG;
        GhosttyPoint point{GHOSTTY_POINT_TAG_VIEWPORT, {{0, row}}};
        GhosttySelection selection{};
        check(ghostty_terminal_grid_ref(s->terminal, point, &selection.start));
        point.value.coordinate.x = s->state.cols - 1;
        check(ghostty_terminal_grid_ref(s->terminal, point, &selection.end));
        check(ghostty_formatter_set(s->formatter, GHOSTTY_FORMATTER_OPT_SELECTION, &selection));
        check(ghostty_formatter_format_buf(s->formatter, out_buf, cap, out_len));
    });
}

pt_status __cdecl pt_surface_drain_replies(pt_surface* s, uint8_t* buf, size_t cap, pt_write_result* out)
{
    if (!s || (!buf && cap) || !out) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        *out = {};
        s->drain(buf, cap, *out);
    });
}

pt_status __cdecl pt_surface_resize(pt_surface* s, uint32_t cols, uint32_t rows,
    uint32_t width, uint32_t height, pt_changed_flags* changed)
{
    if (!s || !cols || !rows || cols > UINT16_MAX || rows > UINT16_MAX || !changed ||
        width > UINT32_MAX / cols || height > UINT32_MAX / rows) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        auto before = s->state;
        check(ghostty_terminal_resize(s->terminal, uint16_t(cols), uint16_t(rows), width, height));
        s->state.cell_width_px = width;
        s->state.cell_height_px = height;
        *changed = s->refresh(before);
    });
}

pt_status __cdecl pt_surface_reset(pt_surface* s, pt_changed_flags* changed)
{
    if (!s || !changed) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        auto before = s->state;
        ghostty_terminal_reset(s->terminal);
        s->replies.clear();
        *changed = s->refresh(before);
    });
}

pt_status __cdecl pt_surface_encode_key(const pt_surface* s, const pt_key_event* key,
    uint8_t* out_buf, size_t cap, size_t* out_len)
{
    if (!s || !key || (!out_buf && cap) || !out_len || (!key->utf8 && key->utf8_len) ||
        key->unshifted_codepoint > 0x10ffff || (key->unshifted_codepoint >= 0xd800 && key->unshifted_codepoint <= 0xdfff))
        return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        GhosttyKey physical;
        switch (key->code) {
#define PT_KEY(name, code) case PT_KEY_##name: physical = GHOSTTY_KEY_##name; break;
#include "KeyCodes.inc"
#undef PT_KEY
        default: throw PT_INVALID_ARG;
        }
        GhosttyKeyAction action;
        switch (key->action) {
        case PT_PRESS: action = GHOSTTY_KEY_ACTION_PRESS; break;
        case PT_REPEAT: action = GHOSTTY_KEY_ACTION_REPEAT; break;
        case PT_RELEASE: action = GHOSTTY_KEY_ACTION_RELEASE; break;
        default: throw PT_INVALID_ARG;
        }
        GhosttyKeyEvent event{};
        check(ghostty_key_event_new(nullptr, &event));
        std::unique_ptr<GhosttyKeyEventImpl, decltype(&ghostty_key_event_free)> lifetime(event, ghostty_key_event_free);
        check(ghostty_key_event_set_key(event, physical));
        check(ghostty_key_event_set_action(event, action));
        check(ghostty_key_event_set_mods(event, modifiers(key->mods)));
        check(ghostty_key_event_set_consumed_mods(event, modifiers(key->consumed_mods)));
        check(ghostty_key_event_set_composing(event, key->composing != 0));
        check(ghostty_key_event_set_unshifted_codepoint(event, key->unshifted_codepoint));
        check(ghostty_key_event_set_utf8(event, {key->utf8, key->utf8_len}));
        check(ghostty_key_event_set_win32(event, {key->virtual_key, key->scan_code, key->extended != 0,
            key->has_unicode_char != 0, key->unicode_char}));

        // 1.1.0 clears Win32 on refresh. Opt in for capable transports only;
        // the encoder itself gives Kitty precedence while its flags are set.
        check(ghostty_key_encoder_set_from_terminal(s->encoder, s->terminal));
        bool win32 = key->allow_win32_input && s->mode(GHOSTTY_MODE_WIN32_INPUT);
        check(ghostty_key_encoder_set(s->encoder, GHOSTTY_KEY_ENCODER_OPT_WIN32_INPUT, &win32));
        check(ghostty_key_encoder_encode(s->encoder, event, out_buf, cap, out_len));
    });
}

pt_status __cdecl pt_surface_encode_paste(const pt_surface* s, const uint8_t* utf8,
    size_t len, uint8_t* out_buf, size_t cap, size_t* out_len)
{
    if (!s || (!utf8 && len) || (!out_buf && cap) || !out_len) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        // Ghostty normalizes the paste in place; the caller lends immutable bytes.
        std::string text;
        if (len) text.assign(reinterpret_cast<const char*>(utf8), len);
        check(ghostty_paste_encode(text.data(), len, s->mode(GHOSTTY_MODE_BRACKETED_PASTE), out_buf, cap, out_len));
    });
}
