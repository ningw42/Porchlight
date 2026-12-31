#include "Pointer.h"
#include <ghostty/vt/formatter.h>
#include <algorithm>
#include <cmath>
#include <memory>
#include <utility>

bool selection::current(GhosttyTerminal terminal, GhosttySelection& out)
{
    auto status = ghostty_terminal_get(terminal, GHOSTTY_TERMINAL_DATA_SELECTION, &out);
    if (status == GHOSTTY_NO_VALUE) return false;
    check(status);
    return true;
}

pt_changed_flags selection::install(GhosttyTerminal terminal, const GhosttySelection* next)
{
    GhosttySelection previous{};
    if (current(terminal, previous)) {
        if (next) {
            bool equal;
            check(ghostty_terminal_selection_equal(terminal, &previous, next, &equal));
            if (equal) return 0;
        }
    } else if (!next) return 0;
    check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_SELECTION, next));
    return PT_CHANGED_SELECTION;
}

void selection::read(GhosttyTerminal terminal, uint8_t* buffer, size_t cap, size_t* length)
{
    GhosttySelection range{};
    if (!current(terminal, range)) return;
    GhosttyFormatter formatter{};
    check(ghostty_formatter_terminal_new(nullptr, &formatter, terminal));
    std::unique_ptr<GhosttyFormatterImpl, decltype(&ghostty_formatter_free)> owner(formatter, ghostty_formatter_free);
    const auto plain = GHOSTTY_FORMATTER_FORMAT_PLAIN;
    const bool trim = true, unwrap = !range.rectangle;
    check(ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_EMIT, &plain));
    check(ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_TRIM, &trim));
    check(ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_UNWRAP, &unwrap));
    check(ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_SELECTION, &range));
    check(ghostty_formatter_format_buf(formatter, buffer, cap, length));
}

void SelectionGesture::initialize()
{
    check(ghostty_selection_gesture_new(nullptr, &gesture));
    check(ghostty_selection_gesture_event_new(nullptr, &press, GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_PRESS));
    check(ghostty_selection_gesture_event_new(nullptr, &drag, GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_DRAG));
    check(ghostty_selection_gesture_event_new(nullptr, &release, GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_RELEASE));
    check(ghostty_selection_gesture_event_new(nullptr, &tick, GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_AUTOSCROLL_TICK));
}

void SelectionGesture::destroy(GhosttyTerminal terminal)
{
    ghostty_tracked_grid_ref_free(anchor);
    ghostty_selection_gesture_free(gesture, terminal);
    for (auto event : {press, drag, release, tick}) ghostty_selection_gesture_event_free(event);
}

void SelectionGesture::reset(GhosttyTerminal terminal)
{
    ghostty_tracked_grid_ref_free(std::exchange(anchor, nullptr));
    ghostty_selection_gesture_reset(gesture, terminal);
    lastTime = 0;
}

bool SelectionGesture::valid(GhosttyTerminal terminal) const
{
    // Ghostty 1.1.0's gesture anchor checks screen identity, not page eviction.
    if (!active()) return true;
    GhosttyGridRef ref{};
    return ghostty_tracked_grid_ref_has_value(anchor) &&
        ghostty_selection_gesture_get(gesture, terminal, GHOSTTY_SELECTION_GESTURE_DATA_ANCHOR, &ref) == GHOSTTY_SUCCESS;
}

PointerGrid::PointerGrid(GhosttyTerminal vt, const pt_state& snapshot, const pt_viewport& viewport) :
    terminal(vt), state(snapshot), width(state.cols * state.cell_width_px), height(state.rows * state.cell_height_px),
    panelWidth(viewport.width_px ? viewport.width_px : width), panelHeight(viewport.height_px ? viewport.height_px : height),
    scaleY(viewport.height_px ? viewport.scale_y : 1) {}

GhosttySelectionGestureAutoscroll PointerGrid::direction(double y) const
{
    const double band = std::min(panelHeight / 2., std::max(2., 4 * scaleY));
    if (y < band) return GHOSTTY_SELECTION_GESTURE_AUTOSCROLL_UP;
    if (y >= panelHeight - band) return GHOSTTY_SELECTION_GESTURE_AUTOSCROLL_DOWN;
    return GHOSTTY_SELECTION_GESTURE_AUTOSCROLL_NONE;
}

GhosttySurfacePosition PointerGrid::dragPosition(GhosttySurfacePosition p) const
{
    // 1.1.0 tests y <= 1 before y > height - 1. A downward drag must
    // clear both thresholds even when the panel is only one pixel high.
    auto edge = direction(p.y);
    if (edge == GHOSTTY_SELECTION_GESTURE_AUTOSCROLL_UP) p.y = std::min(p.y, 0.);
    if (edge == GHOSTTY_SELECTION_GESTURE_AUTOSCROLL_DOWN) p.y = std::max({p.y, double(panelHeight), 2.});
    return p;
}

bool PointerGrid::contains(GhosttySurfacePosition p) const
{
    return p.x >= 0 && p.x < std::min(width, panelWidth) && p.y >= 0 && p.y < std::min(height, panelHeight);
}

GhosttyPoint PointerGrid::cell(GhosttySurfacePosition p) const
{
    auto x = std::clamp(std::floor(p.x / state.cell_width_px), 0., state.cols - 1.);
    auto y = std::clamp(std::floor(p.y / state.cell_height_px), 0., state.rows - 1.);
    return {GHOSTTY_POINT_TAG_VIEWPORT, {{uint16_t(x), uint32_t(y)}}};
}

namespace {
    void set(GhosttySelectionGestureEvent event, GhosttySelectionGestureEventOption option, const void* value)
    {
        check(ghostty_selection_gesture_event_set(event, option, value));
    }
}

