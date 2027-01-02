#pragma once
#include <stddef.h>
#include <stdint.h>

#ifdef PT_BUILD
#define PT_API __declspec(dllexport)
#else
#define PT_API __declspec(dllimport)
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct pt_surface pt_surface;
typedef struct pt_target pt_target;
typedef int32_t pt_status;
enum { PT_OK, PT_INVALID_ARG, PT_OUT_OF_MEMORY, PT_BUFFER_TOO_SMALL, PT_FAULTED, PT_INTERNAL,
       PT_DEVICE_LOST, PT_RENDER_FAILED, PT_INVALID_STATE, PT_CANCELLED, PT_REJECTED };
enum { PT_CURSOR_BLOCK, PT_CURSOR_BAR, PT_CURSOR_UNDERLINE, PT_CURSOR_BLOCK_HOLLOW };

// All-zero selects the built-in defaults. Buffers are borrowed for the call.
typedef struct pt_rgb { uint8_t r, g, b; } pt_rgb;
typedef struct pt_appearance {
    const uint8_t* font_family_utf8;
    size_t font_family_len;
    const pt_rgb* palette;
    float font_size_dip; // Default 14; otherwise (0, 256].
    uint32_t scrollback_rows; // Physical rows. Default 10,000 unless disabled.
    uint16_t font_weight; // Default 400; otherwise 1..1000.
    uint16_t palette_count; // 0 (NULL palette), 16 or 256.
    uint8_t default_cursor_style, disable_scrollback, custom_colors, _reserved0;
    pt_rgb foreground;
    uint8_t _reserved1;
    pt_rgb background;
    uint8_t _reserved2;
    pt_rgb cursor;
    uint8_t custom_selection; // 0 selects the default highlight, independent of custom_colors.
    pt_rgb selection;
    uint8_t _reserved3;
} pt_appearance;

typedef struct pt_config {
    uint32_t cols, rows; // Zero defaults to 80 columns, 30 rows.
    const pt_appearance* appearance;
} pt_config;

enum { PT_PRIMARY, PT_ALTERNATE };
enum { PT_SOURCE_EMPTY, PT_SOURCE_VT_REPAINT, PT_SOURCE_SNAPSHOT };
enum { PT_PHASE_UNOPENED, PT_PHASE_PRIMING_VT, PT_PHASE_READING_SNAPSHOT, PT_PHASE_READY,
       PT_PHASE_LIVE, PT_PHASE_ENDED, PT_PHASE_CANCELLED };
enum { PT_END_EOF, PT_END_CANCEL };
enum {
    PT_DECCKM = 1, PT_DECKPAM = 2, PT_BRACKETED_PASTE = 4,
    PT_FOCUS_REPORTING = 8, PT_MOUSE_TRACKING = 16, PT_WIN32_INPUT = 32,
    PT_MODIFY_OTHER_KEYS_2 = 64, PT_AUTOREPEAT = 128
};

typedef struct pt_state {
    uint16_t cols, rows, cursor_col, cursor_row;
    uint8_t cursor_visible, cursor_pending_wrap, active_screen, render_hold;
    uint8_t viewport_active; // Following live output, not scrolled into history.
    uint8_t measured, font_fallback, has_selection;
    uint32_t kitty_keyboard_flags, input_modes;
    uint32_t cell_width_px, cell_height_px;
    uint32_t phase, mapping_epoch;
    uint64_t total_rows, scroll_offset, visible_rows, revision, snapshot_bytes, restored_primary_rows;
} pt_state;

PT_API uint32_t __cdecl pt_abi_version(void);
PT_API const char* __cdecl pt_result_string(pt_status status);
PT_API pt_status __cdecl pt_surface_create(const pt_config* config, pt_surface** out);
// Join all calls before destroy. Clears the owning pointer; NULL is harmless.
PT_API void __cdecl pt_surface_destroy(pt_surface** surface);
PT_API pt_status __cdecl pt_surface_get_state(const pt_surface* surface, pt_state* out);
// Changes on explicit reset and in-band RIS, not on layout or alternate-screen changes.
// PT_FAULTED also returns the epoch so input can check both under one surface lock.
PT_API pt_status __cdecl pt_surface_get_reset_epoch(const pt_surface* surface, uint64_t* out);

