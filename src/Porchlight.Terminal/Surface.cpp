#include "Snapshot.h"
#include "Pointer.h"
#include "Preedit.h"
#include "Images.h"
extern "C" {
#include <ghostty/vt/focus.h>
#include <ghostty/vt/key.h>
#include <ghostty/vt/paste.h>
}
#include <algorithm>
#include <cmath>
#include <deque>
#include <exception>
#include <memory>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

namespace {
    constexpr uint32_t maxTargetDimension = 16384;

    struct Appearance {
        FontSpec font;
        GhosttyColorRgb palette[256];
        GhosttyColorRgb background{12, 12, 12}, foreground{204, 204, 204}, cursor{255, 255, 255};
        GhosttyColorRgb selection{38, 79, 120};
        GhosttyCursorStyle cursorStyle{GHOSTTY_CURSOR_STYLE_BLOCK};
        size_t scrollback{10000};

        explicit Appearance(const pt_appearance* a)
        {
            ghostty_color_palette_default(palette);
            if (!a) return;
            if (!(a->font_size_dip >= 0 && a->font_size_dip <= 256) || a->font_weight > 1000 ||
                a->_reserved0 || a->_reserved1 || a->_reserved2 || a->_reserved3 || a->custom_selection > 1 ||
                a->default_cursor_style > PT_CURSOR_BLOCK_HOLLOW || a->custom_colors > 1 || a->disable_scrollback > 1 ||
                (a->palette_count != 0 && a->palette_count != 16 && a->palette_count != 256) ||
                (a->palette != nullptr) != (a->palette_count != 0)) throw PT_INVALID_ARG;
            if (a->font_size_dip) font.sizeDip = a->font_size_dip;
            if (a->font_weight) font.weight = a->font_weight;
            if (a->font_family_utf8 && a->font_family_len) {
                if (a->font_family_len > INT_MAX) throw PT_INVALID_ARG;
                font.family.resize(a->font_family_len);
                auto length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
                    reinterpret_cast<const char*>(a->font_family_utf8), int(a->font_family_len),
                    font.family.data(), int(font.family.size()));
                if (!length) throw PT_INVALID_ARG;
                font.family.resize(length);
                if (font.family.find(L'\0') != std::wstring::npos) throw PT_INVALID_ARG;
            }
            constexpr GhosttyCursorStyle styles[]{GHOSTTY_CURSOR_STYLE_BLOCK, GHOSTTY_CURSOR_STYLE_BAR,
                GHOSTTY_CURSOR_STYLE_UNDERLINE, GHOSTTY_CURSOR_STYLE_BLOCK_HOLLOW};
            cursorStyle = styles[a->default_cursor_style];
            auto rgb = [](pt_rgb value) { return GhosttyColorRgb{value.r, value.g, value.b}; };
            if (a->custom_selection) selection = rgb(a->selection);
            if (a->custom_colors) {
                foreground = rgb(a->foreground);
                background = rgb(a->background);
                cursor = rgb(a->cursor);
            }
            for (size_t i = 0; i < a->palette_count; ++i) palette[i] = rgb(a->palette[i]);
            if (a->scrollback_rows) scrollback = a->scrollback_rows;
            if (a->disable_scrollback) scrollback = 0;
        }

        void applyColorsAndCursor(GhosttyTerminal terminal) const
        {
            check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_COLOR_PALETTE, palette));
            check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_COLOR_BACKGROUND, &background));
            check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_COLOR_FOREGROUND, &foreground));
            check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_COLOR_CURSOR, &cursor));
            check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_DEFAULT_CURSOR_STYLE, &cursorStyle));
        }

        void applyScrollback(GhosttyTerminal terminal) const
        {
            // The default 10,000-byte cap would prune history before the line limit.
            size_t bytes = scrollback ? SIZE_MAX : 0;
            check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_SCROLLBACK_MAX_BYTES, &bytes));
            check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_SCROLLBACK_MAX_LINES, &scrollback));
        }
    };

    void enableAutoRepeatByDefault(GhosttyTerminal terminal)
    {
        // Ghostty 1.1.0 defaults DECARM off. Accept OS repeats until disabled by the application.
        GhosttyTerminalModeConfig repeat{GHOSTTY_MODE_AUTOREPEAT, true};
        check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_MODE_DEFAULT, &repeat));
    }

    auto newTerminal(const pt_config* config)
    {
        auto cols = config && config->cols ? config->cols : 80;
        auto rows = config && config->rows ? config->rows : 30;
        if (cols > UINT16_MAX || rows > UINT16_MAX) throw PT_INVALID_ARG;
        GhosttyTerminal terminal{};
        check(ghostty_terminal_new(nullptr, &terminal, uint16_t(cols), uint16_t(rows)));
        std::unique_ptr<GhosttyTerminalImpl, decltype(&ghostty_terminal_free)> owner(terminal, ghostty_terminal_free);
        enableAutoRepeatByDefault(terminal);
        images::configure(terminal);
        return owner;
    }

    bool scrollsOnInput(const pt_key_event& key)
    {
        if (key.action == PT_RELEASE) return false;
        switch (key.code) {
        case PT_KEY_SHIFT_LEFT: case PT_KEY_SHIFT_RIGHT:
        case PT_KEY_CONTROL_LEFT: case PT_KEY_CONTROL_RIGHT:
        case PT_KEY_ALT_LEFT: case PT_KEY_ALT_RIGHT:
        case PT_KEY_META_LEFT: case PT_KEY_META_RIGHT:
        case PT_KEY_CAPS_LOCK: case PT_KEY_NUM_LOCK: case PT_KEY_SCROLL_LOCK:
        case PT_KEY_FN: case PT_KEY_FN_LOCK: case PT_KEY_KANA_MODE:
        case PT_KEY_CONVERT: case PT_KEY_NON_CONVERT:
            return false;
        default:
            return true;
        }
    }
}

// Both key and pointer events pass checked modifier masks directly to Ghostty.
static_assert(PT_SHIFT == GHOSTTY_MODS_SHIFT && PT_CTRL == GHOSTTY_MODS_CTRL &&
              PT_ALT == GHOSTTY_MODS_ALT && PT_SUPER == GHOSTTY_MODS_SUPER &&
              PT_CAPS_LOCK == GHOSTTY_MODS_CAPS_LOCK && PT_NUM_LOCK == GHOSTTY_MODS_NUM_LOCK &&
              PT_RIGHT_SHIFT == GHOSTTY_MODS_SHIFT_SIDE && PT_RIGHT_CTRL == GHOSTTY_MODS_CTRL_SIDE &&
              PT_RIGHT_ALT == GHOSTTY_MODS_ALT_SIDE && PT_RIGHT_SUPER == GHOSTTY_MODS_SUPER_SIDE);

enum class KeyProtocol { Legacy, Win32, ModifyOtherKeys, Kitty };

struct TerminalReader {
    GhosttyTerminal terminal;
    GhosttyFormatter formatter;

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

    KeyProtocol keyProtocol(bool allowWin32) const
    {
        if (get<uint8_t>(GHOSTTY_TERMINAL_DATA_KITTY_KEYBOARD_FLAGS)) return KeyProtocol::Kitty;
        if (get<bool>(GHOSTTY_TERMINAL_DATA_MODIFY_OTHER_KEYS_STATE_2)) return KeyProtocol::ModifyOtherKeys;
        if (allowWin32 && mode(GHOSTTY_MODE_WIN32_INPUT)) return KeyProtocol::Win32;
        return KeyProtocol::Legacy;
    }

    uint8_t activeScreen() const
    {
        return get<GhosttyTerminalScreen>(GHOSTTY_TERMINAL_DATA_ACTIVE_SCREEN) ==
            GHOSTTY_TERMINAL_SCREEN_ALTERNATE ? uint8_t(PT_ALTERNATE) : uint8_t(PT_PRIMARY);
    }

    void readScrollbar(pt_state& next) const
    {
        auto scrollbar = get<GhosttyTerminalScrollbar>(GHOSTTY_TERMINAL_DATA_SCROLLBAR);
        next.viewport_active = get<bool>(GHOSTTY_TERMINAL_DATA_VIEWPORT_ACTIVE);
        next.visible_rows = scrollbar.len;
        next.total_rows = scrollbar.total;
        next.scroll_offset = scrollbar.offset;
    }

