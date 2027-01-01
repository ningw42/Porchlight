#pragma once
#include "Porchlight.Terminal.h"
#include <ghostty/vt/grid_ref_tracked.h>
#include <string>
#include <vector>

struct PointerGrid;

// Row-major viewport cells, joined across soft wraps only.
struct LinkRange {
    uint32_t first{}, end{};
    bool operator==(const LinkRange&) const = default;
    bool contains(uint32_t cell) const { return first <= cell && cell < end; }
};

struct LinkSpan : LinkRange {
    std::string uri;
};

struct LinkTable {
    uint64_t revision{}, generation{}, scrollOffset{};
    uint32_t mappingEpoch{};
    std::vector<LinkSpan> spans;

    void capture(GhosttyTerminal terminal, const pt_state& state) noexcept;
    bool matches(const pt_pointer_event& event) const;
    const LinkSpan* at(uint32_t cell) const;
};

class LinkInteraction {
    GhosttyTrackedGridRef anchor{};
    GhosttyPointCoordinate pressed{}, hovered{};
    std::string target;
    LinkTable candidate;
    LinkRange hover;

public:
    ~LinkInteraction();
    bool active() const { return anchor != nullptr; }
    void cancel();
    void discardFrame();
    LinkRange capture(GhosttyTerminal terminal, const pt_state& state, LinkTable& frame) const;
    void submitted(LinkTable&& frame);
    LinkRange highlight() const { return hover; }
    void clearHover() { hover = {}; }
    void observe(GhosttyTerminal terminal, const pt_state& state);
    void probe(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result);
    void update(const PointerGrid& grid, const pt_pointer_event& event, pt_pointer_result& result, std::string& pending);
};