typedef uint32_t pt_changed_flags;
enum {
    PT_CHANGED_FRAME = 1, PT_CHANGED_CURSOR = 2, PT_CHANGED_GRID_SIZE = 4,
    PT_CHANGED_SCROLLBAR = 8, PT_CHANGED_MODES = 16,
    PT_CHANGED_EVENTS = 32, PT_CHANGED_CLIPBOARD_WRITE = 64,
    PT_CHANGED_CELL_SIZE = 128, PT_CHANGED_STATE = 256, PT_CHANGED_STREAM = 512,
    PT_CHANGED_SELECTION = 1024, PT_CHANGED_INPUT_RESET = 2048
};

typedef struct pt_layout_result {
    pt_changed_flags changed;
    int32_t graphics_hr;
} pt_layout_result;

typedef struct pt_snapshot_info {
    size_t total_len, ready_len;
} pt_snapshot_info;

typedef struct pt_viewport {
    uint32_t width_px, height_px;
    float scale_x, scale_y;
} pt_viewport;

enum { PT_TARGET_COMPOSITION, PT_TARGET_OFFSCREEN };
enum { PT_DRIVER_AUTO, PT_DRIVER_WARP };
// INSPECT allows offscreen READY draws only. Neither flag bypasses synchronized output.
enum { PT_DRAW_FORCE = 1, PT_DRAW_INSPECT = 2 };
enum { PT_FRAME_UNCHANGED, PT_FRAME_DRAWN, PT_FRAME_HELD, PT_FRAME_WAITING };

enum {
    PT_TEXT_HAS_POSITION = 1, PT_TEXT_CURSOR_VISIBLE = 2, PT_TEXT_GRAPHEME_CLUSTERING = 4,
    PT_TEXT_PENDING_WRAP = 8, PT_TEXT_PREEDIT_ACTIVE = 16
};

// Valid only on DRAWN. Publish with the pixels, after a successful bind.
typedef struct pt_text_basis {
    uint64_t reset_epoch, revision, preedit_revision;
    pt_viewport viewport;
    uint32_t cell_width_px, cell_height_px, bar_width_px;
    uint16_t cols, rows, column, row; // Viewport coordinates, independent of cursor visibility.
    uint32_t flags;
} pt_text_basis;

typedef struct pt_frame {
    pt_state state;
    pt_viewport viewport;
    void* bind_swap_chain; // Borrowed IDXGISwapChain*, only on first successful composition submission.
    uint32_t outcome;
    int32_t graphics_hr;
    pt_text_basis text;
} pt_frame;

PT_API pt_status __cdecl pt_target_create(uint32_t kind, uint32_t driver, pt_target** out);
PT_API void __cdecl pt_target_destroy(pt_target** target);
PT_API pt_status __cdecl pt_target_draw(pt_target* target, pt_surface* surface, uint32_t flags, pt_frame* out);
// Top-down, opaque BGRA8. Zero stride selects tightly packed rows.
PT_API pt_status __cdecl pt_target_read_bgra(pt_target* target, uint8_t* out_buf, size_t cap,
    uint32_t stride_bytes, size_t* out_len);

PT_API pt_status __cdecl pt_surface_set_viewport(pt_surface* surface, const pt_viewport* viewport, pt_layout_result* out);
// NULL appearance restores the built-in defaults. On measurement failure the
// previous layout remains committed; out->graphics_hr reports the HRESULT.
PT_API pt_status __cdecl pt_surface_set_appearance(pt_surface* surface, const pt_appearance* appearance, pt_layout_result* out);
// first_row is an absolute history offset; UINT64_MAX follows live output.
PT_API pt_status __cdecl pt_surface_scroll_to(pt_surface* surface, uint64_t first_row, pt_changed_flags* changed);
// Positive deltas scroll down. Reaching the bottom resumes following live output.
PT_API pt_status __cdecl pt_surface_scroll_by(pt_surface* surface, int64_t delta_rows, pt_changed_flags* changed);