    void readState(pt_state& next) const
    {
        readScrollbar(next);
        next.cols = get<uint16_t>(GHOSTTY_TERMINAL_DATA_COLS);
        next.rows = get<uint16_t>(GHOSTTY_TERMINAL_DATA_ROWS);
        next.cursor_col = get<uint16_t>(GHOSTTY_TERMINAL_DATA_CURSOR_X);
        next.cursor_row = get<uint16_t>(GHOSTTY_TERMINAL_DATA_CURSOR_Y);
        next.cursor_visible = get<bool>(GHOSTTY_TERMINAL_DATA_CURSOR_VISIBLE);
        next.cursor_pending_wrap = get<bool>(GHOSTTY_TERMINAL_DATA_CURSOR_PENDING_WRAP);
        next.active_screen = activeScreen();
        next.kitty_keyboard_flags = get<uint8_t>(GHOSTTY_TERMINAL_DATA_KITTY_KEYBOARD_FLAGS);
        next.input_modes = 0;
        if (mode(GHOSTTY_MODE_CURSOR_KEYS)) next.input_modes |= PT_DECCKM;
        if (mode(GHOSTTY_MODE_KEYPAD_KEYS)) next.input_modes |= PT_DECKPAM;
        if (mode(GHOSTTY_MODE_BRACKETED_PASTE)) next.input_modes |= PT_BRACKETED_PASTE;
        if (mode(GHOSTTY_MODE_FOCUS_EVENT)) next.input_modes |= PT_FOCUS_REPORTING;
        if (get<bool>(GHOSTTY_TERMINAL_DATA_MOUSE_TRACKING)) next.input_modes |= PT_MOUSE_TRACKING;
        if (mode(GHOSTTY_MODE_WIN32_INPUT)) next.input_modes |= PT_WIN32_INPUT;
        if (get<bool>(GHOSTTY_TERMINAL_DATA_MODIFY_OTHER_KEYS_STATE_2)) next.input_modes |= PT_MODIFY_OTHER_KEYS_2;
        if (mode(GHOSTTY_MODE_AUTOREPEAT)) next.input_modes |= PT_AUTOREPEAT;
    }

    void selectRow(uint32_t row, uint16_t cols) const
    {
        GhosttyPoint point{GHOSTTY_POINT_TAG_VIEWPORT, {{0, row}}};
        GhosttySelection selection{};
        check(ghostty_terminal_grid_ref(terminal, point, &selection.start));
        point.value.coordinate.x = cols - 1;
        check(ghostty_terminal_grid_ref(terminal, point, &selection.end));
        check(ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_SELECTION, &selection));
    }
};

struct Checkpoint {
    CellGeometry geometry{};
    pt_viewport viewport{};
    GhosttyColorRgb selectionColor{};
    HRESULT measurementFailure{};
    std::vector<std::string> rows;
    GhosttyRenderState render{};
    ImageFrame images;
    std::exception_ptr captureFailure;
    bool clustering{};

    ~Checkpoint() { ghostty_render_state_free(render); }

    void capture(TerminalReader reader, const pt_state& state, SharedPixelBank& memo)
    {
        rows.resize(state.rows);
        for (uint32_t i = 0; i < state.rows; ++i) {
            auto& row = rows[i];
            size_t length;
            reader.selectRow(i, state.cols);
            auto result = ghostty_formatter_format_buf(reader.formatter, nullptr, 0, &length);
            if (result != GHOSTTY_OUT_OF_SPACE) check(result);
            if (!length) continue;
            row.resize(length);
            check(ghostty_formatter_format_buf(reader.formatter, reinterpret_cast<uint8_t*>(row.data()), length, &length));
        }
        try {
            check(ghostty_render_state_new(nullptr, &render));
            clustering = reader.mode(GHOSTTY_MODE_GRAPHEME_CLUSTER);
            images = captureFrame(render, reader.terminal, geometry, memo);
        } catch (...) {
            // A failed inspection frame must not abort a valid decode.
            captureFailure = std::current_exception();
        }
    }
};

struct ProgramWrite {
    uint32_t disposition{PT_REQUEST_ABSENT};
    std::string text;
    pt_changed_flags wakeup{};

    void discard() noexcept
    {
        disposition = PT_REQUEST_ABSENT;
        text.clear();
        wakeup = 0;
    }

    void stage(const GhosttyClipboardWrite& write)
    {
        if (write.location != GHOSTTY_CLIPBOARD_LOCATION_STANDARD) return;
        if (!write.contents_len) {
            text.clear();
            disposition = PT_REQUEST_CLEAR;
        } else {
            if (write.contents_len != 1) return;
            const auto& [mime, data] = write.contents[0];
            if (std::string_view(reinterpret_cast<const char*>(mime.ptr), mime.len) != "text/plain" ||
                data.len > 1024 * 1024) return;
            const auto bytes = reinterpret_cast<const char*>(data.ptr);
            if (data.len && (memchr(bytes, 0, data.len) ||
                !MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, bytes, int(data.len), nullptr, 0))) return;
            text.assign(data.len ? bytes : "", data.len);
            disposition = PT_REQUEST_TEXT;
        }
        wakeup = PT_CHANGED_CLIPBOARD_WRITE;
    }

    void take(uint8_t* buffer, size_t cap, size_t* length, uint32_t* value)
    {
        if (disposition == PT_REQUEST_ABSENT) return;
        *length = text.size();
        if (!buffer || cap < *length) throw PT_BUFFER_TOO_SMALL;
        memcpy(buffer, text.data(), *length);
        *value = disposition;
        discard();
    }
};

struct pt_surface {
    GraphicsLifetime lifetime{GraphicsLifetime::Surface};
    Appearance appearance;
    explicit pt_surface(const pt_appearance* initial) : appearance(initial) {}

    CellGeometry geometry{};
    HRESULT measurementFailure{};
    pt_viewport viewport{};
    uint64_t layoutGeneration{};
    bool focused{};
    std::mutex renderMutex;
    GhosttyRenderState render{};
    SharedPixelBank pixels;
    mutable std::mutex mutex;
    std::mutex writer;
    std::shared_ptr<SnapshotRestore> restore;
    std::shared_ptr<const Checkpoint> checkpoint;
    GhosttyTerminal terminal{};
    pt_state state{.mapping_epoch = 1};

    GhosttyFormatter formatter{};
    GhosttyKeyEncoder encoder{};
    std::deque<uint8_t> replies;
    bool held{};
    bool retainReplies{};
    bool faulted{};
    bool endedBeforeCommit{};
    PointerInteraction pointer;
    bool mappingReset{};
    uint64_t resetEpoch{}, preeditRevision{};
    std::shared_ptr<const Preedit> preedit;

    void retirePreedit() noexcept
    {
        preedit.reset();
        preeditRevision = 0;
    }

    void resetInput() noexcept
    {
        retirePreedit();
        ++resetEpoch;
    }

    void fault() noexcept
    {
        retirePreedit();
        faulted = true;
    }

    auto keyEvent(KeyProtocol protocol) const
    {
        // Refresh legacy options and enable only the winning protocol. ConPTY
        // keeps 9001 set even when a program requests an enhanced VT protocol.
        check(ghostty_key_encoder_set_from_terminal(encoder, terminal));
        const bool mok2 = protocol == KeyProtocol::ModifyOtherKeys;
        const bool win32 = protocol == KeyProtocol::Win32;
        check(ghostty_key_encoder_set(encoder, GHOSTTY_KEY_ENCODER_OPT_MODIFY_OTHER_KEYS_STATE_2, &mok2));
        check(ghostty_key_encoder_set(encoder, GHOSTTY_KEY_ENCODER_OPT_WIN32_INPUT, &win32));
        GhosttyKeyEvent event{};
        check(ghostty_key_event_new(nullptr, &event));
        return std::unique_ptr<GhosttyKeyEventImpl, decltype(&ghostty_key_event_free)>(event, ghostty_key_event_free);
    }

    bool allowOsc52{};
    bool needFreshEscape{true};
    std::string_view oscPrefix;
    bool osc52Armed{};
    ProgramWrite programWrite;

