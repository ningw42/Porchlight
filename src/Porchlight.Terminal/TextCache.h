#pragma once
#include "Shaping.h"
#include <list>
#include <mutex>
#include <unordered_map>

namespace text {
    class ShapeCache {
        using Result = std::shared_ptr<const std::vector<Shaped>>;

        // A contextual segment is indivisible: neighboring letters can change
        // placement even when an owner's own codepoints are identical.
        struct Key {
            // Each measured identity already names one immutable font collection.
            uint64_t font;
            uint32_t width, height;
            bool bold, italic;
            PresentationRequest mode;
            SegmentText input;
            std::vector<uint8_t> widths;
            size_t hash;
            bool operator==(const Key&) const = default;
        };
        struct Hash { size_t operator()(const Key* key) const noexcept { return key->hash; } };
        struct Equal { bool operator()(const Key* a, const Key* b) const { return *a == *b; } };
        struct Entry {
            Key key;
            Result result;
            size_t bytes;
        };

        const TextCachePolicy policy = textCachePolicy();
        std::mutex mutex;
        std::list<Entry> recent;
        std::unordered_map<const Key*, std::list<Entry>::iterator, Hash, Equal> index;
        size_t bytes{};

        Result find(const Key& key);
        Result publish(Key key, Result result);
        static size_t charge(const Key& key, const std::vector<Shaped>& shaped);
    public:
        static Result get(const CellGeometry& geometry, std::span<const Cluster> segment,
            PresentationRequest mode, Shaper& shaper, CachePolicy policy);
    };
}
