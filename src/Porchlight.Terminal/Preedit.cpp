#include "Preedit.h"
#include <ghostty/vt/unicode.h>
#include <algorithm>

namespace {
    void validateText(const uint16_t* text, uint32_t length, std::vector<uint32_t>* scalars = nullptr)
    {
        if ((!text && length) || length > INT_MAX) throw PT_INVALID_ARG;
        if (scalars) scalars->reserve(length);
        for (uint32_t i = 0; i < length; ++i) {
            uint32_t c = text[i];
            if (c < 0x20 || (c >= 0x7f && c <= 0x9f) || IS_LOW_SURROGATE(c)) throw PT_INVALID_ARG;
            if (IS_HIGH_SURROGATE(c)) {
                ++i;
                if (i == length || !IS_LOW_SURROGATE(text[i])) throw PT_INVALID_ARG;
                c = 0x10000 + ((c - 0xd800) << 10) + (text[i] - 0xdc00);
            }
            if (scalars) scalars->push_back(c);
        }
    }

    void validateRange(const pt_preedit& input, uint32_t start, uint32_t end)
    {
        if (start > end || end > input.length || (start < input.length && IS_LOW_SURROGATE(input.text[start])) ||
            (end < input.length && IS_LOW_SURROGATE(input.text[end]))) throw PT_INVALID_ARG;
    }
}

std::string encodeCommitUtf8(const uint16_t* text, uint32_t length)
{
    validateText(text, length);
    auto input = reinterpret_cast<const wchar_t*>(text);
    auto size = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, input, int(length), nullptr, 0, nullptr, nullptr);
    if (!size) throw PT_INVALID_ARG;
    std::string bytes(size, '\0');
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, input, int(length), bytes.data(), size, nullptr, nullptr))
        throw PT_INVALID_ARG;
    return bytes;
}

Preedit::Preedit(const pt_preedit& input) : selectionStart(input.selection_start), selectionEnd(input.selection_end),
    caret(input.active_end == PT_ACTIVE_START ? selectionStart : selectionEnd), interim(input.interim != 0)
{
    validateText(input.text, input.length, &scalars);
    validateRange(input, selectionStart, selectionEnd);
    if (input.active_end > PT_ACTIVE_NONE || input.interim > 1 ||
        (interim && (input.active_end != PT_ACTIVE_NONE || selectionStart == selectionEnd)) ||
        (!input.clauses && input.clause_count) || input.clause_count > input.length) throw PT_INVALID_ARG;
    for (uint32_t i = 0; i < input.clause_count; ++i) {
        const auto& clause = input.clauses[i];
        validateRange(input, clause.start, clause.end);
        if (clause.start == clause.end || clause.style > PT_CLAUSE_FIXED ||
            (i && clause.start < clauses.back().end)) throw PT_INVALID_ARG;
        clauses.push_back(clause);
    }
}

PreeditLayout::PreeditLayout(const pt_text_basis& b, const Preedit& input) : basis(b), caret(input.caret)
{
    if (!(b.flags & PT_TEXT_HAS_POSITION)) return;
    std::span<const uint32_t> remaining(input.scalars);
    uint32_t offset = 0, width = 0;
    while (!remaining.empty()) {
        uint8_t cells;
        size_t count = 1;
        if (b.flags & PT_TEXT_GRAPHEME_CLUSTERING)
            count = ghostty_unicode_grapheme_width(remaining.data(), remaining.size(), &cells);
        else cells = ghostty_unicode_codepoint_width(remaining.front());
        auto cluster = remaining.first(count);
        auto start = offset;
        for (auto c : cluster) offset += c > 0xffff ? 2 : 1;
        if (!cells && !owners.empty()) {
            auto& last = owners.back();
            last.end = offset;
            last.scalars = {last.scalars.data(), last.scalars.size() + count};
        } else {
            if (!cells) cells = 1;
            owners.push_back({start, offset, {0, cells}, cluster});
            width += cells;
        }
        remaining = remaining.subspan(count);
    }
    auto column = std::min<uint32_t>(b.column, b.cols - 1);
    if (width <= b.cols) {
        column = std::min(column, b.cols - width);
    } else {
        // Place the active owner (or the whole interim block when possible),
        // then fill to the left and right without cutting a wide cell.
        auto first = std::ranges::find_if(owners, [&](const Owner& owner) {
            if (!input.interim) return owner.end > input.caret;
            return owner.end > input.selectionStart && owner.start < input.selectionEnd && owner.cells.count <= b.cols;
        });
        if ((input.interim && first == owners.end()) ||
            (first != owners.end() && first->start < input.caret && first->cells.count > b.cols)) {
            // No selected owner fits, or the caret is inside an unfittable owner.
            owners.clear();
            return;
        }
        auto last = first;
        uint32_t space = b.cols;
        while (last != owners.end() && (last == first || last->start < input.caret) && last->cells.count <= space)
            space -= (last++)->cells.count;
        while (first != owners.begin() && (first - 1)->cells.count <= space) space -= (--first)->cells.count;
        while (last != owners.end() && last->cells.count <= space) space -= (last++)->cells.count;
        auto visible = size_t(last - first);
        owners.erase(owners.begin(), first);
        owners.resize(visible);
        column = 0;
    }
    auto clause = input.clauses.begin();
    for (auto& owner : owners) {
        while (clause != input.clauses.end() && clause->end <= owner.start) ++clause;
        if (clause != input.clauses.end() && clause->start < owner.end) owner.style = clause->style;
        owner.interim = input.interim && input.selectionStart < owner.end && owner.start < input.selectionEnd;
        owner.cells.first = column;
        column += owner.cells.count;
    }
}