    void disarmOsc52()
    {
        oscPrefix = {};
        if (!osc52Armed) return;
        check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_CLIPBOARD_WRITE, nullptr));
        osc52Armed = false;
    }

    void revokeProgramWrites()
    {
        needFreshEscape = true;
        programWrite.discard();
        disarmOsc52();
    }

    // Ghostty invokes these effects synchronously under the caller's lock.
    static void clipboardWrite(GhosttyTerminal, void* data, const GhosttyClipboardWrite* write) noexcept
    {
        // OSC 52 discards the reply. Staging is not a successful OS operation.
        GhosttyClipboardWriteReply reply{sizeof reply, GHOSTTY_CLIPBOARD_WRITE_RESULT_DENIED};
        try {
            auto& s = *static_cast<pt_surface*>(data);
            if (s.osc52Armed && !s.faulted) s.programWrite.stage(*write);
        } catch (...) {
            reply.result = GHOSTTY_CLIPBOARD_WRITE_RESULT_IO_ERROR;
        }
        write->reply(write, &reply);
    }

    static void writePty(GhosttyTerminal, void* data, const uint8_t* bytes, size_t len) noexcept
    {
        auto& s = *static_cast<pt_surface*>(data);
        if (!s.retainReplies || s.faulted || !len) return;
        if (len > 65536 - s.replies.size()) {
            s.fault();
            return;
        }
        try {
            s.replies.insert(s.replies.end(), bytes, bytes + len);
        } catch (...) {
            s.fault();
        }
    }

    static bool reportSize(GhosttyTerminal terminal, void* data, GhosttySizeReportSize* size) noexcept
    {
        // The first live query can share a write with FINISH, before the
        // adopted grid has replaced the last published checkpoint.
        const auto& cell = static_cast<pt_surface*>(data)->geometry;
        if (!cell.width || !cell.height) return false;
        size->cell_width = cell.width;
        size->cell_height = cell.height;
        return ghostty_terminal_get(terminal, GHOSTTY_TERMINAL_DATA_ROWS, &size->rows) == GHOSTTY_SUCCESS &&
            ghostty_terminal_get(terminal, GHOSTTY_TERMINAL_DATA_COLS, &size->columns) == GHOSTTY_SUCCESS;
    }

    static void renderHold(GhosttyTerminal, void* data, bool held) noexcept
    {
        static_cast<pt_surface*>(data)->held = held;
    }

    static void fullReset(GhosttyTerminal, void* data) noexcept
    {
        auto& s = *static_cast<pt_surface*>(data);
        s.programWrite.discard();
        s.pointer.discardLink();
        s.mappingReset = true;
        s.resetInput();
    }

    void installHostOptions(GhosttyTerminal dest, GhosttyFormatter& format)
    {
        appearance.applyColorsAndCursor(dest);
        appearance.applyScrollback(dest);
        check(ghostty_formatter_terminal_new(nullptr, &format, dest));
        check(ghostty_terminal_set(dest, GHOSTTY_TERMINAL_OPT_USERDATA, this));
        check(ghostty_terminal_set(dest, GHOSTTY_TERMINAL_OPT_RENDER_HOLD, reinterpret_cast<const void*>(&renderHold)));
    }

    bool eligible() const
    {
        return state.phase == PT_PHASE_LIVE || (state.phase == PT_PHASE_ENDED && !endedBeforeCommit);
    }

    bool acceptsVt() const { return state.phase == PT_PHASE_LIVE || state.phase == PT_PHASE_PRIMING_VT; }

    bool acceptsInput() const { return state.phase == PT_PHASE_LIVE; }

    bool canUpdateTerminal() const
    {
        return state.phase != PT_PHASE_READING_SNAPSHOT && state.phase != PT_PHASE_READY && state.phase != PT_PHASE_CANCELLED;
    }

    pt_changed_flags revisionFlags() const
    {
        return PT_CHANGED_STATE | (eligible() && !state.render_hold ? PT_CHANGED_FRAME : 0);
    }

    pt_changed_flags advance()
    {
        ++state.revision;
        return revisionFlags();
    }

    void transition(uint32_t phase, pt_changed_flags* changed)
    {
        if (phase != PT_PHASE_LIVE) {
            retirePreedit();
            revokeProgramWrites();
        }
        state.phase = phase;
        if (!eligible()) pointer.cancel(terminal);
        else if (phase == PT_PHASE_ENDED) pointer.cancelApplication();
        auto flags = advance() | PT_CHANGED_STREAM;
        if (changed) *changed = flags;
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
        if (restore) restore->end(SnapshotRestore::End::Cancel);
        ghostty_render_state_free(render);
        ghostty_key_encoder_free(encoder);
        pointer.destroy(terminal);
        ghostty_formatter_free(formatter);
        ghostty_terminal_free(terminal);
    }

    TerminalReader reader() const { return {terminal, formatter}; }

    static void validateGrid(uint32_t cols, uint32_t rows, const CellGeometry& cell)
    {
        if (cell.width > UINT32_MAX / cols || cell.height > UINT32_MAX / rows) throw PT_INVALID_ARG;
    }

    void resizeTerminal(TerminalReader dest, uint32_t cols, uint32_t rows, const CellGeometry& next)
    {
        const bool synchronized = dest.mode(GHOSTTY_MODE_SYNCHRONIZED_OUTPUT);
        check(ghostty_terminal_resize(dest.terminal, uint16_t(cols), uint16_t(rows), next.width, next.height));
        // Ghostty ends synchronized output on resize. A host layout change
        // must not publish a partial frame or swallow the eventual DECRST.
        if (synchronized) {
            GhosttyTerminalModeConfig hold{GHOSTTY_MODE_SYNCHRONIZED_OUTPUT, true};
            check(ghostty_terminal_set(dest.terminal, GHOSTTY_TERMINAL_OPT_MODE, &hold));
        }
        held = synchronized;
    }

    static void fitViewport(const pt_viewport& vp, const CellGeometry& cell, uint32_t& cols, uint32_t& rows)
    {
        if (!vp.width_px) return;
        cols = std::max(1u, vp.width_px / cell.width);
        rows = std::max(1u, vp.height_px / cell.height);
    }

    void configureGridAndReplies()
    {
        if (geometry.fonts) {
            uint32_t cols = reader().get<uint16_t>(GHOSTTY_TERMINAL_DATA_COLS);
            uint32_t rows = reader().get<uint16_t>(GHOSTTY_TERMINAL_DATA_ROWS);
            fitViewport(viewport, geometry, cols, rows);
            resizeTerminal(reader(), cols, rows, geometry);
        } else {
            held = reader().mode(GHOSTTY_MODE_SYNCHRONIZED_OUTPUT);
        }
        check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_RESET, reinterpret_cast<const void*>(&fullReset)));
        check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_SIZE, reinterpret_cast<const void*>(&reportSize)));
        // Mode 2048 may report a resize. Only live VT may produce replies.
        check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_WRITE_PTY, reinterpret_cast<const void*>(&writePty)));
    }

    void matchOsc52(uint8_t byte)
    {
        // The only alternatives are 52;c; and 52;; (omit the c).
        if (oscPrefix == "c;" && byte == ';') oscPrefix.remove_prefix(1);
        if (byte != oscPrefix.front()) {
            oscPrefix = {};
            return;
        }
        oscPrefix.remove_prefix(1);
        if (!oscPrefix.empty()) return;
        check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_CLIPBOARD_WRITE,
            reinterpret_cast<const void*>(&clipboardWrite)));
        osc52Armed = true;
    }

    void writeSegment(std::span<const uint8_t> bytes)
    {
        const bool eligible = allowOsc52 && focused && acceptsInput();
        constexpr auto boundaries = GHOSTTY_TERMINAL_BOUNDARY_OSC_START | GHOSTTY_TERMINAL_BOUNDARY_OSC_END;
        GhosttyTerminalWriteStop stop{sizeof stop};
        while (!bytes.empty()) {
            // Once normalized, Ghostty cannot distinguish OSC 52 from 1337 or 5522.
            // Only step the undecided raw prefix; arm before even an immediate BEL.
            const bool resuming = eligible && needFreshEscape;
            auto status = ghostty_terminal_vt_write_until(terminal, bytes.data(), oscPrefix.empty() ? bytes.size() : 1,
                boundaries | (resuming ? GHOSTTY_TERMINAL_BOUNDARY_GROUND : 0), &stop);
            if (status != GHOSTTY_NO_VALUE) check(status);
            // OSC_START reports ']' or C1, not the ESC that put the parser in
            // escape state. Trust only ground (possibly zero bytes) or a new ESC.
            if (resuming && ((stop.reached & GHOSTTY_TERMINAL_BOUNDARY_GROUND) ||
                memchr(bytes.data(), '\x1b', stop.consumed))) needFreshEscape = false;
            if (stop.reached & GHOSTTY_TERMINAL_BOUNDARY_OSC_START) {
                // Observe a replacement before a later OSC in this same write can restore the pressed URI.
                pointer.observeLinkPress(terminal, state);
                if (eligible && !needFreshEscape && !faulted) oscPrefix = "52;c;";
            } else if (stop.reached & GHOSTTY_TERMINAL_BOUNDARY_OSC_END) {
                // CAN/SUB cancel only this OSC. Stream cancellation revokes pending writes.
                disarmOsc52();
            } else if (!oscPrefix.empty()) {
                matchOsc52(bytes.front());
            }
            bytes = bytes.subspan(stop.consumed);
        }
    }

    void writeVt(std::span<const uint8_t> bytes) try
    {
        mappingReset = false;
        // There is no screen-switch callback in 1.1.0. Sample before another
        // DEC private mode can switch back in the same write. Ghostty alone
        // interprets the bytes, including split sequences and literal '?'.
        while (!mappingReset) {
            auto marker = std::ranges::find(bytes, '?');
            if (marker == bytes.end()) break;
            auto count = size_t(marker - bytes.begin()) + 1;
            writeSegment(bytes.first(count));
            bytes = bytes.subspan(count);
            if (reader().activeScreen() != state.active_screen) mappingReset = true;
            pointer.observe(terminal);
        }
        writeSegment(bytes);
        if (faulted) revokeProgramWrites();
        pointer.observe(terminal);
    } catch (...) {
        // An observation failure must not allow replay of a consumed prefix.
        fault();
        revokeProgramWrites();
        throw PT_FAULTED;
    }

    void adopt(DecodedSnapshot& snapshot) try
    {
        // The worker has exited and released the decoder. Retire the old
        // handles with the snapshot, after the writer releases the state lock.
        pointer.cancel(terminal);
        pointer.discardRequests();
        revokeProgramWrites();
        retirePreedit();
        std::swap(terminal, snapshot.terminal);
        std::swap(formatter, snapshot.formatter);
        pixels = std::move(snapshot.pixels);
        // MODE_DEFAULT also changes the current mode. Keep the snapshot's DECARM
        // until reset, even if the source terminal uses a different default.
        GhosttyTerminalModeConfig repeat{GHOSTTY_MODE_AUTOREPEAT, reader().mode(GHOSTTY_MODE_AUTOREPEAT)};
        enableAutoRepeatByDefault(terminal);
        check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_MODE, &repeat));
        appearance.applyColorsAndCursor(terminal);
        configureGridAndReplies();
        appearance.applyScrollback(terminal);
        ++layoutGeneration;
        state.phase = PT_PHASE_LIVE;
        state.snapshot_bytes = snapshot.offset;
    } catch (...) {
        fault();
        throw PT_FAULTED;
    }

    void commitGeometry(CellGeometry& next)
    {
        measurementFailure = S_OK;
        ++layoutGeneration;
        std::swap(geometry, next); // Release the previous fonts outside the state lock.
    }

    void resize(uint32_t cols, uint32_t rows, CellGeometry& next)
    {
        if (cols != state.cols || rows != state.rows || next.width != geometry.width || next.height != geometry.height)
            resizeTerminal(reader(), cols, rows, next);
        commitGeometry(next);
    }

    bool tryMeasure(std::unique_lock<std::mutex>& lock, FontRequest request, CellGeometry& next)
    {
        auto generation = layoutGeneration;
        lock.unlock();
        next = measure(std::move(request));
        lock.lock();
        if (faulted) throw PT_FAULTED;
        return generation == layoutGeneration; // Retry if another layout committed during measurement.
    }

    pt_changed_flags layout(const pt_viewport* bounds, Appearance* replacement)
    {
        for (;;) {
            CellGeometry next;
            std::unique_lock lock(mutex);
            if (faulted) throw PT_FAULTED;
            const auto vp = bounds ? *bounds : viewport;
            if (bounds && state.measured && viewport.width_px == vp.width_px && viewport.height_px == vp.height_px &&
                viewport.scale_x == vp.scale_x && viewport.scale_y == vp.scale_y) return 0;
            const auto& requested = replacement ? replacement->font : appearance.font;
            uint32_t cols = state.cols, rows = state.rows;
            const bool remap = bounds || requested != appearance.font;
            if (!state.measured || remap) {
                FontRequest request{requested, vp.width_px ? vp.scale_x : 1, vp.width_px ? vp.scale_y : 1};
                if (!tryMeasure(lock, std::move(request), next)) continue;
                fitViewport(vp, next, cols, rows);
                validateGrid(cols, rows, next);
            }
            if (!canUpdateTerminal()) {
                // Ghostty validates history against the encoded grid. Retain the
                // latest host intent, not a resize of either terminal, until FINISH.
                if (next.fonts) commitGeometry(next);
                if (replacement) appearance = std::move(*replacement);
                viewport = vp;
                auto before = state;
                publish(state, remap);
                return changes(before);
            }
            // Let reflow retain newly wrapped rows, but never evict history before
            // a successful resize: a larger grid may bring those rows back into view.
            const bool raising = replacement && replacement->scrollback > appearance.scrollback;
            try {
                if (raising) replacement->applyScrollback(terminal);
                if (next.fonts) resize(cols, rows, next);
            } catch (...) {
                if (raising) appearance.applyScrollback(terminal);
                throw;
            }
            if (replacement) {
                replacement->applyColorsAndCursor(terminal);
                if (replacement->scrollback < appearance.scrollback) replacement->applyScrollback(terminal);
                appearance = std::move(*replacement);
            }
            viewport = vp;
            return refresh(state, remap);
        }
    }

    static bool scrollbarChanged(const pt_state& state, const pt_state& next)
    {
        return state.total_rows != next.total_rows || state.scroll_offset != next.scroll_offset ||
            state.visible_rows != next.visible_rows || state.viewport_active != next.viewport_active;
    }

    void requireEligible() const
    {
        if (faulted) throw PT_FAULTED;
        if (!eligible()) throw PT_INVALID_STATE;
    }

    pt_changed_flags publishInteraction(pt_changed_flags flags = 0, bool followDrag = false)
    {
        auto next = state;
        reader().readScrollbar(next);
        if (scrollbarChanged(state, next)) {
            flags |= PT_CHANGED_SCROLLBAR;
            if (followDrag) flags |= pointer.followScroll({terminal, next, viewport});
        }
        if (!flags && pointer.valid(terminal)) return 0;
        GhosttySelection range{};
        next.has_selection = selection::current(terminal, range);
        publish(next);
        return revisionFlags() | flags;
    }

    pt_changed_flags scrollBy(int64_t delta, bool followDrag = false)
    {
        // TOP would unpin even a viewport with no history.
        if (!delta || (delta < 0 && !state.scroll_offset) || (delta > 0 && state.viewport_active)) return 0;
        GhosttyTerminalScrollViewport scroll{};
        // History is bounded by a uint32_t row limit. Never negate the caller's delta.
        if (delta <= -int64_t(state.scroll_offset)) scroll.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_TOP;
        else if (delta >= int64_t(state.total_rows - state.visible_rows - state.scroll_offset))
            scroll.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_BOTTOM;
        else {
            scroll.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_DELTA;
            scroll.value.delta = delta;
        }
        check(ghostty_terminal_scroll_viewport(terminal, scroll));
        return publishInteraction(0, followDrag);
    }

    pt_changed_flags changes(const pt_state& before) const
    {
        if (before.revision == state.revision) return 0;
        auto changed = revisionFlags();
        if (before.phase != state.phase || before.snapshot_bytes != state.snapshot_bytes) changed |= PT_CHANGED_STREAM;
        if (before.has_selection != state.has_selection) changed |= PT_CHANGED_SELECTION;
        if (scrollbarChanged(before, state)) changed |= PT_CHANGED_SCROLLBAR;
        if (before.cell_width_px != state.cell_width_px || before.cell_height_px != state.cell_height_px)
            changed |= PT_CHANGED_CELL_SIZE;
        if (before.cursor_col != state.cursor_col || before.cursor_row != state.cursor_row ||
            before.cursor_visible != state.cursor_visible || before.cursor_pending_wrap != state.cursor_pending_wrap)
            changed |= PT_CHANGED_CURSOR;
        if (before.cols != state.cols || before.rows != state.rows) changed |= PT_CHANGED_GRID_SIZE;
        if (before.input_modes != state.input_modes || before.kitty_keyboard_flags != state.kitty_keyboard_flags ||
            before.active_screen != state.active_screen || before.render_hold != state.render_hold)
            changed |= PT_CHANGED_MODES;
        return changed;
    }

    void publishCheckpoint(DecodedSnapshot& snapshot);

    static void describeGeometry(pt_state& next, const CellGeometry& cell)
    {
        next.cell_width_px = cell.width;
        next.cell_height_px = cell.height;
        next.measured = bool(cell.fonts);
        next.font_fallback = cell.fallback;
    }

    void publish(pt_state next, bool remap = false)
    {
        describeGeometry(next, geometry);
        next.mapping_epoch = state.mapping_epoch;
        if (state.revision && (remap || state.active_screen != next.active_screen || state.cols != next.cols ||
            state.rows != next.rows || state.cell_width_px != next.cell_width_px ||
            state.cell_height_px != next.cell_height_px || !pointer.valid(terminal))) {
            pointer.cancel(terminal);
            if (!++next.mapping_epoch) ++next.mapping_epoch;
        }
        pointer.observeState(terminal, state, next);
        next.revision = state.revision + 1;
        state = next;
    }

    pt_changed_flags refresh() { return refresh(state); }

    pt_changed_flags refresh(pt_state before, bool remap = false) try
    {
        auto next = state;
        next.render_hold = held;
        reader().readState(next);
        GhosttySelection range{};
        next.has_selection = selection::current(terminal, range);
        publish(next, remap);
        return changes(before);
    } catch (...) {
        // A failed snapshot must never make consumed VT look retryable.
        fault();
        revokeProgramWrites();
        throw PT_FAULTED;
    }
};

