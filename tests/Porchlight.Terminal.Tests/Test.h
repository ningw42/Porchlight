#pragma once
#include "Porchlight.Terminal.h"
#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <string>
#include <string_view>
#include <vector>

// Avoid the interactive Windows CRT assert dialog on headless builders.
#undef assert
#define assert(test) do { if (!(test)) { std::fprintf(stderr, "Line %d: %s\n", __LINE__, #test); std::exit(1); } } while (0)

inline std::vector<uint32_t> readPixels(pt_target* target, const pt_frame& frame)
{
    std::vector<uint32_t> pixels(size_t(frame.viewport.width_px) * frame.viewport.height_px);
    size_t len;
    assert(pt_target_read_bgra(target, nullptr, 0, 0, &len) == PT_BUFFER_TOO_SMALL && len == pixels.size() * 4);
    assert(pt_target_read_bgra(target, reinterpret_cast<uint8_t*>(pixels.data()), len, 0, &len) == PT_OK);
    for (auto pixel : pixels) assert((pixel >> 24) == 255);
    return pixels;
}

inline std::string numberedHistory(size_t padding = 0)
{
    std::string history;
    for (int i = 1; i <= 2100; ++i) {
        char line[32];
        std::snprintf(line, sizeof line, "%04d-", i);
        history += line;
        history.append(padding, 'x');
        history += "abcdefgWRAPPED\r\n";
    }
    return history;
}

struct Snapshot {
    std::string bytes;
    size_t ready;

    explicit Snapshot(std::string_view vt, const pt_config& config = {})
    {
        auto data = reinterpret_cast<const uint8_t*>(vt.data());
        pt_snapshot_info info{};
        assert(pt_snapshot_from_vt(&config, data, vt.size(), nullptr, 0, &info) == PT_BUFFER_TOO_SMALL);
        assert(info.total_len && !info.ready_len);
        bytes.resize(info.total_len);
        auto buffer = reinterpret_cast<uint8_t*>(bytes.data());
        assert(pt_snapshot_from_vt(&config, data, vt.size(), buffer, bytes.size(), &info) == PT_OK);
        assert(info.total_len == bytes.size() && info.ready_len && info.ready_len < info.total_len);
        ready = info.ready_len;
    }
};

// Base64-encoded 1x1 opaque red RGBA PNG.
inline constexpr char redPng[] =
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP4z8DwHwAFAAH/VscvDQAAAABJRU5ErkJggg==";

inline pt_surface* openSurface(const pt_config* config = nullptr, uint32_t source = PT_SOURCE_EMPTY)
{
    pt_surface* surface;
    assert(pt_surface_create(config, &surface) == PT_OK);
    assert(pt_surface_begin(surface, source, nullptr) == PT_OK);
    return surface;
}

inline const uint16_t* units(std::wstring_view text)
{
    return reinterpret_cast<const uint16_t*>(text.data());
}

inline pt_preedit preview(std::wstring_view text)
{
    auto length = uint32_t(text.size());
    return {units(text), nullptr, length, 0, length, length};
}

inline pt_state stateOf(pt_surface* s)
{
    pt_state state{};
    assert(pt_surface_get_state(s, &state) == PT_OK);
    return state;
}

inline void applyDefaultsWithSelection(pt_surface* s, pt_rgb color)
{
    pt_appearance appearance{.custom_selection = 1, .selection = color};
    assert(pt_surface_set_appearance(s, &appearance, nullptr) == PT_OK);
}

struct CellPoint { uint32_t col, row; };

// Drag from the left half of the first cell to the right half of the last.
inline void selectCells(pt_surface* s, CellPoint first, CellPoint last, bool rectangle = false)
{
    auto state = stateOf(s);
    pt_pointer_event event{.x_px = (first.col + 0.1) * state.cell_width_px, .y_px = (first.row + 0.5) * state.cell_height_px,
        .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT};
    if (rectangle) event.mods = PT_ALT;
    pt_pointer_result result;
    assert(pt_surface_pointer(s, &event, &result) == PT_OK && (result.effects & PT_POINTER_CAPTURE));
    event.x_px = (last.col + 0.9) * state.cell_width_px;
    event.y_px = (last.row + 0.5) * state.cell_height_px;
    event.action = PT_POINTER_UPDATE;
    assert(pt_surface_pointer(s, &event, &result) == PT_OK);
    event.buttons = 0;
    assert(pt_surface_pointer(s, &event, &result) == PT_OK && stateOf(s).has_selection);
}

inline std::string selectionText(pt_surface* s)
{
    uint8_t bytes[256];
    size_t len;
    assert(pt_surface_read_selection_utf8(s, bytes, sizeof bytes, &len) == PT_OK);
    return {reinterpret_cast<char*>(bytes), len};
}

inline std::string rowText(pt_surface* s, uint32_t row)
{
    uint8_t bytes[256];
    size_t len;
    assert(pt_surface_read_row_utf8(s, row, bytes, sizeof bytes, &len) == PT_OK);
    return {reinterpret_cast<char*>(bytes), len};
}

inline pt_status write(pt_surface* s, std::string_view bytes, pt_write_result* result = nullptr,
                       uint8_t* buffer = nullptr, size_t capacity = 0, pt_changed_flags* changed = nullptr)
{
    return pt_surface_write(s, reinterpret_cast<const uint8_t*>(bytes.data()), bytes.size(), buffer, capacity, result, changed);
}

// Stop at the next published record without assuming a snapshot wire size.
inline std::string_view advanceRecord(pt_surface* s, std::string_view bytes)
{
    auto offset = stateOf(s).snapshot_bytes;
    do {
        assert(!bytes.empty() && write(s, bytes.substr(0, 1)) == PT_OK);
        bytes.remove_prefix(1);
    } while (stateOf(s).snapshot_bytes == offset);
    assert(stateOf(s).phase == PT_PHASE_READY);
    return bytes;
}

inline std::string replies(pt_surface* s, std::string_view bytes)
{
    pt_write_result result{};
    uint8_t buffer[512];
    assert(write(s, bytes, &result, buffer, sizeof buffer) == PT_OK && !result.reply_remaining);
    return {reinterpret_cast<char*>(buffer), result.reply_len};
}
