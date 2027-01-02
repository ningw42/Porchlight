#pragma once
#include "Native.h"
#include <span>
#include <vector>

// Immutable after acceptance. Only the current surface and an in-flight draw own it.
struct Preedit {
    std::vector<uint32_t> scalars;
    std::vector<pt_preedit_clause> clauses;
    uint32_t selectionStart, selectionEnd, caret;
    bool interim;

    explicit Preedit(const pt_preedit& input);
};

// One visible row of whole owners, shared by painting and UTF-16 range queries.
struct PreeditLayout {
    struct Owner {
        uint32_t start, end;
        Columns cells;
        std::span<const uint32_t> scalars;
        uint32_t style{PT_CLAUSE_INPUT};
        bool interim{};
    };
    const pt_text_basis& basis;
    uint32_t caret;
    std::vector<Owner> owners;

    PreeditLayout(const pt_text_basis& basis, const Preedit& input);
    pt_text_extent measure(uint32_t start, uint32_t end) const;
};

std::string encodeCommitUtf8(const uint16_t* text, uint32_t length);