void publishCheckpoints(pt_surface& surface, DecodedSnapshot& snapshot)
{
    do {
        surface.publishCheckpoint(snapshot);
    } while (snapshot.next());
}

void pt_surface::publishCheckpoint(DecodedSnapshot& snapshot)
{
    auto captured = std::make_shared<Checkpoint>();
    TerminalReader source{snapshot.terminal, snapshot.formatter};
    {
        std::lock_guard lock(mutex);
        if (state.phase == PT_PHASE_CANCELLED) throw PT_CANCELLED;
        if (!snapshot.formatter) {
            installHostOptions(snapshot.terminal, snapshot.formatter);
            source.formatter = snapshot.formatter;
        } else {
            appearance.applyColorsAndCursor(snapshot.terminal);
        }
        // Match the checkpoint's cell pixels without reflowing the encoded
        // grid. WRITE_PTY stays disconnected until the final resize.
        if (geometry.fonts && (!checkpoint || checkpoint->geometry.width != geometry.width ||
            checkpoint->geometry.height != geometry.height)) {
            resizeTerminal(source, source.get<uint16_t>(GHOSTTY_TERMINAL_DATA_COLS),
                source.get<uint16_t>(GHOSTTY_TERMINAL_DATA_ROWS), geometry);
        }
        captured->geometry = geometry;
        captured->viewport = viewport;
        captured->selectionColor = appearance.selection;
        captured->measurementFailure = measurementFailure;
    }
    // Only the worker touches the decoder's terminal, strictly between calls.
    pt_state next{};
    next.phase = PT_PHASE_READY;
    next.snapshot_bytes = snapshot.offset;
    next.restored_primary_rows = snapshot.primaryRows;
    next.render_hold = source.mode(GHOSTTY_MODE_SYNCHRONIZED_OUTPUT);
    source.readState(next);
    captured->capture(source, next, snapshot.pixels);
    std::shared_ptr<const Checkpoint> previous;
    std::lock_guard lock(mutex);
    if (state.phase == PT_PHASE_CANCELLED) throw PT_CANCELLED;
    previous = std::exchange(checkpoint, std::move(captured));
    publish(next);
}

