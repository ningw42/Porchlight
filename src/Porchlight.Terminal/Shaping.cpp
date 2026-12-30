#include "ColorGlyphs.h"
#include "Fonts.h"
#include <algorithm>
#include <numeric>
#include <optional>

namespace text {
    namespace {
        // DirectWrite measures in vertical pixels relative to the baseline. RTL
        // offsets run leftwards from the right edge of the glyph's advance box.
        D2D1_RECT_F envelope(std::vector<Glyphs>& parts)
        {
            D2D1_RECT_F ink{};
            float x = 0;
            for (auto& part : parts) {
                DWRITE_FONT_METRICS font;
                part.face->GetMetrics(&font);
                float unit = part.em / font.designUnitsPerEm;
                std::vector<DWRITE_GLYPH_METRICS> metrics(part.indices.size());
                checkHR(part.face->GetDesignGlyphMetrics(part.indices.data(), UINT32(metrics.size()), metrics.data()));
                bool rtl = part.level & 1;
                float width = std::accumulate(part.advances.begin(), part.advances.end(), 0.f);
                part.origin.x = rtl ? x + width : x;
                float pen = part.origin.x;
                D2D1_RECT_F partInk{};
                for (size_t i = 0; i < metrics.size(); ++i) {
                    auto m = metrics[i];
                    auto offset = part.offsets.empty() ? DWRITE_GLYPH_OFFSET{} : part.offsets[i];
                    // DirectWrite offsets each RTL outline by its nominal width, then steps by the shaped advance.
                    float left = rtl ? pen - offset.advanceOffset - unit * m.advanceWidth : pen + offset.advanceOffset;
                    auto box = designInk(m, unit);
                    include(partInk, {left + box.left, box.top - offset.ascenderOffset,
                        left + box.right, box.bottom - offset.ascenderOffset});
                    pen += rtl ? -part.advances[i] : part.advances[i];
                }
                if (part.detachedMark) {
                    // No cross-font OpenType anchors exist. Align the mark over the
                    // preceding ink without disturbing its vertical or mark-to-mark offsets.
                    float shift = (ink.left + ink.right - partInk.left - partInk.right) / 2;
                    part.origin.x += shift;
                    partInk.left += shift;
                    partInk.right += shift;
                } else x += width;
                include(ink, partInk);
            }
            return ink;
        }

        uint32_t scalar(uint32_t cp)
        {
            return cp > 0x10ffff || (cp >= 0xd800 && cp <= 0xdfff) ? 0xfffd : cp;
        }

        struct Script {
            DWRITE_SCRIPT_ANALYSIS analysis{};
            UINT8 level{};

            bool operator==(const Script& other) const noexcept
            {
                return level == other.level && analysis.script == other.analysis.script &&
                    analysis.shapes == other.analysis.shapes;
            }
        };

        // DirectWrite's synchronous analysis callbacks borrow this segment. Positions
        // are UTF-16 offsets; starts is the only conversion back to grid owners.
        struct Analysis final : IDWriteTextAnalysisSource, IDWriteTextAnalysisSink {
            const std::wstring& text;
            std::vector<Script> scripts;

            Analysis(IDWriteTextAnalyzer* analyzer, const SegmentText& segment) : text(segment.text)
            {
                const auto& starts = segment.starts;
                scripts.resize(text.size());
                checkHR(analyzer->AnalyzeScript(this, 0, starts.back(), this));
                checkHR(analyzer->AnalyzeBidi(this, 0, starts.back(), this));
            }

            UINT32 scriptEnd(UINT32 start, UINT32 limit) const
            {
                auto pos = start + 1;
                while (pos < limit && scripts[pos] == scripts[start]) ++pos;
                return pos;
            }

