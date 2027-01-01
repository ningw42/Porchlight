#include "Pointer.h"
#include <algorithm>
#include <optional>
#include <utility>

namespace {
    constexpr size_t maxSpans = 4096, maxBytes = 1024 * 1024;

    GhosttyGridRef refAt(GhosttyTerminal terminal, GhosttyPointCoordinate cell)
    {
        GhosttyGridRef ref{};
        check(ghostty_terminal_grid_ref(terminal, {GHOSTTY_POINT_TAG_VIEWPORT, {.coordinate = cell}}, &ref));
        return ref;
    }

    GhosttyCellWide width(const GhosttyGridRef& ref)
    {
        GhosttyCell cell;
        GhosttyCellWide wide;
        check(ghostty_grid_ref_cell(&ref, &cell));
        check(ghostty_cell_get(cell, GHOSTTY_CELL_DATA_WIDE, &wide));
        return wide;
    }

    // An explicit but malformed URI still occupies the cell. Only absence is a miss.
    bool readUri(const GhosttyGridRef& ref, std::string& uri)
    {
        size_t size{};
        auto status = ghostty_grid_ref_hyperlink_uri(&ref, nullptr, 0, &size);
        if (status != GHOSTTY_OUT_OF_SPACE) check(status);
        if (size > maxBytes) throw PT_BUFFER_TOO_SMALL;
        uri.resize(size);
        if (!size) return false;
        check(ghostty_grid_ref_hyperlink_uri(&ref, reinterpret_cast<uint8_t*>(uri.data()), size, &size));
        if (uri.find('\0') != std::string::npos ||
            !MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, uri.data(), int(size), nullptr, 0)) uri.clear();
        return true;
    }

    std::optional<std::string> liveUri(GhosttyTerminal terminal, GhosttyPointCoordinate cell)
    {
        auto ref = refAt(terminal, cell);
        if (width(ref) == GHOSTTY_CELL_WIDE_SPACER_TAIL && cell.x) {
            --cell.x;
            ref = refAt(terminal, cell);
        }
        std::string uri;
        if (!readUri(ref, uri)) return std::nullopt;
        return uri;
    }

    uint32_t indexOf(const pt_state& state, GhosttyPointCoordinate cell)
    {
        return cell.y * state.cols + cell.x;
    }
}

void LinkTable::capture(GhosttyTerminal terminal, const pt_state& state) noexcept try
{
    size_t bytes = 0;
    std::string uri;
    for (uint32_t y = 0; y < state.rows; ++y) {
        auto first = refAt(terminal, {0, y});
        GhosttyRow row;
        bool links, continues;
        check(ghostty_grid_ref_row(&first, &row));
        check(ghostty_row_get(row, GHOSTTY_ROW_DATA_HYPERLINK, &links));
        if (!links) continue;
        check(ghostty_row_get(row, GHOSTTY_ROW_DATA_WRAP_CONTINUATION, &continues));
        for (uint32_t x = 0; x < state.cols;) {
            auto ref = refAt(terminal, {uint16_t(x), y});
            auto start = y * state.cols + x;
            x += width(ref) == GHOSTTY_CELL_WIDE_WIDE ? 2 : 1;
            if (!readUri(ref, uri)) continue;
            auto end = y * state.cols + x;
            if ((continues || start != y * state.cols) && !spans.empty() &&
                spans.back().end == start && spans.back().uri == uri) {
                spans.back().end = end;
                continue;
            }
            bytes += uri.size();
            if (spans.size() == maxSpans || bytes > maxBytes) throw PT_BUFFER_TOO_SMALL;
            spans.push_back({start, end, uri});
        }
    }
    revision = state.revision;
    mappingEpoch = state.mapping_epoch;
    scrollOffset = state.scroll_offset;
} catch (...) {
    // Link evidence is optional. Never keep a partial table or fail a draw for it.
    spans.clear();
}

bool LinkTable::matches(const pt_pointer_event& event) const
{
    return revision && revision == event.presented_revision && mappingEpoch == event.mapping_epoch &&
        scrollOffset == event.presented_scroll_offset;
}

const LinkSpan* LinkTable::at(uint32_t cell) const
{
    auto it = std::ranges::upper_bound(spans, cell, {}, &LinkSpan::end);
    return it != spans.end() && it->first <= cell ? &*it : nullptr;
}

LinkInteraction::~LinkInteraction() { cancel(); }

void LinkInteraction::cancel()
{
    ghostty_tracked_grid_ref_free(std::exchange(anchor, nullptr));
    std::string().swap(target);
    hover = {};
}

void LinkInteraction::discardFrame()
{
    cancel();
    candidate = {.generation = candidate.generation + 1};
}

LinkRange LinkInteraction::capture(GhosttyTerminal terminal, const pt_state& state, LinkTable& frame) const
{
    frame.generation = candidate.generation;
    frame.capture(terminal, state);
    if (!hover.end) return {};
    auto span = frame.at(hover.first);
    return span && *span == hover ? hover : LinkRange{};
}

void LinkInteraction::submitted(LinkTable&& frame)
{
    if (candidate.generation == frame.generation) candidate = std::move(frame);
}

void LinkInteraction::observe(GhosttyTerminal terminal, const pt_state& state) try
{
    if (hover.end) {
        auto span = candidate.at(indexOf(state, hovered));
        if (state.render_hold || !span || span->uri != liveUri(terminal, hovered)) hover = {};
    }
    if (!active()) return;
    GhosttyPointCoordinate current{};
    if (state.render_hold || ghostty_tracked_grid_ref_point(anchor, GHOSTTY_POINT_TAG_VIEWPORT, &current) != GHOSTTY_SUCCESS ||
        current.x != pressed.x || current.y != pressed.y || liveUri(terminal, current) != target) cancel();
} catch (...) { cancel(); }

void LinkInteraction::probe(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result) try
{
    // An unverified candidate is consumed. Only a real miss can fall through to focus/selection.
    const bool press = event.action == PT_POINTER_BEGIN;
    if (press) result.effects = PT_POINTER_HANDLED;
    if (!grid.matchesMapping(event) || !candidate.matches(event)) return;
    if (!grid.contains({event.x_px, event.y_px})) {
        result.effects = 0;
        return;
    }
    auto hit = grid.cell({event.x_px, event.y_px});
    auto cell = hit.value.coordinate;
    auto span = candidate.at(indexOf(grid.state, cell));
    auto uri = liveUri(grid.terminal, cell);
    if (!span && !uri) result.effects = 0;
    if (!span || span->uri.empty() || uri != span->uri) return;
    if (!press) {
        hovered = cell;
        hover = *span;
        return;
    }
    check(ghostty_terminal_grid_ref_track(grid.terminal, hit, &anchor));
    pressed = cell;
    target = std::move(*uri);
} catch (...) { cancel(); }

void LinkInteraction::update(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result,
    std::string& pending)
{
    result.effects = PT_POINTER_HANDLED;
    auto cell = grid.cell({event.x_px, event.y_px}).value.coordinate;
    if (grid.targeted(event) && cell.x == pressed.x && cell.y == pressed.y) {
        if (event.buttons == PT_BUTTON_LEFT) return;
        auto span = candidate.at(indexOf(grid.state, cell));
        observe(grid.terminal, grid.state);
        if (active() && !event.buttons && (event.flags & PT_POINTER_FLAG_ALLOW_LINK) &&
            candidate.matches(event) && span && span->uri == target) {
            pending = std::move(target);
            result.effects |= PT_POINTER_LINK;
        }
    }
    cancel();
}