enum {
    PT_POINTER_BEGIN = 1, PT_POINTER_UPDATE = 2, PT_POINTER_HOVER = 3, PT_POINTER_WHEEL = 4,
    PT_POINTER_EXIT = 5, PT_POINTER_AUTOSCROLL_TICK = 6, PT_POINTER_SYNC = 7, PT_POINTER_CANCEL = 8,
    PT_POINTER_DISCARD_FRAME = 9 // Presentation teardown, not ordinary capture loss.
};
enum { PT_BUTTON_LEFT = 1, PT_BUTTON_MIDDLE = 2, PT_BUTTON_RIGHT = 4, PT_BUTTON_X1 = 8, PT_BUTTON_X2 = 16 };
enum {
    PT_POINTER_FLAG_CHECK_SCROLL_OFFSET = 1, PT_POINTER_FLAG_ALLOW_REPORT = 2, PT_POINTER_FLAG_HORIZONTAL = 4,
    PT_POINTER_FLAG_ALLOW_COPY = 8, PT_POINTER_FLAG_ALLOW_PASTE = 16, PT_POINTER_FLAG_COPY_ON_SELECTION = 32,
    PT_POINTER_FLAG_ALLOW_LINK = 64, PT_POINTER_FLAG_LINK_ONLY = 128 // BEGIN probe or motion-free HOVER refresh.
};
enum {
    PT_POINTER_HANDLED = 1, PT_POINTER_CAPTURE = 2, PT_POINTER_AUTOSCROLL = 4,
    PT_POINTER_COPY = 8, PT_POINTER_PASTE = 16, PT_POINTER_LINK_HOVER = 32, PT_POINTER_LINK = 64
};
#define PT_WHEEL_PAGE UINT32_MAX
#define PT_POINTER_PACKET_BYTES 256u
#define PT_POINTER_MAX_COPIES 512u

// Signed physical surface pixels. Zero unused action-specific fields.
typedef struct pt_pointer_event {
    double x_px, y_px;
    uint64_t time_ns, repeat_interval_ns; // BEGIN: monotonic; 0 time disables repeats.
    uint64_t presented_scroll_offset; // With CHECK_SCROLL_OFFSET, including link release.
    uint32_t action, mapping_epoch; // 0 epoch accepts the current mapping.
    int32_t wheel_delta; // WHEEL: +120 up or right.
    uint32_t wheel_lines; // Local only: 0 disables; PT_WHEEL_PAGE scrolls a visible page.
    uint16_t repeat_width_px, repeat_height_px; // BEGIN: full double-click rectangle.
    uint16_t mods;
    uint8_t flags, buttons; // BEGIN: one button. UPDATE: complete post-event mask. Otherwise zero.
    uint64_t presented_revision; // ALLOW_LINK: committed frame revision, with mapping and offset.
} pt_pointer_event;

typedef struct pt_pointer_result {
    pt_changed_flags changed;
    uint32_t effects; // HANDLED for this event; CAPTURE and AUTOSCROLL are desired levels.
    uint32_t mapping_epoch, autoscroll_interval_ms;
    uint16_t byte_count, copies; // Both zero, or send bytes[0..byte_count) copies times.
    uint8_t bytes[PT_POINTER_PACKET_BYTES];
} pt_pointer_result;

// Forward the final button-up UPDATE even for a noncapturing local right press.
// Atomic: no sizing pass or retry. Cancellation is silent; unexpected capture
// loss does not guarantee a balancing release to the application.
PT_API pt_status __cdecl pt_surface_pointer(pt_surface* surface, const pt_pointer_event* event, pt_pointer_result* out);

// Opt in only for an interactive source with a write handler. Live phase and
// focus are checked independently. Revoking discards in-flight and pending writes.
PT_API pt_status __cdecl pt_surface_set_interaction(pt_surface* surface, uint8_t allow_osc52_write);

// Drain COPY or LINK before the next gesture. PROGRAM_WRITE returns the latest value.
// A null buffer probes without consuming, even for clear or empty text.
enum { PT_REQUEST_POINTER_COPY = 1, PT_REQUEST_PROGRAM_WRITE = 2, PT_REQUEST_LINK = 3 };
enum { PT_REQUEST_ABSENT, PT_REQUEST_CLEAR, PT_REQUEST_TEXT };
PT_API pt_status __cdecl pt_surface_take_request(pt_surface* surface, uint32_t kind,
    uint8_t* out_buf, size_t cap, size_t* out_len, uint32_t* disposition);

