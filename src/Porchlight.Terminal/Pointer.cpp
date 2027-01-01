#include "Pointer.h"
#include <ghostty/vt/formatter.h>
#include <algorithm>
#include <bit>
#include <cmath>
#include <memory>
#include <string_view>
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

static auto selectionFormatter(GhosttyTerminal terminal, const GhosttySelection& range)
{
    GhosttyFormatter formatter{};
    check(ghostty_formatter_terminal_new(nullptr, &formatter, terminal));
    std::unique_ptr<GhosttyFormatterImpl, decltype(&ghostty_formatter_free)> owner(formatter, ghostty_formatter_free);
    const auto plain = GHOSTTY_FORMATTER_FORMAT_PLAIN;
    const bool trim = true, unwrap = !range.rectangle;
    check(ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_EMIT, &plain));
    check(ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_TRIM, &trim));
    check(ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_UNWRAP, &unwrap));
    check(ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_SELECTION, &range));
    return owner;
}

void selection::read(GhosttyTerminal terminal, uint8_t* buffer, size_t cap, size_t* length)
{
    GhosttySelection range{};
    if (!current(terminal, range)) return;
    auto formatter = selectionFormatter(terminal, range);
    check(ghostty_formatter_format_buf(formatter.get(), buffer, cap, length));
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
    auto terminal = grid.terminal;
    const GhosttySurfacePosition point{event.x_px, event.y_px};
    if (!active() && event.action != PT_POINTER_BEGIN) return;
    GhosttyGridRef ref{};
    if (event.action == PT_POINTER_BEGIN) {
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
    } else if (event.action == PT_POINTER_UPDATE && !(event.buttons & PT_BUTTON_LEFT)) {
        const bool inside = grid.contains(point);
        if (inside) check(ghostty_terminal_grid_ref(terminal, grid.cell(point), &ref));
        set(release, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REF, inside ? &ref : nullptr);
        auto status = ghostty_selection_gesture_event(gesture, terminal, release, nullptr);
        if (status != GHOSTTY_NO_VALUE) check(status);
        ghostty_tracked_grid_ref_free(std::exchange(anchor, nullptr));
    } else {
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
    }
    result.effects = PT_POINTER_HANDLED;
}

bool PointerGrid::targeted(const pt_pointer_event& event) const
{
    return matchesMapping(event) && contains({event.x_px, event.y_px});
}

bool PointerGrid::matchesMapping(const pt_pointer_event& event) const
{
    return !state.render_hold &&
        (!event.mapping_epoch || event.mapping_epoch == state.mapping_epoch) &&
        (!(event.flags & PT_POINTER_FLAG_CHECK_SCROLL_OFFSET) || event.presented_scroll_offset == state.scroll_offset);
}

bool PointerInteraction::validEvent(const pt_pointer_event& e)
{
    constexpr auto buttons = PT_BUTTON_LEFT | PT_BUTTON_MIDDLE | PT_BUTTON_RIGHT | PT_BUTTON_X1 | PT_BUTTON_X2;
    constexpr auto clipboardFlags = PT_POINTER_FLAG_ALLOW_COPY | PT_POINTER_FLAG_ALLOW_PASTE | PT_POINTER_FLAG_COPY_ON_SELECTION;
    const bool links = e.flags & PT_POINTER_FLAG_ALLOW_LINK;
    if (links && (!e.mapping_epoch || !e.presented_revision || !(e.flags & PT_POINTER_FLAG_CHECK_SCROLL_OFFSET) ||
        (e.action != PT_POINTER_BEGIN && e.action != PT_POINTER_UPDATE && e.action != PT_POINTER_HOVER))) return false;
    if (!links && e.presented_revision) return false;
    if ((e.flags & PT_POINTER_FLAG_LINK_ONLY) && (!links || (e.action != PT_POINTER_HOVER &&
        (e.action != PT_POINTER_BEGIN || e.buttons != PT_BUTTON_LEFT)))) return false;
    if ((e.flags & clipboardFlags) && e.action != PT_POINTER_BEGIN && e.action != PT_POINTER_UPDATE) return false;
    if (!std::isfinite(e.x_px) || !std::isfinite(e.y_px) || (e.buttons & ~buttons)) return false;
    if (e.mods & ~knownModifiers) return false;
    if (e.presented_scroll_offset && !(e.flags & PT_POINTER_FLAG_CHECK_SCROLL_OFFSET)) return false;
    if (e.action != PT_POINTER_BEGIN && (e.time_ns || e.repeat_interval_ns || e.repeat_width_px || e.repeat_height_px))
        return false;
    if (e.action != PT_POINTER_WHEEL && (e.wheel_delta || e.wheel_lines || (e.flags & PT_POINTER_FLAG_HORIZONTAL)))
        return false;
    switch (e.action) {
    case PT_POINTER_BEGIN: return std::has_single_bit(e.buttons);
    case PT_POINTER_UPDATE: return links || !(e.flags & PT_POINTER_FLAG_CHECK_SCROLL_OFFSET);
    case PT_POINTER_WHEEL:
    case PT_POINTER_HOVER: return !e.buttons;
    case PT_POINTER_EXIT:
    case PT_POINTER_AUTOSCROLL_TICK:
    case PT_POINTER_SYNC:
    case PT_POINTER_DISCARD_FRAME:
    case PT_POINTER_CANCEL: return !e.buttons && !e.flags;
    default: return false;
    }
}

