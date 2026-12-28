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
       PT_DEVICE_LOST, PT_RENDER_FAILED };
enum { PT_CURSOR_BLOCK, PT_CURSOR_BAR, PT_CURSOR_UNDERLINE, PT_CURSOR_BLOCK_HOLLOW };

typedef struct pt_config {
    uint32_t cols, rows; // Zero defaults to 80 columns, 30 rows.
    uint8_t disable_scrollback, default_cursor_style;
} pt_config;

enum { PT_PRIMARY, PT_ALTERNATE };
enum {
    PT_DECCKM = 1, PT_DECKPAM = 2, PT_BRACKETED_PASTE = 4,
    PT_FOCUS_REPORTING = 8, PT_MOUSE_TRACKING = 16, PT_WIN32_INPUT = 32
};

typedef struct pt_state {
    uint16_t cols, rows, cursor_col, cursor_row;
    uint8_t cursor_visible, cursor_pending_wrap, active_screen, render_hold;
    uint32_t kitty_keyboard_flags, input_modes;
    uint32_t cell_width_px, cell_height_px;
    uint64_t total_rows, scroll_offset, revision;
} pt_state;

PT_API uint32_t __cdecl pt_abi_version(void);
PT_API const char* __cdecl pt_result_string(pt_status status);
PT_API pt_status __cdecl pt_surface_create(const pt_config* config, pt_surface** out);
// Join all calls before destroy. Clears the owning pointer; NULL is harmless.
PT_API void __cdecl pt_surface_destroy(pt_surface** surface);
PT_API pt_status __cdecl pt_surface_get_state(const pt_surface* surface, pt_state* out);

typedef uint32_t pt_changed_flags;
enum {
    PT_CHANGED_FRAME = 1, PT_CHANGED_CURSOR = 2, PT_CHANGED_GRID_SIZE = 4,
    PT_CHANGED_SCROLLBAR = 8, PT_CHANGED_MODES = 16,
    PT_CHANGED_EVENTS = 32, PT_CHANGED_CLIPBOARD_WRITE = 64,
    PT_CHANGED_CELL_SIZE = 128, PT_CHANGED_STATE = 256
};

typedef struct pt_viewport {
    uint32_t width_px, height_px;
    float scale_x, scale_y;
} pt_viewport;

enum { PT_TARGET_COMPOSITION, PT_TARGET_OFFSCREEN };
enum { PT_DRIVER_AUTO, PT_DRIVER_WARP };
enum { PT_DRAW_FORCE = 1 };
enum { PT_FRAME_UNCHANGED, PT_FRAME_DRAWN, PT_FRAME_HELD };

typedef struct pt_frame {
    pt_state state;
    pt_viewport viewport;
    void* bind_swap_chain; // Borrowed IDXGISwapChain*, only on first successful composition submission.
    uint32_t outcome;
    int32_t graphics_hr;
} pt_frame;

PT_API pt_status __cdecl pt_target_create(uint32_t kind, uint32_t driver, pt_target** out);
PT_API void __cdecl pt_target_destroy(pt_target** target);
PT_API pt_status __cdecl pt_target_draw(pt_target* target, pt_surface* surface, uint32_t flags, pt_frame* out);
// Top-down, opaque BGRA8. Zero stride selects tightly packed rows.
PT_API pt_status __cdecl pt_target_read_bgra(pt_target* target, uint8_t* out_buf, size_t cap,
    uint32_t stride_bytes, size_t* out_len);

PT_API pt_status __cdecl pt_surface_set_viewport(pt_surface* surface, const pt_viewport* viewport, pt_changed_flags* changed);
PT_API pt_status __cdecl pt_surface_set_focused(pt_surface* surface, uint8_t focused, pt_changed_flags* changed);

typedef struct pt_write_result {
    size_t reply_len, reply_remaining;
} pt_write_result;

// Accept bytes synchronously. NULL out discards new replies; otherwise drain
// reply_remaining before yielding the stream. Retire on PT_FAULTED, never retry.
PT_API pt_status __cdecl pt_surface_write(pt_surface* surface, const uint8_t* data, size_t len,
    uint8_t* reply_buf, size_t reply_cap, pt_write_result* out, pt_changed_flags* changed);
// Row and encoder buffers are not NUL terminated. On PT_BUFFER_TOO_SMALL,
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

typedef struct pt_key_event {
    uint32_t code, action, unshifted_codepoint;
    uint16_t mods, consumed_mods;
    const uint8_t* utf8;
    size_t utf8_len;
    uint16_t virtual_key, scan_code, unicode_char;
    uint8_t extended, composing, has_unicode_char, allow_win32_input;
} pt_key_event;

PT_API pt_status __cdecl pt_surface_encode_key(const pt_surface* surface, const pt_key_event* key,
    uint8_t* out_buf, size_t cap, size_t* out_len);

PT_API pt_status __cdecl pt_surface_encode_paste(const pt_surface* surface, const uint8_t* utf8,
    size_t len, uint8_t* out_buf, size_t cap, size_t* out_len);

#ifdef __cplusplus
}
#endif