            HRESULT STDMETHODCALLTYPE QueryInterface(REFIID id, void** out) override
            {
                if (!out) return E_POINTER;
                *out = nullptr;
                if (id == __uuidof(IUnknown) || id == __uuidof(IDWriteTextAnalysisSource))
                    *out = static_cast<IDWriteTextAnalysisSource*>(this);
                else if (id == __uuidof(IDWriteTextAnalysisSink)) *out = static_cast<IDWriteTextAnalysisSink*>(this);
                else return E_NOINTERFACE;
                AddRef();
                return S_OK;
            }
            ULONG STDMETHODCALLTYPE AddRef() override { return 1; }
            ULONG STDMETHODCALLTYPE Release() override { return 1; }
            HRESULT STDMETHODCALLTYPE GetTextAtPosition(UINT32 pos, const WCHAR** value, UINT32* length) override
            {
                *length = pos < text.size() ? UINT32(text.size()) - pos : 0;
                *value = *length ? text.data() + pos : nullptr;
                return S_OK;
            }
            HRESULT STDMETHODCALLTYPE GetTextBeforePosition(UINT32 pos, const WCHAR** value, UINT32* length) override
            {
                *length = pos <= text.size() ? pos : 0;
                *value = *length ? text.data() : nullptr;
                return S_OK;
            }
            DWRITE_READING_DIRECTION STDMETHODCALLTYPE GetParagraphReadingDirection() override
            {
                return DWRITE_READING_DIRECTION_LEFT_TO_RIGHT;
            }
            HRESULT STDMETHODCALLTYPE GetLocaleName(UINT32 pos, UINT32* length, const WCHAR** locale) override
            {
                *length = UINT32(text.size()) - pos;
                *locale = L"";
                return S_OK;
            }
            HRESULT STDMETHODCALLTYPE GetNumberSubstitution(UINT32 pos, UINT32* length, IDWriteNumberSubstitution** sub) override
            {
                *length = UINT32(text.size()) - pos;
                *sub = nullptr;
                return S_OK;
            }
            HRESULT STDMETHODCALLTYPE SetScriptAnalysis(UINT32 pos, UINT32 length, const DWRITE_SCRIPT_ANALYSIS* script) override
            {
                for (auto& s : std::span(scripts).subspan(pos, length)) s.analysis = *script;
                return S_OK;
            }
            HRESULT STDMETHODCALLTYPE SetBidiLevel(UINT32 pos, UINT32 length, UINT8, UINT8 level) override
            {
                for (auto& s : std::span(scripts).subspan(pos, length)) s.level = level;
                return S_OK;
            }
            HRESULT STDMETHODCALLTYPE SetNumberSubstitution(UINT32, UINT32, IDWriteNumberSubstitution*) override { return E_NOTIMPL; }
            HRESULT STDMETHODCALLTYPE SetLineBreakpoints(UINT32, UINT32, const DWRITE_LINE_BREAKPOINT*) override { return E_NOTIMPL; }
        };

        struct Mapping {
            ComPtr<IDWriteFontFace> face;
            float em;
            UINT32 end;
        };

        bool covers(IDWriteFontFace* face, const Cluster& c)
        {
            for (auto value : c.codepoints) {
                UINT32 cp = scalar(value);
                if (cp == 0x200c || cp == 0x200d || (cp >= 0xfe00 && cp <= 0xfe0f)) continue;
                UINT16 index;
                checkHR(face->GetGlyphIndices(&cp, 1, &index));
                if (!index) return false;
            }
            return true;
        }

