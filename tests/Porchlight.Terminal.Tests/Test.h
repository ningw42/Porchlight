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

inline pt_state stateOf(pt_surface* s)
{
    pt_state state{};
    assert(pt_surface_get_state(s, &state) == PT_OK);
    return state;
}

inline pt_status write(pt_surface* s, std::string_view bytes, pt_write_result* result = nullptr,
                       uint8_t* buffer = nullptr, size_t capacity = 0, pt_changed_flags* changed = nullptr)
{
    return pt_surface_write(s, reinterpret_cast<const uint8_t*>(bytes.data()), bytes.size(), buffer, capacity, result, changed);
}