uint32_t __cdecl pt_abi_version() { return 8; }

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
    case PT_INVALID_STATE: return "Invalid terminal state";
    case PT_CANCELLED: return "Operation cancelled";
    case PT_REJECTED: return "Paste rejected";
    case PT_INTERNAL: return "Internal terminal error";
    default: return "Unknown terminal status";
    }
}

pt_status __cdecl pt_snapshot_from_vt(const pt_config* config, const uint8_t* vt, size_t vt_len,
    uint8_t* out_buf, size_t cap, pt_snapshot_info* out)
{
    if (!out || (!vt && vt_len) || (!out_buf && cap)) return PT_INVALID_ARG;
    *out = {};
    return boundary([&] {
        images::initialize();
        Appearance appearance(config ? config->appearance : nullptr);
        auto terminal = newTerminal(config);
        appearance.applyScrollback(terminal.get());
        constexpr size_t continuation = 65 * 1024 * 1024;
        check(ghostty_terminal_set(terminal.get(), GHOSTTY_TERMINAL_OPT_CONTINUATION_MAX_BYTES, &continuation));
        if (vt_len) ghostty_terminal_vt_write(terminal.get(), vt, vt_len);
        check(ghostty_snapshot_encode_buf(terminal.get(), out_buf, cap, &out->total_len));
        DecodedSnapshot probe;
        check(ghostty_snapshot_decoder_new_buf(nullptr, &probe.decoder, out_buf, out->total_len));
        probe.ready();
        out->ready_len = probe.offset;
    });
}

pt_status __cdecl pt_surface_create(const pt_config* config, pt_surface** out)
{
    if (!out) return PT_INVALID_ARG;
    *out = nullptr;
    return boundary([&] {
        images::initialize();
        auto s = std::make_unique<pt_surface>(config ? config->appearance : nullptr);
        s->terminal = newTerminal(config).release();
        s->installHostOptions(s->terminal, s->formatter);
        ghostty_terminal_reset(s->terminal);
        try {
            s->geometry = measure({s->appearance.font});
        } catch (HRESULT hr) {
            // The initial grid can ingest VT without a presentation device or font.
            s->measurementFailure = hr;
        }
        s->configureGridAndReplies();
        s->pointer.initialize();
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

pt_status __cdecl pt_surface_get_reset_epoch(const pt_surface* s, uint64_t* out)
{
    if (!s || !out) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        *out = s->resetEpoch;
    });
}

pt_status __cdecl pt_surface_begin(pt_surface* s, uint32_t source, pt_changed_flags* changed)
{
    if (!s || source > PT_SOURCE_SNAPSHOT) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        if (s->state.phase != PT_PHASE_UNOPENED) throw PT_INVALID_STATE;
        if (source == PT_SOURCE_SNAPSHOT) {
            s->restore = std::make_shared<SnapshotRestore>(*s);
            s->transition(PT_PHASE_READING_SNAPSHOT, changed);
        } else {
            s->transition(source == PT_SOURCE_EMPTY ? PT_PHASE_LIVE : PT_PHASE_PRIMING_VT, changed);
        }
    });
}

pt_status __cdecl pt_surface_commit_initial_vt(pt_surface* s, pt_changed_flags* changed)
{
    if (!s) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        if (s->state.phase != PT_PHASE_PRIMING_VT) throw PT_INVALID_STATE;
        s->transition(PT_PHASE_LIVE, changed);
    });
}

