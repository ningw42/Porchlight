#include "Native.h"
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
    constexpr uint32_t maxTargetDimension = 16384;

    pt_changed_flags advance(pt_state& state)
    {
        ++state.revision;
        return PT_CHANGED_STATE | (state.render_hold ? 0 : PT_CHANGED_FRAME);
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
}

struct pt_surface {
    GraphicsLifetime lifetime{GraphicsLifetime::Surface};
    CellGeometry geometry{};
    pt_viewport viewport{};
    bool focused{true};
    std::mutex renderMutex;
    GhosttyRenderState render{};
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
        ghostty_render_state_free(render);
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

    void resize(uint32_t cols, uint32_t rows, CellGeometry& next)
    {
        if (next.width > UINT32_MAX / cols || next.height > UINT32_MAX / rows) throw PT_INVALID_ARG;
        if (cols != state.cols || rows != state.rows || next.width != geometry.width || next.height != geometry.height) {
            const bool synchronized = held;
            check(ghostty_terminal_resize(terminal, uint16_t(cols), uint16_t(rows), next.width, next.height));
            // Ghostty ends synchronized output on resize. A host layout change
            // must not publish a partial frame or swallow the eventual DECRST.
            if (synchronized) {
                GhosttyTerminalModeConfig hold{GHOSTTY_MODE_SYNCHRONIZED_OUTPUT, true};
                check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_MODE, &hold));
                held = true;
            }
        }
        std::swap(geometry, next); // Release the previous formats outside the state lock.
    }

    pt_changed_flags refresh() try
    {
        pt_state next = state;
        next.render_hold = held;
        next.cell_width_px = geometry.width;
        next.cell_height_px = geometry.height;
        next.cols = get<uint16_t>(GHOSTTY_TERMINAL_DATA_COLS);
        next.rows = get<uint16_t>(GHOSTTY_TERMINAL_DATA_ROWS);
        next.cursor_col = get<uint16_t>(GHOSTTY_TERMINAL_DATA_CURSOR_X);
        next.cursor_row = get<uint16_t>(GHOSTTY_TERMINAL_DATA_CURSOR_Y);
        next.cursor_visible = get<bool>(GHOSTTY_TERMINAL_DATA_CURSOR_VISIBLE);
        next.cursor_pending_wrap = get<bool>(GHOSTTY_TERMINAL_DATA_CURSOR_PENDING_WRAP);
        next.active_screen = get<GhosttyTerminalScreen>(GHOSTTY_TERMINAL_DATA_ACTIVE_SCREEN) ==
            GHOSTTY_TERMINAL_SCREEN_ALTERNATE ? uint8_t(PT_ALTERNATE) : uint8_t(PT_PRIMARY);
        next.kitty_keyboard_flags = get<uint8_t>(GHOSTTY_TERMINAL_DATA_KITTY_KEYBOARD_FLAGS);
        next.input_modes = 0;
        if (mode(GHOSTTY_MODE_CURSOR_KEYS)) next.input_modes |= PT_DECCKM;
        if (mode(GHOSTTY_MODE_KEYPAD_KEYS)) next.input_modes |= PT_DECKPAM;
        if (mode(GHOSTTY_MODE_BRACKETED_PASTE)) next.input_modes |= PT_BRACKETED_PASTE;
        if (mode(GHOSTTY_MODE_FOCUS_EVENT)) next.input_modes |= PT_FOCUS_REPORTING;
        if (get<bool>(GHOSTTY_TERMINAL_DATA_MOUSE_TRACKING)) next.input_modes |= PT_MOUSE_TRACKING;
        if (mode(GHOSTTY_MODE_WIN32_INPUT)) next.input_modes |= PT_WIN32_INPUT;
        auto scrollbar = get<GhosttyTerminalScrollbar>(GHOSTTY_TERMINAL_DATA_SCROLLBAR);
        next.total_rows = scrollbar.total;
        next.scroll_offset = scrollbar.offset;
        auto changed = advance(next);
        if (state.cell_width_px != next.cell_width_px || state.cell_height_px != next.cell_height_px)
            changed |= PT_CHANGED_CELL_SIZE;
        if (state.cursor_col != next.cursor_col || state.cursor_row != next.cursor_row ||
            state.cursor_visible != next.cursor_visible || state.cursor_pending_wrap != next.cursor_pending_wrap)
            changed |= PT_CHANGED_CURSOR;
        if (state.cols != next.cols || state.rows != next.rows) changed |= PT_CHANGED_GRID_SIZE;
        if (state.total_rows != next.total_rows || state.scroll_offset != next.scroll_offset)
            changed |= PT_CHANGED_SCROLLBAR;
        if (state.input_modes != next.input_modes || state.kitty_keyboard_flags != next.kitty_keyboard_flags ||
            state.active_screen != next.active_screen || state.render_hold != next.render_hold)
            changed |= PT_CHANGED_MODES;
        state = next;
        return changed;
    } catch (...) {
        // A failed snapshot must never make consumed VT look retryable.
        faulted = true;
        throw PT_FAULTED;
    }
};