        ComPtr<IDWriteFontFace> preferredFace(const Fonts& fonts, const TextFallback& fallback,
            const Cluster& cluster, PresentationRequest mode)
        {
            const auto& primary = fonts.primary[cluster.bold][cluster.italic].face;
            if (mode == PresentationRequest::Text && covers(primary.Get(), cluster)) return primary;
            const auto& name = mode == PresentationRequest::Emoji ? fallback.emojiFamily : fallback.symbolFamily;
            if (name.empty()) return {};
            UINT32 index;
            BOOL exists;
            checkHR(fonts.collection->FindFamilyName(name.c_str(), &index, &exists));
            if (!exists) return {};
            ComPtr<IDWriteFontFamily> family;
            ComPtr<IDWriteFont> font;
            ComPtr<IDWriteFontFace> face;
            ComPtr<IDWriteFontFace2> color;
            checkHR(fonts.collection->GetFontFamily(index, family.Put()));
            checkHR(family->GetFirstMatchingFont(fonts.weights[cluster.bold], DWRITE_FONT_STRETCH_NORMAL,
                cluster.italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL, font.Put()));
            checkHR(font->CreateFontFace(face.Put()));
            checkHR(face->QueryInterface(IID_PPV_ARGS(color.Put())));
            if (!!color->IsColorFont() != (mode == PresentationRequest::Emoji) || !covers(face.Get(), cluster)) return {};
            return face;
        }

        void missing(Shaped& owner, const ComPtr<IDWriteFontFace>& primary, float em)
        {
            DWRITE_FONT_METRICS metrics;
            primary->GetMetrics(&metrics);
            UINT16 index = 0;
            DWRITE_GLYPH_METRICS glyph;
            checkHR(primary->GetDesignGlyphMetrics(&index, 1, &glyph));
            owner.parts.push_back({primary, em, {index}, {glyph.advanceWidth * em / metrics.designUnitsPerEm}});
            owner.missing = true;
        }