// Same exact byte count and sizing probe as read_row_utf8. No selection returns zero bytes.
PT_API pt_status __cdecl pt_surface_read_selection_utf8(const pt_surface* surface,
    uint8_t* out_buf, size_t cap, size_t* out_len);
// A short buffer or empty result never clears the selection. Retry samples it anew.
PT_API pt_status __cdecl pt_surface_copy_selection(pt_surface* surface, uint8_t clear,
    uint8_t* out_buf, size_t cap, size_t* out_len, pt_changed_flags* changed);
PT_API pt_status __cdecl pt_surface_clear_selection(pt_surface* surface, pt_changed_flags* changed);

typedef struct pt_focus_result {
    pt_changed_flags changed;
    uint8_t report[3], report_len;
} pt_focus_result;

// An allowed live focus edge can carry a mode 1004 report, separate from replies.
PT_API pt_status __cdecl pt_surface_set_focused(pt_surface* surface, uint8_t focused,
    uint8_t allow_report, pt_focus_result* out);

enum {
    PT_CLAUSE_INPUT, PT_CLAUSE_CONVERTED, PT_CLAUSE_TARGET_CONVERTED,
    PT_CLAUSE_TARGET_UNCONVERTED, PT_CLAUSE_ERROR, PT_CLAUSE_FIXED
};
enum { PT_ACTIVE_END, PT_ACTIVE_START, PT_ACTIVE_NONE };

// Half-open UTF-16 code unit ranges. Clauses are ordered, non-overlapping and nonempty.
typedef struct pt_preedit_clause { uint32_t start, end, style; } pt_preedit_clause;
typedef struct pt_preedit {
    const uint16_t* text;
    const pt_preedit_clause* clauses;
    uint32_t length, clause_count, selection_start, selection_end;
    uint8_t active_end, interim; // Interim requires PT_ACTIVE_NONE and a nonempty selection.
} pt_preedit;

typedef struct pt_composition_edit {
    uint64_t reset_epoch;
    const uint16_t* commit;
    const pt_preedit* next; // NULL ends composition; zero length starts or keeps it active.
    uint32_t commit_length;
} pt_composition_edit;

typedef struct pt_composition_result {
    size_t written;
    uint64_t preedit_revision; // On success, identifies the new document even if the text repeats.
    pt_changed_flags changed;
} pt_composition_result;

// Focused LIVE input only. Atomic, including a committed prefix plus a replacement.
// PT_BUFFER_TOO_SMALL returns the exact byte count without accepting either part.
PT_API pt_status __cdecl pt_surface_apply_composition(pt_surface* surface, const pt_composition_edit* edit,
    uint8_t* out_buf, size_t cap, pt_composition_result* out);

typedef struct pt_text_extent {
    int32_t left_px, top_px, right_px, bottom_px;
    uint32_t clipped;
} pt_text_extent;

// Measure only a known snapshot against the presented frame. No live surface query.
// Stale/unavailable: PT_INVALID_STATE. Known invisible: PT_OK with an empty clipped box.
PT_API pt_status __cdecl pt_text_measure(const pt_text_basis* basis, uint64_t reset_epoch,
    uint64_t preedit_revision, const pt_preedit* preedit, uint32_t start, uint32_t end, pt_text_extent* out);

typedef struct pt_write_result {
    size_t reply_len, reply_remaining;
} pt_write_result;

// Probe with NULL/0 for total_len. On success ready_len is the exact READY prefix.
PT_API pt_status __cdecl pt_snapshot_from_vt(const pt_config* config, const uint8_t* vt, size_t vt_len,
    uint8_t* out_buf, size_t cap, pt_snapshot_info* out);