bool PointerGrid::canReport(const pt_pointer_event& event) const
{
    return (event.flags & PT_POINTER_FLAG_ALLOW_REPORT) && state.phase == PT_PHASE_LIVE && state.viewport_active;
}

bool MouseMode::x10Tracking() const
{
    // Only mode 9 strips Ctrl: button 0 in SGR (including pixels), 32
    // in URxvt, or a literal space after CSI M in both byte formats.
    std::string_view bytes(reinterpret_cast<const char*>(press.data()), press.size());
    return bytes.starts_with("\x1b[<0;") || bytes.starts_with("\x1b[32;") || bytes.starts_with("\x1b[M ");
}

MouseEncoder::~MouseEncoder()
{
    ghostty_mouse_event_free(input);
    ghostty_mouse_encoder_free(encoder);
}

void MouseEncoder::initialize(bool trackLastCell)
{
    check(ghostty_mouse_encoder_new(nullptr, &encoder));
    check(ghostty_mouse_event_new(nullptr, &input));
    check(ghostty_mouse_encoder_set(encoder, GHOSTTY_MOUSE_ENCODER_OPT_TRACK_LAST_CELL, &trackLastCell));
}

void MouseEncoder::reset()
{
    check(ghostty_mouse_encoder_reset(encoder));
    lastCell = false;
}

void MouseEncoder::sync(GhosttyTerminal terminal, const GhosttyMouseEncoderSize& size)
{
    check(ghostty_mouse_encoder_set_from_terminal(encoder, terminal));
    check(ghostty_mouse_encoder_set(encoder, GHOSTTY_MOUSE_ENCODER_OPT_SIZE, &size));
}

size_t MouseEncoder::encode(GhosttyMouseAction action, GhosttyMouseButton button, bool held, GhosttyMods mods,
    GhosttyMousePosition position, std::span<uint8_t> bytes)
{
    check(ghostty_mouse_encoder_set(encoder, GHOSTTY_MOUSE_ENCODER_OPT_ANY_BUTTON_PRESSED, &held));
    check(ghostty_mouse_event_set_action(input, action));
    check(button == GHOSTTY_MOUSE_BUTTON_UNKNOWN ? ghostty_mouse_event_clear_button(input) :
        ghostty_mouse_event_set_button(input, button));
    check(ghostty_mouse_event_set_mods(input, mods));
    check(ghostty_mouse_event_set_position(input, position));
    size_t count{};
    auto status = ghostty_mouse_encoder_encode(encoder, input, bytes.data(), bytes.size(), &count);
    if (status == GHOSTTY_OUT_OF_SPACE || count > bytes.size()) throw PT_INTERNAL;
    check(status);
    if (count) lastCell = true;
    return count;
}