uint32_t SelectionGesture::autoscrollIntervalMs(const PointerGrid& grid) const
{
    const auto& state = grid.state;
    GhosttySelectionGestureAutoscroll direction{};
    check(ghostty_selection_gesture_get(gesture, grid.terminal, GHOSTTY_SELECTION_GESTURE_DATA_AUTOSCROLL, &direction));
    if (direction == GHOSTTY_SELECTION_GESTURE_AUTOSCROLL_NONE ||
        (direction == GHOSTTY_SELECTION_GESTURE_AUTOSCROLL_UP ? !state.scroll_offset : state.viewport_active)) return 0;
    const double outside = std::max({0., -position.y, position.y - grid.panelHeight}) / grid.scaleY;
    // One row per tick, accelerating with distance in DIPs, not device pixels.
    return uint32_t(std::max(12., 80. / (1 + outside / 24.)));
}

bool SelectionGesture::dragged(GhosttyTerminal terminal) const
{
    // Capture starts on press, but neither a wheel nor a tick may start a drag.
    bool value{};
    check(ghostty_selection_gesture_get(gesture, terminal, GHOSTTY_SELECTION_GESTURE_DATA_DRAGGED, &value));
    return value;
}

pt_changed_flags SelectionGesture::followScroll(const PointerGrid& grid)
{
    return dragged(grid.terminal) ? extend(grid, drag) : 0;
}

pt_changed_flags SelectionGesture::extend(const PointerGrid& grid, GhosttySelectionGestureEvent input)
{
    auto terminal = grid.terminal;
    auto hit = grid.cell(position);
    auto point = grid.dragPosition(position);
    if (input == tick) {
        // Ghostty scrolls first and resolves this coordinate against the new viewport.
        set(input, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_VIEWPORT, &hit.value.coordinate);
    } else {
        GhosttyGridRef ref{};
        check(ghostty_terminal_grid_ref(terminal, hit, &ref));
        set(input, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REF, &ref);
    }
    GhosttySelectionGestureGeometry geometry{grid.state.cols, grid.state.cell_width_px, 0, grid.panelHeight};
    set(input, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_POSITION, &point);
    set(input, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_GEOMETRY, &geometry);
    set(input, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_RECTANGLE, &rectangle);
    GhosttySelection range{};
    auto status = ghostty_selection_gesture_event(gesture, terminal, input, &range);
    if (status == GHOSTTY_NO_VALUE) return 0;
    check(status);
    return selection::install(terminal, &range);
}

void SelectionGesture::handle(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result)
{
    const auto& state = grid.state;
    auto terminal = grid.terminal;
    const GhosttySurfacePosition point{event.x_px, event.y_px};
    if (!active() && event.action != PT_POINTER_PRESS) return;
    GhosttyGridRef ref{};
    switch (event.action) {
    case PT_POINTER_PRESS: {
        if (!grid.contains(point) || state.render_hold || (event.mapping_epoch && event.mapping_epoch != state.mapping_epoch) ||
            ((event.flags & PT_POINTER_FLAG_CHECK_SCROLL_OFFSET) && event.presented_scroll_offset != state.scroll_offset)) {
            if (active()) reset(terminal);
            return;
        }
        position = point;
        auto hit = grid.cell(point);
        // Ghostty tests radial distance from the first click. Windows also bounds
        // each axis independently relative to the preceding click.
        double dx = event.repeat_width_px / 2., dy = event.repeat_height_px / 2.;
        double radius = std::hypot(dx, dy);
        if (active() || !lastTime || !event.time_ns || event.time_ns < lastTime ||
            std::abs(lastPress.x - point.x) > dx || std::abs(lastPress.y - point.y) > dy) reset(terminal);
        rectangle = (event.mods & PT_ALT) != 0;
        lastPress = point;
        lastTime = event.time_ns;
        check(ghostty_terminal_grid_ref_track(terminal, hit, &anchor));
        check(ghostty_terminal_grid_ref(terminal, hit, &ref));
        set(press, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REF, &ref);
        set(press, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_POSITION, &point);
        set(press, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_TIME_NS, lastTime ? &lastTime : nullptr);
        set(press, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REPEAT_INTERVAL_NS, &event.repeat_interval_ns);
        set(press, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REPEAT_DISTANCE, &radius);
        GhosttySelection range{};
        auto status = ghostty_selection_gesture_event(gesture, terminal, press, &range);
        if (status != GHOSTTY_NO_VALUE) check(status);
        result.changed = selection::install(terminal, status == GHOSTTY_SUCCESS ? &range : nullptr);
        break;
    }
    case PT_POINTER_MOVE:
    case PT_POINTER_AUTOSCROLL_TICK: {
        // A tick scrolls in the previous direction *before* it processes its
        // coordinates. Treat a band crossing as movement, not another scroll.
        auto input = drag;
        if (event.action == PT_POINTER_AUTOSCROLL_TICK) {
            if (!dragged(terminal)) return;
            if (grid.direction(position.y) == grid.direction(point.y)) {
                if (!autoscrollIntervalMs(grid)) return;
                input = tick;
            }
        }
        position = point;
        result.changed = extend(grid, input);
        break;
    }
    case PT_POINTER_RELEASE: {
        const bool inside = grid.contains(point);
        if (inside) check(ghostty_terminal_grid_ref(terminal, grid.cell(point), &ref));
        set(release, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REF, inside ? &ref : nullptr);
        auto status = ghostty_selection_gesture_event(gesture, terminal, release, nullptr);
        if (status != GHOSTTY_NO_VALUE) check(status);
        ghostty_tracked_grid_ref_free(std::exchange(anchor, nullptr));
        break;
    }
    default: return;
    }
    result.effects = PT_POINTER_HANDLED;
}