pt_status __cdecl pt_surface_end(pt_surface* s, uint32_t reason, pt_changed_flags* changed)
{
    if (!s || reason > PT_END_CANCEL) return PT_INVALID_ARG;
    return boundary([&] {
        std::unique_lock writer(s->writer, std::defer_lock);
        if (reason == PT_END_EOF) writer.lock();
        std::shared_ptr<SnapshotRestore> restore;
        std::unique_lock lock(s->mutex);
        if (changed) *changed = 0;
        if (s->faulted) throw PT_FAULTED;
        auto phase = s->state.phase;
        if (reason == PT_END_EOF && (phase == PT_PHASE_UNOPENED || phase == PT_PHASE_CANCELLED)) throw PT_INVALID_STATE;
        if (reason == PT_END_CANCEL) s->pointer.discardRequests();
        if (phase == PT_PHASE_CANCELLED || phase == PT_PHASE_ENDED) return;
        if (s->restore) {
            restore = std::move(s->restore);
            if (reason == PT_END_CANCEL) s->transition(PT_PHASE_CANCELLED, changed);
            else s->fault();
            lock.unlock();
            restore->end(reason == PT_END_CANCEL ? SnapshotRestore::End::Cancel : SnapshotRestore::End::Eof);
            if (reason == PT_END_EOF) throw PT_FAULTED;
            return;
        }
        // Detaching a committed stream stops writes but leaves its last screen usable.
        // Neither EOF nor cancellation can commit an unfinished repaint.
        s->endedBeforeCommit = phase == PT_PHASE_PRIMING_VT;
        s->transition(reason == PT_END_CANCEL && phase != PT_PHASE_LIVE ? PT_PHASE_CANCELLED : PT_PHASE_ENDED, changed);
    });
}

pt_status __cdecl pt_surface_write(pt_surface* s, const uint8_t* data, size_t len,
    uint8_t* reply_buf, size_t reply_cap, pt_write_result* out, pt_changed_flags* changed)
{
    if (!s || (!data && len) || (out && !reply_buf && reply_cap)) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard writer(s->writer);
        // Keep the old handles alive until after releasing the state lock.
        std::shared_ptr<SnapshotRestore> restore;
        std::shared_ptr<const Checkpoint> retired;
        std::unique_lock lock(s->mutex);
        if (out) *out = {0, s->replies.size()};
        if (changed) *changed = 0;
        if (s->faulted) throw PT_FAULTED;
        if (!len) return;
        std::span<const uint8_t> bytes(data, len);
        auto before = s->state;
        if (s->restore) {
            restore = s->restore;
            lock.unlock();
            auto result = restore->feed(bytes);
            lock.lock();
            if (s->state.phase == PT_PHASE_CANCELLED) throw PT_CANCELLED;
            if (result == SnapshotRestore::Result::Failed) {
                s->restore.reset();
                s->fault();
                throw PT_FAULTED;
            }
            if (result == SnapshotRestore::Result::Waiting) {
                if (changed) *changed = s->changes(before);
                return;
            }
            s->restore.reset();
            s->adopt(restore->snapshot);
            retired = std::move(s->checkpoint);
        } else if (!s->acceptsVt()) {
            throw PT_INVALID_STATE;
        }
        const auto epoch = s->resetEpoch;
        if (!bytes.empty()) {
            s->retainReplies = out != nullptr;
            s->writeVt(bytes);
            s->retainReplies = false;
        }
        auto flags = s->refresh(before, restore != nullptr || s->mappingReset);
        if (epoch != s->resetEpoch) flags |= PT_CHANGED_INPUT_RESET;
        flags |= std::exchange(s->programWrite.wakeup, 0u);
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
        if (s->checkpoint) {
            auto& text = s->checkpoint->rows[row];
            *out_len = text.size();
            if (cap < text.size()) throw PT_BUFFER_TOO_SMALL;
            if (!text.empty()) memcpy(out_buf, text.data(), text.size());
            return;
        }
        s->reader().selectRow(row, s->state.cols);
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
            CellGeometry geometry;
            std::unique_lock lock(s->mutex);
            if (s->faulted) throw PT_FAULTED;
            if (!s->canUpdateTerminal()) throw PT_INVALID_STATE;
            // Preserve the cell box, not the old viewport DPI.
            const auto boxWidth = preserve ? s->geometry.width : width;
            const auto boxHeight = preserve ? s->geometry.height : height;
            auto phase = s->state.phase;
            bool measured = s->tryMeasure(lock, {s->appearance.font, 1, 1, std::min(boxHeight, maxTargetDimension)}, geometry);
            // Reject an outstanding resize across detach even if the final screen remains scrollable.
            if (!s->canUpdateTerminal() || (phase != PT_PHASE_ENDED && s->state.phase == PT_PHASE_ENDED)) throw PT_INVALID_STATE;
            if (!measured) continue;
            if (boxWidth || boxHeight) {
                geometry.width = boxWidth;
                geometry.height = boxHeight;
            }
            s->validateGrid(cols, rows, geometry);
            s->resize(cols, rows, geometry);
            const bool hadViewport = s->viewport.width_px != 0;
            s->viewport = {};
            *changed = s->refresh(s->state, hadViewport);
            return;
        }
    });
}

pt_status __cdecl pt_surface_set_viewport(pt_surface* s, const pt_viewport* vp, pt_layout_result* out)
{
    if (out) *out = {};
    if (!s || !vp || !vp->width_px || vp->width_px > maxTargetDimension || !vp->height_px || vp->height_px > maxTargetDimension ||
        !(vp->scale_x > 0 && vp->scale_x <= 16 && vp->scale_y > 0 && vp->scale_y <= 16)) return PT_INVALID_ARG;
    return boundary([&] {
        auto flags = s->layout(vp, nullptr);
        if (out) out->changed = flags;
    }, out);
}

pt_status __cdecl pt_surface_set_appearance(pt_surface* s, const pt_appearance* appearance, pt_layout_result* out)
{
    if (out) *out = {};
    if (!s) return PT_INVALID_ARG;
    return boundary([&] {
        Appearance next(appearance);
        auto flags = s->layout(nullptr, &next);
        if (out) out->changed = flags;
    }, out);
}

pt_status __cdecl pt_surface_scroll_to(pt_surface* s, uint64_t first_row, pt_changed_flags* changed)
{
    if (!s || !changed) return PT_INVALID_ARG;
    *changed = 0;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        if (!s->canUpdateTerminal()) throw PT_INVALID_STATE;
        s->pointer.resetLocalWheel();
        GhosttyTerminalScrollViewport scroll{};
        if (first_row == UINT64_MAX) scroll.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_BOTTOM;
        else {
            scroll.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_ROW;
            scroll.value.row = first_row;
        }
        check(ghostty_terminal_scroll_viewport(s->terminal, scroll));
        *changed = s->publishInteraction();
    });
}

pt_status __cdecl pt_surface_scroll_by(pt_surface* s, int64_t delta, pt_changed_flags* changed)
{
    if (changed) *changed = 0;
    if (!s || !changed) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        s->requireEligible();
        s->pointer.resetLocalWheel();
        *changed = s->scrollBy(delta);
    });
}

pt_status __cdecl pt_surface_pointer(pt_surface* s, const pt_pointer_event* event, pt_pointer_result* out)
{
    if (out) memset(out, 0, offsetof(pt_pointer_result, bytes));
    if (!s || !event || !out || !PointerInteraction::validEvent(*event)) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        const bool discard = event->action == PT_POINTER_DISCARD_FRAME;
        if (s->faulted && !discard) throw PT_FAULTED;
        if (!discard && event->action != PT_POINTER_CANCEL && event->action != PT_POINTER_SYNC && event->action != PT_POINTER_EXIT)
            s->requireEligible();
        const PointerGrid grid(s->terminal, s->state, s->viewport);
        const auto hover = s->pointer.linkHighlight();
        try {
            if (discard) {
                s->pointer.discardFrame();
                if (s->faulted) return; // Release evidence without querying a faulted terminal for levels.
            } else if (event->action == PT_POINTER_WHEEL) {
                auto rows = s->pointer.wheel(grid, *event, *out);
                if (rows) out->changed = s->scrollBy(rows, true);
            } else {
                s->pointer.handle(grid, *event, *out);
                if (out->effects & PT_POINTER_COPY) s->programWrite.discard();
                // A tick can scroll even when the drag returns GHOSTTY_NO_VALUE.
                if (out->changed || event->action == PT_POINTER_AUTOSCROLL_TICK)
                    out->changed = s->publishInteraction(out->changed);
            }
        } catch (decltype(PT_OK) status) {
            if (status == PT_INVALID_ARG) throw; // Burst validation precedes carry and capture changes.
            // A wheel or tick may already have moved before selection allocation failed.
            s->pointer.cancel(s->terminal);
            *out = {};
            out->changed = s->publishInteraction();
            out->mapping_epoch = s->state.mapping_epoch;
            throw;
        }
        if (hover != s->pointer.linkHighlight() && !out->changed) out->changed = s->advance();
        s->pointer.levels(grid, *out);
    });
}