MouseMode MouseEncoder::probe(GhosttyTerminal terminal)
{
    // Column 96 distinguishes raw 0x80 from UTF-8 C2 80. Position and Ctrl
    // distinguish the other formats and X10. Motion separates 1000/1002/1003.
    sync(terminal, {sizeof(GhosttyMouseEncoderSize), 128 * 8, 2 * 16, 8, 16});
    MouseMode next;
    if (encode(GHOSTTY_MOUSE_ACTION_PRESS, GHOSTTY_MOUSE_BUTTON_LEFT, true, GHOSTTY_MODS_CTRL, {764, 8}, next.press)) {
        uint8_t scratch[24];
        next.drag = encode(GHOSTTY_MOUSE_ACTION_MOTION, GHOSTTY_MOUSE_BUTTON_LEFT, true, 0, {12, 8}, scratch) != 0;
        next.hover = encode(GHOSTTY_MOUSE_ACTION_MOTION, GHOSTTY_MOUSE_BUTTON_UNKNOWN, false, 0, {20, 8}, scratch) != 0;
    }
    return next;
}

void PointerInteraction::initialize()
{
    local.initialize();
    probe.initialize(false);
    live.initialize(true);
}

void PointerInteraction::cancelApplication()
{
    chord = {};
    carry.clearApplication();
    live.reset();
}

void PointerInteraction::cancel(GhosttyTerminal terminal)
{
    links.cancel();
    local.reset(terminal);
    localChord = false;
    cancelApplication();
    carry.resetLocal();
}

static bool alternateScroll(GhosttyTerminal terminal)
{
    GhosttyTerminalModeConfig config{GHOSTTY_MODE_MOUSE_ALTERNATE_SCROLL, false};
    check(ghostty_terminal_get(terminal, GHOSTTY_TERMINAL_DATA_MODE, &config));
    return config.value;
}

void PointerInteraction::observe(GhosttyTerminal terminal)
{
    if (chord.observed || live.hasLastCell() || carry.pending()) sampleMode(terminal);
}

void PointerInteraction::observeLinkPress(GhosttyTerminal terminal, const pt_state& state)
{
    if (links.active()) links.observe(terminal, state);
}

void PointerInteraction::observeState(GhosttyTerminal terminal, const pt_state& before, const pt_state& next)
{
    if (before.viewport_active && !next.viewport_active) cancelApplication();
    if (next.scroll_offset != before.scroll_offset) links.cancel();
    else links.observe(terminal, next);
    carry.discardOutwardRemainder(next);
}

void PointerInteraction::captureLinks(GhosttyTerminal terminal, const pt_state& state, RenderSnapshot& snapshot) const
{
    snapshot.underline = links.capture(terminal, state, snapshot.links);
}

void PointerInteraction::sampleMode(GhosttyTerminal terminal)
{
    if (carry.hasAlternate() && !alternateScroll(terminal)) carry.clearAlternate();
    auto next = probe.probe(terminal);
    if (mode != next) {
        cancelApplication();
        // Only an idle local wheel can change routes under a mode switch.
        if (!local.active() && !localChord) carry.resetLocal();
        mode = next;
    }
}

// All transitions in a physical snapshot share one position and one packet.
struct MousePacket {
    MouseEncoder& live;
    const MouseMode& mode;
    const pt_pointer_event& event;
    pt_pointer_result& result;
    GhosttyMousePosition position;
    bool safe;

    bool append(GhosttyMouseAction action, GhosttyMouseButton button)
    {
        if (!safe && action != GHOSTTY_MOUSE_ACTION_RELEASE) return false;
        if (button >= GHOSTTY_MOUSE_BUTTON_EIGHT && (mode.legacyFormat() || mode.x10Tracking())) return false;
        auto space = std::span(result.bytes).subspan(result.byte_count);
        auto count = live.encode(action, button, event.buttons != 0, GhosttyMods(event.mods), position, space);
        if (!count) return false;
        if (mode.legacyFormat() && std::ranges::any_of(space.first(count), [](uint8_t byte) { return byte > 0x7f; }))
            throw PT_INTERNAL;
        result.byte_count += uint16_t(count);
        result.copies = 1;
        return true;
    }
};

MousePacket PointerInteraction::prepare(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result)
{
    const auto& state = grid.state;
    if (!state.cell_width_px || !state.cell_height_px) throw PT_INTERNAL;
    live.sync(grid.terminal, {sizeof(GhosttyMouseEncoderSize), grid.width, grid.height, state.cell_width_px, state.cell_height_px});
    result.effects = PT_POINTER_HANDLED;
    if (!mode.legacyFormat()) return {live, mode, event, result, {float(event.x_px), float(event.y_px)}, true};

    // ConPTY decodes input as UTF-8. Clamp each axis in double precision,
    // then use cell centers so 759.99999 cannot round up to column 96.
    auto cell = grid.cell({event.x_px, event.y_px}).value.coordinate;
    if (cell.x >= 95 || cell.y >= 95) return {live, mode, event, result, chord.lastSafe, false};
    GhosttyMousePosition position{float((cell.x + 0.5) * state.cell_width_px), float((cell.y + 0.5) * state.cell_height_px)};
    if (chord.observed || event.action == PT_POINTER_BEGIN) chord.lastSafe = position;
    return {live, mode, event, result, position, true};
}