// Claim once before writing. A repaint stays hidden until committed.
PT_API pt_status __cdecl pt_surface_begin(pt_surface* surface, uint32_t source_kind, pt_changed_flags* changed);
PT_API pt_status __cdecl pt_surface_commit_initial_vt(pt_surface* surface, pt_changed_flags* changed);
// EOF requires a claimed, non-cancelled stream and faults an incomplete snapshot.
// CANCEL interrupts restore; a completed stream ends with its screen still usable.
// Join all callers before destroying the handle.
PT_API pt_status __cdecl pt_surface_end(pt_surface* surface, uint32_t reason, pt_changed_flags* changed);

// Accept bytes synchronously. NULL out discards new replies; otherwise drain
// reply_remaining before yielding the stream. Retire on PT_FAULTED, never retry.
PT_API pt_status __cdecl pt_surface_write(pt_surface* surface, const uint8_t* data, size_t len,
    uint8_t* reply_buf, size_t reply_cap, pt_write_result* out, pt_changed_flags* changed);
// Row and paste buffers are not NUL terminated. On PT_BUFFER_TOO_SMALL,
// out_len gives the exact required size. NULL with zero capacity probes it.
PT_API pt_status __cdecl pt_surface_read_row_utf8(const pt_surface* surface, uint32_t row,
    uint8_t* out_buf, size_t cap, size_t* out_len);

PT_API pt_status __cdecl pt_surface_drain_replies(pt_surface* surface,
    uint8_t* reply_buf, size_t reply_cap, pt_write_result* out);

PT_API pt_status __cdecl pt_surface_resize(pt_surface* surface, uint32_t cols, uint32_t rows,
    uint32_t cell_width_px, uint32_t cell_height_px, pt_changed_flags* changed);
// Reset retires undrained replies as well as the old emulator state.
PT_API pt_status __cdecl pt_surface_reset(pt_surface* surface, pt_changed_flags* changed);

enum {
#define PT_KEY(name, code) PT_KEY_##name = code,
#include "KeyCodes.inc"
#undef PT_KEY
};
enum { PT_PRESS, PT_REPEAT, PT_RELEASE };
enum {
    PT_SHIFT = 1, PT_CTRL = 2, PT_ALT = 4, PT_SUPER = 8, PT_CAPS_LOCK = 16, PT_NUM_LOCK = 32,
    PT_RIGHT_SHIFT = 64, PT_RIGHT_CTRL = 128, PT_RIGHT_ALT = 256, PT_RIGHT_SUPER = 512
};

enum {
    PT_KEY_FLAG_EXTENDED = 1, PT_KEY_FLAG_COMPOSING = 2, PT_KEY_FLAG_HAS_UNICODE_CHAR = 4,
    PT_KEY_FLAG_ALLOW_WIN32_INPUT = 8, PT_KEY_FLAG_COMPOSED_TEXT = 16, PT_KEY_FLAG_ALT_NUMPAD_CANDIDATE = 32
};
enum {
    PT_KEY_OUTCOME_SCROLL_TO_BOTTOM = 1,
    PT_KEY_OUTCOME_ALT_NUMPAD = 2, // No bytes; defer to Windows Alt+Numpad composition.
    PT_KEY_OUTCOME_SUPPRESSED_REPEAT = 4
};

typedef struct pt_key_event {
    uint32_t code, action, unshifted_codepoint;
    uint16_t mods, consumed_mods;
    const uint8_t* utf8;
    size_t utf8_len;
    uint16_t virtual_key, scan_code, unicode_char, flags;
} pt_key_event;

typedef struct pt_key_result {
    size_t written; // Exact required size on PT_BUFFER_TOO_SMALL.
    uint32_t outcome, _reserved;
} pt_key_result;

// Key and paste encoding produce no bytes outside LIVE. A retry samples modes anew.
PT_API pt_status __cdecl pt_surface_encode_key(const pt_surface* surface, const pt_key_event* key,
    uint8_t* out_buf, size_t cap, pt_key_result* out);

// PT_REJECTED writes nothing. Pass confirmed=1 only for the same text after consent.
PT_API pt_status __cdecl pt_surface_encode_paste(const pt_surface* surface, const uint8_t* utf8,
    size_t len, uint8_t confirmed, uint8_t* out_buf, size_t cap, size_t* out_len);

#ifdef __cplusplus
}
#endif