        // Shape with context, then split *placed* glyphs at grid boundaries. An
        // inseparable substitution is retried without the neighboring owners.
        void place(IDWriteTextAnalyzer* analyzer, const Analysis& source, const Mapping& font,
            UINT32 start, UINT32 end, std::span<const UINT32> starts, std::span<Shaped> owners)
        {
            const auto& script = source.scripts[start];
            const auto text = source.text.data() + start;
            const UINT32 length = end - start;
            const BOOL rtl = script.level & 1;
            std::vector<UINT16> map(length), indices;
            std::vector<DWRITE_SHAPING_TEXT_PROPERTIES> chars(length);
            std::vector<DWRITE_SHAPING_GLYPH_PROPERTIES> props;
            DWRITE_FONT_FEATURE disabled[]{{DWRITE_FONT_FEATURE_TAG_DISCRETIONARY_LIGATURES, 0},
                {DWRITE_FONT_FEATURE_TAG_STANDARD_LIGATURES, 0}, {DWRITE_FONT_FEATURE_TAG_CONTEXTUAL_LIGATURES, 0}};
            const DWRITE_TYPOGRAPHIC_FEATURES features{disabled, UINT32(std::size(disabled))};
            auto settings = &features;
            const UINT32 ranges = owners.size() > 1 ? 1 : 0;
            UINT32 count;
            for (UINT32 capacity = length + length / 2 + 16;; capacity *= 2) {
                indices.resize(capacity);
                props.resize(capacity);
                auto hr = analyzer->GetGlyphs(text, length, font.face.Get(), FALSE, rtl, &script.analysis, nullptr, nullptr,
                    &settings, &length, ranges, capacity, map.data(), chars.data(), indices.data(), props.data(), &count);
                if (hr == HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER) && capacity <= UINT32_MAX / 2) continue;
                checkHR(hr);
                break;
            }
            if (!count) return; // A wholly ignorable sequence has no placement buffers.
            std::vector<float> advances(count);
            std::vector<DWRITE_GLYPH_OFFSET> offsets(count);
            checkHR(analyzer->GetGlyphPlacements(text, map.data(), chars.data(), length, indices.data(), props.data(),
                count, font.face.Get(), font.em, FALSE, rtl, &script.analysis, nullptr, &settings, &length, ranges,
                advances.data(), offsets.data()));
            auto joined = [&](size_t boundary) {
                if (!boundary || boundary == owners.size()) return false;
                auto pos = starts[boundary] - start;
                return map[pos] <= map[pos - 1] || map[pos] >= count;
            };
            for (size_t i = 0; i < owners.size(); ++i) {
                // Keep contextual forms outside the substitution (e.g. before lam-alef).
                if (joined(i) || joined(i + 1)) {
                    place(analyzer, source, font, starts[i], starts[i + 1], {}, owners.subspan(i, 1));
                    continue;
                }
                UINT32 first = i ? map[starts[i] - start] : 0;
                const UINT32 last = i + 1 == owners.size() ? count : map[starts[i + 1] - start];
                // Some scripts insert a dotted circle for a mark shaped without its base.
                // The base is already present in another face or script run in this owner.
                bool continuation = !owners[i].parts.empty();
                if (continuation && first + 1 < last && props[first + 1].isDiacritic) {
                    UINT32 circle = 0x25cc;
                    UINT16 glyph;
                    checkHR(font.face->GetGlyphIndices(&circle, 1, &glyph));
                    if (glyph && indices[first] == glyph) ++first;
                }
                owners[i].parts.push_back({font.face, font.em, {indices.begin() + first, indices.begin() + last},
                    {advances.begin() + first, advances.begin() + last}, {offsets.begin() + first, offsets.begin() + last},
                    script.level, continuation && props[first].isDiacritic});
            }
        }
    }

    void Shaped::prepare(IDWriteFactory* factory)
    {
        ink = envelope(parts);
        for (const auto& part : parts) glyphCount += uint32_t(part.indices.size());
        if (color && !missing) prepareColor(factory, *this);
    }

    SegmentText::SegmentText(std::span<const Cluster> segment)
    {
        for (const auto& c : segment) {
            starts.push_back(UINT32(text.size()));
            for (auto value : c.codepoints) {
                auto cp = scalar(value);
                if (cp > 0xffff) {
                    cp -= 0x10000;
                    text.push_back(wchar_t(0xd800 + (cp >> 10)));
                    cp = 0xdc00 + (cp & 1023);
                }
                text.push_back(wchar_t(cp));
            }
        }
        starts.push_back(UINT32(text.size()));
    }

    Shaper::Shaper(const Fonts& fonts) : fonts(fonts) {}

    std::vector<Shaped> Shaper::shape(std::span<const Cluster> segment, const SegmentText& text, PresentationRequest mode)
    {
        if (!analyzer) {
            fallback = textFallback(fonts);
            checkHR(fonts.factory->CreateTextAnalyzer(analyzer.Put()));
        }
        // Keep VS15 for fonts with an actual text variant. Only discard an
        // earlier contrary selector; the cache key still contains both.
        const wchar_t superseded = mode == PresentationRequest::Text ? 0xfe0f : 0xfe0e;
        std::optional<SegmentText> normalized;
        if (mode != PresentationRequest::Default && text.text.find(superseded) != std::wstring::npos) {
            normalized = text;
            std::erase(normalized->text, superseded);
            normalized->starts.back() = UINT32(normalized->text.size());
        }
        const auto& input = normalized ? *normalized : text;
        Analysis source(analyzer.Get(), input);
        const auto& starts = input.starts;
        const auto& style = segment.front();
        const auto& primary = fonts.primary[style.bold][style.italic].face;
        std::vector<Shaped> result(segment.size());
        auto map = [&](UINT32 start, UINT32 end, const wchar_t* family) {
            ComPtr<IDWriteFont> font;
            float scale = 1;
            UINT32 length;
            checkHR(fallback->mapping->MapCharacters(&source, start, end - start, fonts.collection.Get(), family,
                fonts.weights[style.bold], style.italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH_NORMAL, &length, font.Put(), &scale));
            Mapping result{{}, fonts.emSizePx * scale, start + length};
            if (font) checkHR(font->CreateFontFace(result.face.Put()));
            return result;
        };
        if (mode != PresentationRequest::Default) {
            // One owner, one shaping call, even when script analysis would split
            // a keycap, modifier or emoji joiner from its base.
            auto& owner = result.front();
            owner.color = mode == PresentationRequest::Emoji;
            const bool selector = input.text.find_first_of(L"\ufe0e\ufe0f") != std::wstring::npos;
            Mapping font{preferredFace(fonts, *fallback, style, mode), fonts.emSizePx, starts.back()};
            if (!font.face && selector) {
                // MapCharacters can stop before the variation selector even when
                // its chosen face covers all the visible characters.
                font = map(0, starts.back(), fonts.family.c_str());
                if (font.face && !covers(font.face.Get(), style)) font.face.Reset();
            }
            if (font.face) {
                owner.fallback = font.face.Get() != primary.Get();
                place(analyzer.Get(), source, font, 0, starts.back(), {}, result);
                if (!selector || owner.parts.empty()) return result;
                const auto& indices = owner.parts.front().indices;
                if (std::ranges::find(indices, UINT16(0)) == indices.end()) return result;
            }
            if (selector) {
                // Ignore an unsupported selector, never replace it with .notdef.
                // Keep the preferred face: remapping the base can change its artwork.
                std::vector<uint32_t> plain;
                for (auto cp : style.codepoints) if (cp != 0xfe0e && cp != 0xfe0f) plain.push_back(cp);
                if (plain.empty()) return {Shaped{}};
                Cluster base{style.cells, plain, style.bold, style.italic};
                SegmentText stripped({&base, 1});
                if (font.face) {
                    Analysis retry(analyzer.Get(), stripped);
                    owner.parts.clear();
                    place(analyzer.Get(), retry, font, 0, stripped.starts.back(), {}, result);
                    return result;
                }
                auto split = shape({&base, 1}, stripped, PresentationRequest::Default);
                split.front().color = owner.color;
                return split;
            }
        }
        auto resolve = [&](size_t i) {
            const UINT32 start = starts[i], end = starts[i + 1];
            auto font = map(start, starts.back(), fonts.family.c_str());
            if (font.end < end) {
                // A primary base can mask a fallback that covers base AND marks.
                auto whole = map(start, end, nullptr);
                if (whole.face && whole.end == end) font = std::move(whole);
                else {
                    auto marks = map(font.end, end, nullptr);
                    if (marks.face && covers(marks.face.Get(), segment[i])) {
                        font = std::move(marks);
                        font.end = end;
                    }
                }
            }
            return font;
        };

        // A fallback retry is scoped to one owner. Only the resolved face, size
        // and analysis, not the length of that mapping, delimit shaping context.
        Mapping font{}, pending{};
        size_t first = 0;
        auto flush = [&](size_t next) {
            if (!pending.face) return;
            place(analyzer.Get(), source, pending, starts[first], starts[next],
                std::span(starts).subspan(first), std::span(result).subspan(first, next - first));
            pending.face.Reset();
        };
        for (size_t i = 0; i < segment.size(); ++i) {
            const UINT32 start = starts[i], end = starts[i + 1];
            if (font.end < end) font = resolve(i);
            auto& owner = result[i];
            if (font.face && font.end >= end && source.scriptEnd(start, end) == end) {
                if (pending.face.Get() != font.face.Get() || pending.em != font.em ||
                    source.scripts[starts[first]] != source.scripts[start]) flush(i);
                if (!pending.face) {
                    first = i;
                    pending = font;
                }
                owner.fallback = font.face.Get() != primary.Get();
                continue;
            }
            flush(i);
            for (auto pos = start; pos < end;) {
                if (pos == font.end) font = map(pos, end, fonts.family.c_str());
                auto limit = source.scriptEnd(pos, std::min(font.end, end));
                if (font.face) {
                    owner.fallback |= font.face.Get() != primary.Get();
                    place(analyzer.Get(), source, font, pos, limit, {}, std::span(result).subspan(i, 1));
                } else missing(owner, primary, fonts.emSizePx);
                pos = limit;
            }
        }
        flush(segment.size());
        return result;
    }
}
