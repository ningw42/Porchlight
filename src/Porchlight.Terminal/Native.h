#pragma once
#define PT_BUILD
#include "Porchlight.Terminal.h"
#include "Images.h"
#include "Links.h"
#include <ghostty/vt/render.h>
#include <mutex>

struct Checkpoint;
struct Preedit;

inline constexpr uint16_t knownModifiers = PT_SHIFT | PT_CTRL | PT_ALT | PT_SUPER | PT_CAPS_LOCK | PT_NUM_LOCK |
    PT_RIGHT_SHIFT | PT_RIGHT_CTRL | PT_RIGHT_ALT | PT_RIGHT_SUPER;

inline constexpr uint32_t maxTargetDimension = 16384;

inline bool validViewport(const pt_viewport& vp)
{
    return vp.width_px && vp.width_px <= maxTargetDimension && vp.height_px && vp.height_px <= maxTargetDimension &&
        vp.scale_x > 0 && vp.scale_x <= 16 && vp.scale_y > 0 && vp.scale_y <= 16;
}

struct FrameStamp {
    uint64_t surfaceId{}, revision{};
    bool operator==(const FrameStamp&) const = default;
};

// Keeps Ghostty's render state stable through submission, not the VT stream.
struct RenderSnapshot {
    std::unique_lock<std::mutex> rendering;
    std::shared_ptr<const Checkpoint> checkpoint;
    ImageFrame images;
    FrameStamp stamp;
    pt_text_basis text{};
    GhosttyCursorStyle cursorStyle{};
    std::shared_ptr<const Preedit> preedit;
    LinkTable links;
    LinkRange underline;
    void submitted(pt_surface* surface);
    GhosttyRenderState render{}; // null for held and unchanged frames
    CellGeometry geometry{};
    GhosttyColorRgb selectionColor{};
    uint64_t gridWidth{}, gridHeight{};
    bool focused{};

    RenderSnapshot(pt_surface* surface, uint32_t kind, uint32_t flags, FrameStamp displayed, pt_frame& frame);
};

inline void check(GhosttyResult result)
{
    switch (result) {
    case GHOSTTY_SUCCESS: return;
    case GHOSTTY_OUT_OF_MEMORY: throw PT_OUT_OF_MEMORY;
    case GHOSTTY_INVALID_VALUE: throw PT_INVALID_ARG;
    case GHOSTTY_OUT_OF_SPACE: throw PT_BUFFER_TOO_SMALL;
    default: throw PT_INTERNAL;
    }
}

template<typename F>
pt_status boundary(F operation, pt_layout_result* layout = nullptr) noexcept
{
    try {
        operation();
        return PT_OK;
    } catch (decltype(PT_OK) status) {
        return status;
    } catch (HRESULT hr) {
        if (layout) layout->graphics_hr = hr;
        return PT_RENDER_FAILED;
    } catch (const std::bad_alloc&) {
        return PT_OUT_OF_MEMORY;
    } catch (...) {
        return PT_INTERNAL;
    }
}
