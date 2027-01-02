#include "TextCache.h"
#include "Fonts.h"

namespace text {
    ShapeCache::Result ShapeCache::find(const Key& key)
    {
        auto found = index.find(&key);
        if (found == index.end()) return {};
        recent.splice(recent.begin(), recent, found->second);
        return recent.front().result;
    }

    size_t ShapeCache::charge(const Key& key, const std::vector<Shaped>& shaped)
    {
        // Include owned capacities, list links, hash node/bucket and shared
        // control block. Font faces themselves are shared DirectWrite objects.
        size_t cost = sizeof(Entry) + sizeof(shaped) + sizeof(void*) * 12;
        cost += (key.input.text.capacity() + 1) * sizeof(wchar_t) + key.widths.capacity() * sizeof(uint8_t);
        cost += key.input.starts.capacity() * sizeof(UINT32) + shaped.capacity() * sizeof(Shaped);
        for (const auto& owner : shaped) cost += owner.storageBytes();
        return cost;
    }

    ShapeCache::Result ShapeCache::get(const CellGeometry& g, std::span<const Cluster> segment,
        PresentationRequest mode, Shaper& shaper, CachePolicy policy)
    {
        auto shape = [&](const SegmentText& input) {
            auto result = std::make_shared<std::vector<Shaped>>(shaper.shape(segment, input, mode));
            for (auto& owner : *result) owner.prepare(g.fonts->factory.Get());
            return result;
        };
        if (policy == CachePolicy::Bypass) return shape(SegmentText(segment));

        Key key{g.fonts->identity, g.width, g.height,
            segment.front().bold, segment.front().italic, mode, SegmentText(segment)};
        auto cache = g.fonts->cache.lock();
        bool admit = cache && cache->policy.maxEntries && cache->policy.maxBytes;
        for (const auto& cluster : segment) {
            if (cluster.codepoints.size() > 64) admit = false;
            key.widths.push_back(uint8_t(cluster.cells.count));
        }
        if (admit) {
            key.hash = std::hash<std::wstring>{}(key.input.text);
            auto mix = [&](size_t value) { key.hash ^= value + 0x9e3779b9 + (key.hash << 6) + (key.hash >> 2); };
            mix(key.font);
            mix(size_t(key.mode));
            mix(key.width);
            mix(key.height);
            mix(key.bold * 2 + key.italic);
            for (auto width : key.widths) mix(width);
            for (auto offset : key.input.starts) mix(offset);
            std::lock_guard lock(cache->mutex);
            if (auto hit = cache->find(key)) return hit;
        }

        auto result = shape(key.input);
        return admit ? cache->publish(std::move(key), result) : result;
    }

    ShapeCache::Result ShapeCache::publish(Key key, Result result)
    {
        auto cost = charge(key, *result);
        if (cost > policy.maxBytes) return result;

        // Splice stable nodes: neither losing a publication race nor eviction
        // may release a DirectWrite reference while the leaf mutex is held.
        std::list<Entry> pending;
        pending.push_back({std::move(key), result, cost});
        std::lock_guard lock(mutex);
        if (auto hit = find(pending.front().key)) return hit;
        index.emplace(&pending.front().key, pending.begin());
        recent.splice(recent.begin(), pending);
        bytes += cost;
        while (bytes > policy.maxBytes || recent.size() > policy.maxEntries) {
            bytes -= recent.back().bytes;
            index.erase(&recent.back().key);
            pending.splice(pending.end(), recent, std::prev(recent.end()));
        }
        return result;
    }
}