uint32_t __cdecl pt_abi_version() { return 2; }

const char* __cdecl pt_result_string(pt_status status)
{
    switch (status) {
    case PT_OK: return "Success";
    case PT_INVALID_ARG: return "Invalid argument";
    case PT_OUT_OF_MEMORY: return "Out of memory";
    case PT_BUFFER_TOO_SMALL: return "Buffer too small";
    case PT_FAULTED: return "Terminal surface faulted";
    case PT_DEVICE_LOST: return "Graphics device lost";
    case PT_RENDER_FAILED: return "Rendering failed";
    default: return "Internal terminal error";
    }
}

pt_status __cdecl pt_surface_create(const pt_config* config, pt_surface** out)
{
    if (!out) return PT_INVALID_ARG;
    *out = nullptr;
    auto cols = config && config->cols ? config->cols : 80;
    auto rows = config && config->rows ? config->rows : 30;
    if (cols > UINT16_MAX || rows > UINT16_MAX || (config && config->default_cursor_style > PT_CURSOR_BLOCK_HOLLOW))
        return PT_INVALID_ARG;
    return boundary([&] {
        auto s = std::make_unique<pt_surface>();
        check(ghostty_terminal_new(nullptr, &s->terminal, uint16_t(cols), uint16_t(rows)));
        GhosttyColorRgb palette[256];
        ghostty_color_palette_default(palette);
        GhosttyColorRgb background{12, 12, 12}, foreground{204, 204, 204}, cursor{255, 255, 255};
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_COLOR_PALETTE, palette));
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_COLOR_BACKGROUND, &background));
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_COLOR_FOREGROUND, &foreground));
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_COLOR_CURSOR, &cursor));
        constexpr GhosttyCursorStyle styles[]{GHOSTTY_CURSOR_STYLE_BLOCK, GHOSTTY_CURSOR_STYLE_BAR,
            GHOSTTY_CURSOR_STYLE_UNDERLINE, GHOSTTY_CURSOR_STYLE_BLOCK_HOLLOW};
        auto style = styles[config ? config->default_cursor_style : 0];
        check(ghostty_terminal_set(s->terminal, GHOSTTY_TERMINAL_OPT_DEFAULT_CURSOR_STYLE, &style));
        ghostty_terminal_reset(s->terminal);
        s->geometry = measure(1, 1);
        check(ghostty_terminal_resize(s->terminal, uint16_t(cols), uint16_t(rows), s->geometry.width, s->geometry.height));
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
        check(ghostty_render_state_new(nullptr, &s->render));
        s->refresh();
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
        s->retainReplies = out != nullptr;
        ghostty_terminal_vt_write(s->terminal, data, len);
        s->retainReplies = false;
        auto flags = s->refresh();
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
        s->drain(buf, cap, *out);
    });
}

