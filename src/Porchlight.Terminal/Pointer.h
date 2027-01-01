#pragma once
#include "Native.h"
#include <ghostty/vt/terminal.h>
#include <ghostty/vt/grid_ref_tracked.h>
extern "C" {
#include <ghostty/vt/mouse.h>
}
#include <array>
#include <span>
#include <string>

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
    bool matchesMapping(const pt_pointer_event& event) const;
    bool targeted(const pt_pointer_event& event) const;
    bool canReport(const pt_pointer_event& event) const;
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

// Ghostty 1.1.0 can retain individual DEC mode bits after resetting the
// effective family. Only the isolated encoder sees the synthetic events.
struct MouseMode {
    std::array<uint8_t, 24> press{};
    bool drag{}, hover{};
    bool operator==(const MouseMode&) const = default;
    bool active() const { return press[0] != 0; }
    bool legacyFormat() const { return press[4] == 0x80; } // CSI M, button, raw column 96 (not UTF-8 C2 80).
    bool x10Tracking() const;
};

class MouseEncoder {
    GhosttyMouseEncoder encoder{};
    GhosttyMouseEvent input{};
    bool lastCell{};

public:
    ~MouseEncoder();
    bool hasLastCell() const { return lastCell; }
    void initialize(bool trackLastCell);
    void reset();
    void sync(GhosttyTerminal terminal, const GhosttyMouseEncoderSize& size);
    size_t encode(GhosttyMouseAction action, GhosttyMouseButton button, bool held, GhosttyMods mods,
        GhosttyMousePosition position, std::span<uint8_t> bytes);
    MouseMode probe(GhosttyTerminal terminal);
};

struct MousePacket;

struct MouseChord {
    uint8_t observed{}, reported{};
    std::array<uint8_t, 5> recent{PT_BUTTON_LEFT, PT_BUTTON_MIDDLE, PT_BUTTON_RIGHT, PT_BUTTON_X1, PT_BUTTON_X2};
    GhosttyMousePosition lastSafe{};

    void update(MousePacket packet);
};

class WheelCarry {
    uint32_t wheelLines{};
    int64_t localVertical{}, appVertical{}, appHorizontal{}, alternateVertical{};

public:
    bool pending() const { return localVertical || appVertical || appHorizontal || alternateVertical; }
    bool hasAlternate() const { return alternateVertical != 0; }
    void clearAlternate() { alternateVertical = 0; }
    void clearApplication() { appVertical = appHorizontal = alternateVertical = 0; }
    void resetLocal() { wheelLines = 0; localVertical = 0; }
    int64_t appDetents(int32_t delta, bool horizontal);
    int64_t alternateDetents(int32_t delta);
    void discardOutwardRemainder(const pt_state& state);
    int64_t localScroll(const pt_state& state, const pt_pointer_event& event, pt_pointer_result& result);
};

// All transient pointer state belongs to one surface, under its state lock.
class PointerInteraction {
    SelectionGesture local;
    LinkInteraction links;
    MouseEncoder probe, live;
    MouseMode mode;
    MouseChord chord;
    WheelCarry carry;
    std::string pendingCopy, pendingLink;
    bool localChord{}; // Local buttons still down after a one-shot action or left release.

    void routeClipboard(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result);

    void sampleMode(GhosttyTerminal terminal);
    MousePacket prepare(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result);

public:
    void observeLinkPress(GhosttyTerminal terminal, const pt_state& state);
    void observeState(GhosttyTerminal terminal, const pt_state& before, const pt_state& next);
    void captureLinks(GhosttyTerminal terminal, const pt_state& state, RenderSnapshot& snapshot) const;
    void submitted(LinkTable&& frame) { links.submitted(std::move(frame)); }
    LinkRange linkHighlight() const { return links.highlight(); }
    void discardFrame() { discardLink(); links.discardFrame(); }
    void discardLink() { std::string().swap(pendingLink); }
    void discardRequests() { std::string().swap(pendingCopy); discardLink(); }
    void takeRequest(uint32_t kind, uint8_t* buffer, size_t cap, size_t* length, uint32_t* disposition);
    static bool validEvent(const pt_pointer_event& event);
    void initialize();
    void observe(GhosttyTerminal terminal);
    void cancelApplication();
    void destroy(GhosttyTerminal terminal) { local.destroy(terminal); }
    void cancel(GhosttyTerminal terminal);
    bool valid(GhosttyTerminal terminal) const { return local.valid(terminal); }
    void resetLocalWheel() { carry.resetLocal(); }
    pt_changed_flags followScroll(const PointerGrid& grid) { return local.active() ? local.followScroll(grid) : 0; }
    int64_t wheel(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result);
    void handle(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result);
    void levels(const PointerGrid& grid, pt_pointer_result& result) const;
};