pt_status __cdecl pt_surface_set_interaction(pt_surface* s, uint8_t allow_osc52_write)
{
    if (!s || allow_osc52_write > 1) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        s->allowOsc52 = allow_osc52_write != 0;
        if (!s->allowOsc52) s->revokeProgramWrites();
    });
}

pt_status __cdecl pt_surface_take_request(pt_surface* s, uint32_t kind,
    uint8_t* buf, size_t cap, size_t* len, uint32_t* disposition)
{
    if (len) *len = 0;
    if (disposition) *disposition = PT_REQUEST_ABSENT;
    if (!s || (kind != PT_REQUEST_POINTER_COPY && kind != PT_REQUEST_PROGRAM_WRITE && kind != PT_REQUEST_LINK) ||
        !len || !disposition || (!buf && cap)) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        s->requireEligible();
        if (kind == PT_REQUEST_PROGRAM_WRITE) s->programWrite.take(buf, cap, len, disposition);
        else s->pointer.takeRequest(kind, buf, cap, len, disposition);
    });
}

pt_status __cdecl pt_surface_read_selection_utf8(const pt_surface* s, uint8_t* buf, size_t cap, size_t* len)
{
    if (len) *len = 0;
    if (!s || !len || (!buf && cap)) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        s->requireEligible();
        selection::read(s->terminal, buf, cap, len);
    });
}

pt_status __cdecl pt_surface_copy_selection(pt_surface* s, uint8_t clear,
    uint8_t* buf, size_t cap, size_t* len, pt_changed_flags* changed)
{
    if (changed) *changed = 0;
    if (len) *len = 0;
    if (!s || clear > 1 || !len || !changed || (!buf && cap)) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        s->requireEligible();
        selection::read(s->terminal, buf, cap, len);
        if (!*len) return;
        if (clear) *changed = s->publishInteraction(selection::install(s->terminal, nullptr));
        s->programWrite.discard();
    });
}

pt_status __cdecl pt_surface_clear_selection(pt_surface* s, pt_changed_flags* changed)
{
    if (changed) *changed = 0;
    if (!s || !changed) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        s->requireEligible();
        *changed = s->publishInteraction(selection::install(s->terminal, nullptr));
    });
}

pt_status __cdecl pt_surface_set_focused(pt_surface* s, uint8_t focused, uint8_t allow_report, pt_focus_result* out)
{
    if (out) *out = {};
    if (!s || !out || focused > 1 || allow_report > 1) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        if (s->focused == bool(focused)) return;
        s->focused = focused != 0;
        if (!s->focused) {
            s->retirePreedit();
            s->revokeProgramWrites();
        }
        out->changed = s->advance() | PT_CHANGED_CURSOR;
        if (allow_report && s->state.phase == PT_PHASE_LIVE && s->reader().mode(GHOSTTY_MODE_FOCUS_EVENT)) {
            size_t len;
            check(ghostty_focus_encode(focused ? GHOSTTY_FOCUS_GAINED : GHOSTTY_FOCUS_LOST,
                out->report, sizeof out->report, &len));
            out->report_len = uint8_t(len);
        }
    });
}

RenderSnapshot::RenderSnapshot(pt_surface* s, uint32_t kind, uint32_t flags, FrameStamp displayed, pt_frame& frame) : rendering(s->renderMutex)
{
    std::unique_lock lock(s->mutex);
    if (s->faulted) throw PT_FAULTED;
    frame.state = s->state;
    frame.viewport = s->viewport;
    const auto phase = frame.state.phase;
    const bool inspect = phase == PT_PHASE_READY && kind == PT_TARGET_OFFSCREEN && (flags & PT_DRAW_INSPECT);
    if (!inspect && !s->eligible()) {
        frame.outcome = PT_FRAME_WAITING;
        return;
    }
    geometry = s->geometry;
    selectionColor = s->appearance.selection;
    if (inspect) {
        checkpoint = s->checkpoint;
        // The detached colors, metrics and viewport describe the same checkpoint.
        frame.viewport = checkpoint->viewport;
        geometry = checkpoint->geometry;
        selectionColor = checkpoint->selectionColor;
        pt_surface::describeGeometry(frame.state, geometry);
    }
    if (!frame.state.measured) {
        frame.graphics_hr = checkpoint ? checkpoint->measurementFailure : s->measurementFailure;
        throw PT_RENDER_FAILED;
    }
    auto grid = geometry.bounds(0, {0, frame.state.cols}, frame.state.rows);
    gridWidth = grid.right;
    gridHeight = grid.bottom;
    if (!frame.viewport.width_px) {
        if (kind == PT_TARGET_COMPOSITION || !gridWidth || !gridHeight ||
            gridWidth > maxTargetDimension || gridHeight > maxTargetDimension) throw PT_INVALID_ARG;
        frame.viewport = {uint32_t(gridWidth), uint32_t(gridHeight), 1, 1};
    }
    if (frame.state.render_hold) {
        frame.outcome = PT_FRAME_HELD;
        return;
    }
    // Layout and focus changes both advance revision.
    stamp = {s->lifetime.identity, s->state.revision};
    if (!(flags & PT_DRAW_FORCE) && stamp == displayed) return;
    focused = s->focused;
    preedit = s->preedit;
    text = {s->resetEpoch, stamp.revision, s->preeditRevision, frame.viewport,
        geometry.width, geometry.height, uint32_t(geometry.barWidth), frame.state.cols, frame.state.rows};
    if (preedit) text.flags |= PT_TEXT_PREEDIT_ACTIVE;
    if (frame.state.cursor_pending_wrap) text.flags |= PT_TEXT_PENDING_WRAP;
    if (checkpoint ? checkpoint->clustering : s->reader().mode(GHOSTTY_MODE_GRAPHEME_CLUSTER))
        text.flags |= PT_TEXT_GRAPHEME_CLUSTERING;
    if (checkpoint) {
        if (checkpoint->captureFailure) std::rethrow_exception(checkpoint->captureFailure);
        render = checkpoint->render;
        images = checkpoint->images;
    } else {
        if (!(flags & PT_DRAW_INSPECT)) s->pointer.captureLinks(s->terminal, frame.state, *this);
        render = s->render;
        images = captureFrame(render, s->terminal, geometry, lock, s->pixels);
    }
    // The live terminal may have advanced since begin_update. Use only the frozen cursor.
    check(ghostty_render_state_get(render, GHOSTTY_RENDER_STATE_DATA_CURSOR, &cursor));
    if (cursor.visible) text.flags |= PT_TEXT_CURSOR_VISIBLE;
    if (cursor.viewport_has_value) {
        text.flags |= PT_TEXT_HAS_POSITION;
        text.column = cursor.viewport_x;
        text.row = cursor.viewport_y;
    }
}

void RenderSnapshot::submitted(pt_surface* s)
{
    std::lock_guard lock(s->mutex);
    s->pointer.submitted(std::move(links));
}

pt_status __cdecl pt_surface_reset(pt_surface* s, pt_changed_flags* changed)
{
    if (!s || !changed) return PT_INVALID_ARG;
    return boundary([&] {
        SharedPixelBank retired; // Release detached pixels after the state lock.
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        auto before = s->state;
        if (!s->acceptsVt() && before.phase != PT_PHASE_ENDED) throw PT_INVALID_STATE;
        s->pointer.cancel(s->terminal);
        s->pointer.discardRequests();
        s->revokeProgramWrites();
        ghostty_terminal_reset(s->terminal);
        // The direct reset API does not invoke the in-band RIS callback.
        s->resetInput();
        retired = std::move(s->pixels);
        images::configure(s->terminal);
        s->replies.clear();
        if (before.phase == PT_PHASE_ENDED) {
            s->state.phase = PT_PHASE_LIVE;
            s->endedBeforeCommit = false;
        }
        *changed = s->refresh(before, true) | PT_CHANGED_INPUT_RESET;
    });
}