pt_status __cdecl pt_surface_resize(pt_surface* s, uint32_t cols, uint32_t rows,
    uint32_t width, uint32_t height, pt_changed_flags* changed)
{
    if (!s || !cols || !rows || cols > UINT16_MAX || rows > UINT16_MAX || !changed) return PT_INVALID_ARG;
    return boundary([&] {
        const bool preserve = !width && !height;
        for (;;) {
            if (preserve) {
                std::lock_guard lock(s->mutex);
                height = s->geometry.height;
            }
            // Preserve the cell box, not the old viewport DPI. DirectWrite
            // needs its height for centering, but must not block VT ingestion.
            auto geometry = measure(1, 1, std::min(height, maxTargetDimension));
            std::lock_guard lock(s->mutex);
            if (s->faulted) throw PT_FAULTED;
            if (preserve && height != s->geometry.height) continue; // Concurrent layout change.
            geometry.width = preserve ? s->geometry.width : width;
            geometry.height = height;
            s->resize(cols, rows, geometry);
            s->viewport = {};
            *changed = s->refresh();
            return;
        }
    });
}

pt_status __cdecl pt_surface_set_viewport(pt_surface* s, const pt_viewport* vp, pt_changed_flags* changed)
{
    if (!s || !vp || !vp->width_px || vp->width_px > maxTargetDimension || !vp->height_px || vp->height_px > maxTargetDimension ||
        !(vp->scale_x > 0 && vp->scale_x <= 16 && vp->scale_y > 0 && vp->scale_y <= 16)) return PT_INVALID_ARG;
    return boundary([&] {
        auto geometry = measure(vp->scale_x, vp->scale_y);
        auto cols = std::max(1u, vp->width_px / geometry.width);
        auto rows = std::max(1u, vp->height_px / geometry.height);
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        if (changed) *changed = 0;
        auto& old = s->viewport;
        if (old.width_px == vp->width_px && old.height_px == vp->height_px &&
            old.scale_x == vp->scale_x && old.scale_y == vp->scale_y) return;
        s->resize(cols, rows, geometry);
        s->viewport = *vp;
        auto flags = s->refresh();
        if (changed) *changed = flags;
    });
}

pt_status __cdecl pt_surface_set_focused(pt_surface* s, uint8_t focused, pt_changed_flags* changed)
{
    if (!s || focused > 1) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        if (changed) *changed = 0;
        if (s->focused == bool(focused)) return;
        s->focused = focused != 0;
        auto flags = advance(s->state);
        if (changed) *changed = flags | PT_CHANGED_CURSOR;
    });
}

RenderSnapshot::RenderSnapshot(pt_surface* s, uint32_t kind, FrameStamp displayed, pt_frame& frame) : rendering(s->renderMutex)
{
    {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        frame.state = s->state;
        frame.viewport = s->viewport;
        if (!frame.viewport.width_px) {
            if (kind == PT_TARGET_COMPOSITION) throw PT_INVALID_ARG;
            if (!s->geometry.width || !s->geometry.height || s->geometry.width > maxTargetDimension / s->state.cols ||
                s->geometry.height > maxTargetDimension / s->state.rows) throw PT_INVALID_ARG;
            frame.viewport = {s->geometry.width * s->state.cols, s->geometry.height * s->state.rows, 1, 1};
        }
        if (s->held) {
            frame.outcome = PT_FRAME_HELD;
            return;
        }
        // Layout and focus changes both advance revision.
        stamp = {s->lifetime.identity, s->state.revision};
        if (stamp == displayed) return;
        geometry = s->geometry;
        focused = s->focused;
        render = s->render;
        check(ghostty_render_state_begin_update(render, s->terminal));
    }
    check(ghostty_render_state_end_update(render));
}

pt_status __cdecl pt_surface_reset(pt_surface* s, pt_changed_flags* changed)
{
    if (!s || !changed) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        ghostty_terminal_reset(s->terminal);
        s->replies.clear();
        *changed = s->refresh();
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
