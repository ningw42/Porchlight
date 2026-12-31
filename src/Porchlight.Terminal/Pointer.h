#pragma once
#include "Native.h"
#include <ghostty/vt/terminal.h>
#include <ghostty/vt/grid_ref_tracked.h>

namespace selection {
    bool current(GhosttyTerminal terminal, GhosttySelection& out);
    pt_changed_flags install(GhosttyTerminal terminal, const GhosttySelection* next);
    void read(GhosttyTerminal terminal, uint8_t* buffer, size_t cap, size_t* length);
}

// Borrowed only while the surface lock is held. The cell box and panel extent
// come from the same committed layout as the presented frame.
struct PointerGrid {
    GhosttyTerminal terminal;
    const pt_state& state;
    uint32_t width, height, panelWidth, panelHeight;
    double scaleY;

    PointerGrid(GhosttyTerminal vt, const pt_state& snapshot, const pt_viewport& viewport);
    bool contains(GhosttySurfacePosition p) const;
    GhosttyPoint cell(GhosttySurfacePosition p) const;
    GhosttySelectionGestureAutoscroll direction(double y) const;
    GhosttySurfacePosition dragPosition(GhosttySurfacePosition p) const;
};

// Serialized with the terminal. Only the tracked press cell survives mutations;
// the installed selection belongs to the active screen, not to the gesture.
class SelectionGesture {
    GhosttySelectionGesture gesture{};
    GhosttySelectionGestureEvent press{}, drag{}, release{}, tick{};
    GhosttyTrackedGridRef anchor{};
    GhosttySurfacePosition position{}, lastPress{};
    uint64_t lastTime{};
    bool rectangle{};

    bool dragged(GhosttyTerminal terminal) const;
    pt_changed_flags extend(const PointerGrid& grid, GhosttySelectionGestureEvent input);

public:
    void initialize();
    void destroy(GhosttyTerminal terminal);
    void reset(GhosttyTerminal terminal);
    bool valid(GhosttyTerminal terminal) const;
    bool active() const { return anchor != nullptr; }
    uint32_t autoscrollIntervalMs(const PointerGrid& grid) const;
    pt_changed_flags followScroll(const PointerGrid& grid);
    void handle(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result);
};