pt_text_extent PreeditLayout::measure(uint32_t start, uint32_t end) const
{
    const auto& b = basis;
    constexpr pt_text_extent invisible{.clipped = 1};
    if (!(b.flags & PT_TEXT_HAS_POSITION)) return invisible;
    auto gridWidth = b.cols * b.cell_width_px;
    auto top = b.row * b.cell_height_px;
    auto bottom = std::min(b.viewport.height_px, top + b.cell_height_px);
    if (top >= bottom) return invisible;
    uint32_t left, right;
    bool clipped = bottom - top < b.cell_height_px;
    if (start == end) {
        uint32_t col = std::min<uint32_t>(b.column, b.cols - 1);
        if (owners.empty()) {
            // A grid narrower than a single wide owner can show only the active caret.
            if (start != caret) return invisible;
        } else {
            if (start < owners.front().start || start > owners.back().end) return invisible;
            auto next = std::ranges::find_if(owners, [=](auto& owner) { return owner.start >= start; });
            col = next == owners.end() ? owners.back().cells.first + owners.back().cells.count : next->cells.first;
        }
        // Clamp to the encoded grid first. A narrower viewport clips the bar, never moves it.
        auto bar = std::clamp(b.bar_width_px, 1u, gridWidth);
        left = std::min(col * b.cell_width_px, gridWidth - bar);
        right = left + bar;
    } else {
        auto first = std::ranges::find_if(owners, [=](auto& owner) { return owner.end > start; });
        if (first == owners.end() || first->start >= end) return invisible;
        auto last = first;
        while (last + 1 != owners.end() && (last + 1)->start < end) ++last;
        left = first->cells.first * b.cell_width_px;
        right = (last->cells.first + last->cells.count) * b.cell_width_px;
        clipped |= first->start > start || last->end < end;
    }
    if (left >= b.viewport.width_px) return invisible;
    clipped |= right > b.viewport.width_px;
    right = std::min(right, b.viewport.width_px);
    return {int32_t(left), int32_t(top), int32_t(right), int32_t(bottom), clipped};
}

pt_status __cdecl pt_text_measure(const pt_text_basis* b, uint64_t reset_epoch, uint64_t preedit_revision,
    const pt_preedit* preedit, uint32_t start, uint32_t end, pt_text_extent* out)
{
    if (out) *out = {};
    if (!b || !out) return PT_INVALID_ARG;
    if (!b->revision || b->reset_epoch != reset_epoch || b->preedit_revision != preedit_revision ||
        bool(b->flags & PT_TEXT_PREEDIT_ACTIVE) != bool(preedit) || !b->cols || !b->rows ||
        !validViewport(b->viewport) || !b->cell_width_px || !b->cell_height_px ||
        b->cell_width_px > uint32_t(INT_MAX) / b->cols || b->cell_height_px > uint32_t(INT_MAX) / b->rows ||
        ((b->flags & PT_TEXT_HAS_POSITION) && b->row >= b->rows)) return PT_INVALID_STATE;
    return boundary([&] {
        const pt_preedit idle{};
        const auto& input = preedit ? *preedit : idle;
        Preedit snapshot(input);
        validateRange(input, start, end);
        *out = PreeditLayout(*b, snapshot).measure(start, end);
    });
}