void MouseChord::update(MousePacket packet)
{
    const auto current = packet.event.buttons;
    constexpr GhosttyMouseButton buttons[]{GHOSTTY_MOUSE_BUTTON_LEFT, GHOSTTY_MOUSE_BUTTON_MIDDLE,
        GHOSTTY_MOUSE_BUTTON_RIGHT, GHOSTTY_MOUSE_BUTTON_EIGHT, GHOSTTY_MOUSE_BUTTON_NINE};
    const auto released = observed & ~current;
    const auto pressed = current & ~observed;
    for (uint8_t bit = PT_BUTTON_LEFT; bit <= PT_BUTTON_X2; bit <<= 1) {
        if (!(released & reported & bit)) continue;
        packet.append(GHOSTTY_MOUSE_ACTION_RELEASE, buttons[std::countr_zero(bit)]);
        reported &= ~bit;
    }
    for (uint8_t bit = PT_BUTTON_LEFT; bit <= PT_BUTTON_X2; bit <<= 1) {
        if (!(pressed & bit) || !packet.append(GHOSTTY_MOUSE_ACTION_PRESS, buttons[std::countr_zero(bit)])) continue;
        reported |= bit;
        auto it = std::ranges::find(recent, bit);
        std::rotate(recent.begin(), it, it + 1);
    }
    if (!released && !pressed && reported) {
        auto it = std::ranges::find_if(recent, [&](uint8_t bit) { return reported & bit; });
        packet.append(GHOSTTY_MOUSE_ACTION_MOTION, buttons[std::countr_zero(*it)]);
    }
    // A filtered first press never acquires capture. Once captured, keep it
    // even when only filtered buttons remain; those must never become hover.
    if (!current || (!observed && !reported)) *this = {};
    else observed = current;
}

void PointerInteraction::takeRequest(uint32_t kind, uint8_t* buffer, size_t cap, size_t* length, uint32_t* disposition)
{
    auto& pending = kind == PT_REQUEST_LINK ? pendingLink : pendingCopy;
    if (pending.empty()) return;
    *length = pending.size();
    if (cap < *length) throw PT_BUFFER_TOO_SMALL;
    memcpy(buffer, pending.data(), *length);
    *disposition = PT_REQUEST_TEXT;
    std::string().swap(pending);
}

void PointerInteraction::routeClipboard(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result)
{
    const bool right = event.action == PT_POINTER_BEGIN && event.buttons == PT_BUTTON_RIGHT;
    const bool automatic = event.flags & PT_POINTER_FLAG_COPY_ON_SELECTION;
    const bool canCopy = event.flags & PT_POINTER_FLAG_ALLOW_COPY;
    const bool canPaste = right && (event.flags & PT_POINTER_FLAG_ALLOW_PASTE) && grid.state.phase == PT_PHASE_LIVE;
    if (!right && (!automatic || !canCopy)) return;
    if (!canCopy && !canPaste) return;

    GhosttySelection range{};
    if ((!right || !automatic) && selection::current(grid.terminal, range)) {
        auto formatter = selectionFormatter(grid.terminal, range);
        size_t length{};
        auto status = ghostty_formatter_format_buf(formatter.get(), nullptr, 0, &length);
        if (status != GHOSTTY_OUT_OF_SPACE) check(status);
        if (length) {
            if (!canCopy) return; // A missing writer must never turn copy into paste.
            std::string text(length, '\0');
            check(ghostty_formatter_format_buf(formatter.get(), reinterpret_cast<uint8_t*>(text.data()), text.size(), &length));
            if (right) result.changed = selection::install(grid.terminal, nullptr);
            pendingCopy = std::move(text);
            result.effects = PT_POINTER_HANDLED | PT_POINTER_COPY;
            return;
        }
    }
    if (canPaste) {
        result.changed = selection::install(grid.terminal, nullptr);
        result.effects = PT_POINTER_HANDLED | PT_POINTER_PASTE;
    }
}