pt_status __cdecl pt_surface_encode_key(const pt_surface* s, const pt_key_event* key,
    uint8_t* out_buf, size_t cap, pt_key_result* out)
{
    if (out) *out = {};
    constexpr auto knownFlags = PT_KEY_FLAG_EXTENDED | PT_KEY_FLAG_COMPOSING | PT_KEY_FLAG_HAS_UNICODE_CHAR |
        PT_KEY_FLAG_ALLOW_WIN32_INPUT | PT_KEY_FLAG_COMPOSED_TEXT | PT_KEY_FLAG_ALT_NUMPAD_CANDIDATE;
    if (!s || !key || (!out_buf && cap) || !out || (!key->utf8 && key->utf8_len) ||
        key->virtual_key > 0xff || key->scan_code > 0xff || (key->flags & ~knownFlags) ||
        ((key->mods | key->consumed_mods) & ~knownModifiers) ||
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
        auto mods = GhosttyMods(key->mods);
        auto consumed = GhosttyMods(key->consumed_mods);
        if (s->faulted) throw PT_FAULTED;
        if (!s->acceptsInput()) return;

        const auto reader = s->reader();
        if (key->action == PT_REPEAT && !reader.mode(GHOSTTY_MODE_AUTOREPEAT)) {
            out->outcome = PT_KEY_OUTCOME_SUPPRESSED_REPEAT;
            return;
        }
        const auto protocol = reader.keyProtocol((key->flags & PT_KEY_FLAG_ALLOW_WIN32_INPUT) != 0);
        if ((key->flags & PT_KEY_FLAG_ALT_NUMPAD_CANDIDATE) && protocol == KeyProtocol::Legacy) {
            out->outcome = PT_KEY_OUTCOME_ALT_NUMPAD;
            return;
        }

        const bool win32 = protocol == KeyProtocol::Win32;
        const bool hasChar = (key->flags & PT_KEY_FLAG_HAS_UNICODE_CHAR) != 0;
        bool composing = (key->flags & PT_KEY_FLAG_COMPOSING) != 0;
        GhosttyString text{key->utf8, key->utf8_len};
        auto unshifted = key->unshifted_codepoint;
        if (win32 && hasChar && (key->unicode_char < 0x20 || key->unicode_char == 0x7f)) {
            // Layout alternates are not part of the Windows control record.
            text = {};
        } else if (!win32 && (key->flags & PT_KEY_FLAG_COMPOSED_TEXT)) {
            if (key->action == PT_RELEASE) return;
            if (key->utf8_len) {
                composing = false; // A committed scalar is no longer preedit text.
                physical = GHOSTTY_KEY_UNIDENTIFIED;
                unshifted = 0;
                mods = consumed = 0;
            }
        }
        // Ghostty 1.1.0 reads raw modifiers on both legacy and modifyOtherKeys paths.
        constexpr auto altGr = PT_CTRL | PT_ALT;
        if (key->utf8_len && (key->consumed_mods & altGr) == altGr &&
            (protocol == KeyProtocol::Legacy || protocol == KeyProtocol::ModifyOtherKeys))
            mods &= ~(GHOSTTY_MODS_CTRL | GHOSTTY_MODS_ALT | GHOSTTY_MODS_CTRL_SIDE | GHOSTTY_MODS_ALT_SIDE);

        auto lifetime = s->keyEvent(protocol);
        auto event = lifetime.get();
        check(ghostty_key_event_set_key(event, physical));
        check(ghostty_key_event_set_action(event, action));
        check(ghostty_key_event_set_mods(event, mods));
        check(ghostty_key_event_set_consumed_mods(event, consumed));
        check(ghostty_key_event_set_composing(event, composing));
        check(ghostty_key_event_set_unshifted_codepoint(event, unshifted));
        check(ghostty_key_event_set_utf8(event, text));
        check(ghostty_key_event_set_win32(event, {key->virtual_key, key->scan_code, (key->flags & PT_KEY_FLAG_EXTENDED) != 0,
            hasChar, key->unicode_char}));

        // Even a sizing probe needs the first byte to distinguish a literal
        // keypad period from an application keypad sequence or no output.
        uint8_t probe;
        auto bytes = cap ? out_buf : &probe;
        auto status = ghostty_key_encoder_encode(s->encoder, event, bytes, cap ? cap : 1, &out->written);
        if (status == GHOSTTY_SUCCESS && out->written == 1 && *bytes == '.' &&
            protocol == KeyProtocol::Legacy && key->code == PT_KEY_NUMPAD_DECIMAL &&
            !(key->mods & (PT_CTRL | PT_ALT | PT_SUPER)) && key->utf8_len) {
            out->written = key->utf8_len;
            if (cap >= out->written) memcpy(out_buf, key->utf8, out->written);
        }
        if (out->written && scrollsOnInput(*key))
            out->outcome = PT_KEY_OUTCOME_SCROLL_TO_BOTTOM;
        check(status);
        if (out->written > cap) throw PT_BUFFER_TOO_SMALL;
    });
}

pt_status __cdecl pt_surface_apply_composition(pt_surface* s, const pt_composition_edit* edit,
    uint8_t* out_buf, size_t cap, pt_composition_result* out)
{
    if (out) *out = {};
    if (!s || !edit || !out || (!out_buf && cap) || (!edit->commit && edit->commit_length)) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        if (s->resetEpoch != edit->reset_epoch) throw PT_CANCELLED;
        if (!s->acceptsInput() || !s->focused) throw PT_INVALID_STATE;
        auto next = edit->next ? std::make_shared<const Preedit>(*edit->next) : nullptr;
        size_t written{};
        if (edit->commit_length) {
            auto text = encodeCommitUtf8(edit->commit, edit->commit_length);
            if (text.size() > cap) {
                out->written = text.size();
                throw PT_BUFFER_TOO_SMALL;
            }
            // Text only: no physical key, modifiers, composing flag or Win32 record.
            auto event = s->keyEvent(s->reader().keyProtocol(false));
            check(ghostty_key_event_set_key(event.get(), GHOSTTY_KEY_UNIDENTIFIED));
            check(ghostty_key_event_set_action(event.get(), GHOSTTY_KEY_ACTION_PRESS));
            check(ghostty_key_event_set_utf8(event.get(), {reinterpret_cast<const uint8_t*>(text.data()), text.size()}));
            check(ghostty_key_encoder_encode(s->encoder, event.get(), out_buf, cap, &written));
        }
        const bool entering = next && !next->scalars.empty() && (!s->preedit || s->preedit->scalars.empty());
        if (written || entering) out->changed = s->scrollBy(INT64_MAX);
        if (written || next || s->preedit) {
            s->preedit = std::move(next);
            if (!out->changed) out->changed = s->advance();
            s->preeditRevision = s->state.revision;
        }
        out->written = written;
        out->preedit_revision = s->preeditRevision;
    });
}

pt_status __cdecl pt_surface_encode_paste(const pt_surface* s, const uint8_t* utf8,
    size_t len, uint8_t confirmed, uint8_t* out_buf, size_t cap, size_t* out_len)
{
    if (out_len) *out_len = 0;
    if (!s || confirmed > 1 || (!utf8 && len) || (!out_buf && cap) || !out_len) return PT_INVALID_ARG;
    return boundary([&] {
        std::lock_guard lock(s->mutex);
        if (s->faulted) throw PT_FAULTED;
        if (!s->acceptsInput() || !len) return;
        // Collapse Windows line breaks once into the encoder's mutable copy.
        std::string text;
        text.reserve(len);
        for (size_t i = 0; i < len; ++i) {
            if (utf8[i] == '\r' && i + 1 < len && utf8[i + 1] == '\n') ++i;
            text.push_back(static_cast<char>(utf8[i]));
        }
        const bool bracketed = s->reader().mode(GHOSTTY_MODE_BRACKETED_PASTE);
        if (!confirmed && (bracketed ? text.find("\x1b[201~") != std::string::npos
                                    : !ghostty_paste_is_safe(text.data(), text.size()))) throw PT_REJECTED;
        check(ghostty_paste_encode(text.data(), text.size(), bracketed, out_buf, cap, out_len));
    });
}