void PointerInteraction::handle(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result)
{
    if (event.action == PT_POINTER_BEGIN || event.action == PT_POINTER_UPDATE || event.action == PT_POINTER_HOVER)
        sampleMode(grid.terminal);
    const bool app = grid.canReport(event) && mode.active() && !(event.mods & PT_SHIFT);
    if (links.active()) {
        if (event.action == PT_POINTER_UPDATE) return links.update(grid, event, result, pendingLink);
        if (event.action == PT_POINTER_EXIT) links.cancel();
        else if (event.action != PT_POINTER_CANCEL) return;
    }
    if (event.action == PT_POINTER_BEGIN || event.action == PT_POINTER_HOVER || event.action == PT_POINTER_EXIT)
        links.clearHover();
    if ((event.flags & PT_POINTER_FLAG_ALLOW_LINK) && (event.action == PT_POINTER_HOVER ||
        (event.action == PT_POINTER_BEGIN && event.buttons == PT_BUTTON_LEFT)) && !local.active() &&
        !chord.observed && !app && (event.mods & PT_CTRL) && !(event.mods & (PT_ALT | PT_SUPER)))
        links.probe(grid, event, result);
    if ((event.flags & PT_POINTER_FLAG_LINK_ONLY) || (result.effects & PT_POINTER_HANDLED)) return;
    switch (event.action) {
    case PT_POINTER_CANCEL:
        discardRequests();
        cancel(grid.terminal);
        break;
    case PT_POINTER_EXIT:
        // Leaving the panel is not a button release. Reconcile on re-entry.
        if (!local.active() && !chord.observed) live.reset();
        break;
    case PT_POINTER_BEGIN:
        localChord = false;
        if (chord.observed) return;
        if (!grid.targeted(event)) {
            if (local.active()) local.reset(grid.terminal);
            return;
        }
        if (app && !local.active()) {
            chord.update(prepare(grid, event, result));
            if (chord.observed) {
                local.reset(grid.terminal);
                result.changed = selection::install(grid.terminal, nullptr);
            }
        } else if (event.buttons == PT_BUTTON_LEFT) local.handle(grid, event, result);
        else if (event.buttons == PT_BUTTON_RIGHT && !local.active()) {
            localChord = true;
            routeClipboard(grid, event, result);
        }
        break;
    case PT_POINTER_HOVER:
        localChord = false;
        if (app && mode.hover && !local.active() && !chord.observed && grid.targeted(event)) {
            prepare(grid, event, result).append(GHOSTTY_MOUSE_ACTION_MOTION, GHOSTTY_MOUSE_BUTTON_UNKNOWN);
        }
        break;
    case PT_POINTER_UPDATE:
        if (localChord) {
            localChord = event.buttons != 0;
            break;
        }
        if (chord.observed) {
            if (!grid.canReport(event)) cancelApplication();
            else chord.update(prepare(grid, event, result));
            break;
        }
        [[fallthrough]];
    case PT_POINTER_AUTOSCROLL_TICK:
        local.handle(grid, event, result);
        if (event.action == PT_POINTER_UPDATE && (result.effects & PT_POINTER_HANDLED) && !local.active()) {
            localChord = event.buttons != 0;
            routeClipboard(grid, event, result);
        }
        break;
    }
}

void PointerInteraction::levels(const PointerGrid& grid, pt_pointer_result& result) const
{
    if (links.highlight().end) result.effects |= PT_POINTER_LINK_HOVER;
    if (chord.observed || links.active()) result.effects |= PT_POINTER_CAPTURE;
    if (local.active()) {
        result.effects |= PT_POINTER_CAPTURE;
        result.autoscroll_interval_ms = local.autoscrollIntervalMs(grid);
        if (result.autoscroll_interval_ms) result.effects |= PT_POINTER_AUTOSCROLL;
    }
    result.mapping_epoch = grid.state.mapping_epoch;
}

namespace {
    int64_t accumulate(int64_t remainder, int64_t delta)
    {
        if ((remainder < 0 && delta > 0) || (remainder > 0 && delta < 0)) return delta;
        return remainder + delta;
    }

    int64_t detents(int64_t& remainder, int32_t delta)
    {
        const auto units = accumulate(remainder, delta);
        const auto steps = units / 120;
        if (std::abs(steps) > PT_POINTER_MAX_COPIES) throw PT_INVALID_ARG;
        remainder = units % 120;
        return steps;
    }
}

int64_t WheelCarry::appDetents(int32_t delta, bool horizontal)
{
    const auto steps = detents(horizontal ? appHorizontal : appVertical, delta);
    resetLocal();
    clearAlternate();
    return steps;
}

int64_t WheelCarry::alternateDetents(int32_t delta)
{
    const auto steps = detents(alternateVertical, delta);
    resetLocal();
    appVertical = appHorizontal = 0;
    return steps;
}

int64_t PointerInteraction::wheel(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result)
{
    if (links.active()) {
        links.cancel();
        result.effects = PT_POINTER_HANDLED;
        return 0;
    }
    sampleMode(grid.terminal);
    const auto& state = grid.state;
    const bool horizontal = event.flags & PT_POINTER_FLAG_HORIZONTAL;
    const bool zoom = (event.mods & (PT_CTRL | PT_SHIFT)) == PT_CTRL;
    if (chord.observed && !grid.canReport(event)) {
        cancelApplication();
        return 0;
    }
    const bool app = !local.active() && !localChord && grid.canReport(event) && (chord.observed || !(event.mods & PT_SHIFT));
    if (app && mode.active()) {
        if (mode.x10Tracking()) {
            if (!zoom) {
                carry.resetLocal();
                result.effects = PT_POINTER_HANDLED;
            }
            return 0;
        }
        if (!grid.targeted(event)) return 0;
        // Validate the burst before touching the result or last safe cell.
        // Filtered legacy samples neither contribute to nor consume a detent.
        auto next = carry;
        const auto steps = next.appDetents(event.wheel_delta, horizontal);
        auto packet = prepare(grid, event, result);
        if (!packet.safe) {
            carry.resetLocal(); // The route changed even though no app units were accepted.
            return 0;
        }
        carry = next;
        if (!steps) return 0;
        auto button = horizontal ? (steps > 0 ? GHOSTTY_MOUSE_BUTTON_SEVEN : GHOSTTY_MOUSE_BUTTON_SIX) :
                                   (steps > 0 ? GHOSTTY_MOUSE_BUTTON_FOUR : GHOSTTY_MOUSE_BUTTON_FIVE);
        if (packet.append(GHOSTTY_MOUSE_ACTION_PRESS, button)) result.copies = uint16_t(std::abs(steps));
        return 0;
    }
    if ((!local.active() && zoom) || horizontal) return 0;
    if (app && state.active_screen == PT_ALTERNATE && alternateScroll(grid.terminal)) {
        const auto steps = carry.alternateDetents(event.wheel_delta);
        result.effects = PT_POINTER_HANDLED;
        if (steps) {
            result.bytes[0] = 0x1b;
            result.bytes[1] = (state.input_modes & PT_DECCKM) ? 'O' : '[';
            result.bytes[2] = steps > 0 ? 'A' : 'B';
            result.byte_count = 3;
            result.copies = uint16_t(std::abs(steps));
        }
        return 0;
    }
    return carry.localScroll(state, event, result);
}

int64_t WheelCarry::localScroll(const pt_state& state, const pt_pointer_event& event, pt_pointer_result& result)
{
    clearApplication();
    if (wheelLines != event.wheel_lines) localVertical = 0;
    wheelLines = event.wheel_lines;
    if (wheelLines && state.active_screen == PT_PRIMARY) result.effects = PT_POINTER_HANDLED;
    if (!result.effects || state.total_rows == state.visible_rows) {
        localVertical = 0;
        return 0;
    }
    // One detent is 120 units; the page sentinel also saturates at visible rows.
    const auto lines = std::min<uint64_t>(wheelLines, state.visible_rows);
    const auto units = accumulate(localVertical, int64_t(lines) * event.wheel_delta);
    localVertical = units % 120;
    discardOutwardRemainder(state);
    return -(units / 120);
}

void WheelCarry::discardOutwardRemainder(const pt_state& state)
{
    if ((localVertical > 0 && !state.scroll_offset) || (localVertical < 0 && state.viewport_active))
        localVertical = 0;
}
