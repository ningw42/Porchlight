#include "Snapshot.h"
#include <algorithm>

void DecodedSnapshot::ready()
{
    check(ghostty_snapshot_decoder_ready(decoder, &terminal));
    offset = get<size_t>(GHOSTTY_SNAPSHOT_DECODER_DATA_SOURCE_OFFSET);
}

bool DecodedSnapshot::next()
{
    auto result = ghostty_snapshot_decoder_next(decoder);
    if (result != GHOSTTY_NO_VALUE) check(result);
    offset = get<size_t>(GHOSTTY_SNAPSHOT_DECODER_DATA_SOURCE_OFFSET);
    if (result == GHOSTTY_NO_VALUE) return false;
    if (get<GhosttySnapshotDecoderProgressKind>(GHOSTTY_SNAPSHOT_DECODER_DATA_PROGRESS_KIND) ==
            GHOSTTY_SNAPSHOT_DECODER_PROGRESS_KIND_PAGE &&
        get<GhosttyTerminalScreen>(GHOSTTY_SNAPSHOT_DECODER_DATA_PROGRESS_SCREEN) == GHOSTTY_TERMINAL_SCREEN_PRIMARY)
        primaryRows += get<size_t>(GHOSTTY_SNAPSHOT_DECODER_DATA_PROGRESS_ROWS);
    return true;
}

SnapshotRestore::SnapshotRestore(pt_surface& owner) : surface(owner)
{
    check(ghostty_snapshot_decoder_new(nullptr, &snapshot.decoder, {read, this}));
    worker = std::thread(&SnapshotRestore::run, this);
}

bool SnapshotRestore::read(void* data, uint8_t* buffer, size_t capacity, size_t* count) noexcept
{
    auto& self = *static_cast<SnapshotRestore*>(data);
    std::unique_lock lock(self.inputMutex);
    if (self.chunk.empty()) {
        // Only this next read proves that all records in the last offer have
        // been validated and published. A temporary gap in delivery isn't EOF.
        self.chunk = {};
        self.pending = false;
        self.inputChanged.notify_all();
        self.inputChanged.wait(lock, [&] { return !self.chunk.empty() || self.cancelled || self.eof; });
    }
    if (self.cancelled) return false;
    *count = std::min(capacity, self.chunk.size());
    if (*count) {
        if (*count > SIZE_MAX - self.consumed) return false;
        memcpy(buffer, self.chunk.data(), *count);
        self.chunk = self.chunk.subspan(*count);
        self.consumed += *count;
    }
    return true;
}

void SnapshotRestore::run() noexcept
{
    auto status = boundary([&] {
        snapshot.ready();
        do {
            publish();
        } while (snapshot.next());
        // Include decoder lookahead as well as the bytes not yet requested.
        if (snapshot.offset > consumed || chunk.size() > SIZE_MAX - consumed) throw PT_FAULTED;
        suffixLength = consumed - snapshot.offset + chunk.size();
    });
    ghostty_snapshot_decoder_free(std::exchange(snapshot.decoder, nullptr));
    std::lock_guard lock(inputMutex);
    chunk = {};
    result = status == PT_OK ? Result::Finished : Result::Failed;
    inputChanged.notify_all();
}

SnapshotRestore::Result SnapshotRestore::feed(std::span<const uint8_t> bytes)
{
    std::unique_lock lock(inputMutex);
    if (result == Result::Waiting && !cancelled) {
        chunk = bytes;
        pending = true;
        inputChanged.notify_all();
    }
    inputChanged.wait(lock, [&] { return result != Result::Waiting || (!cancelled && !pending); });
    if (result == Result::Waiting) return result;
    lock.unlock();
    join();
    return suffixLength <= bytes.size() ? result : Result::Failed;
}

void SnapshotRestore::end(uint32_t reason)
{
    {
        std::lock_guard lock(inputMutex);
        eof = reason == PT_END_EOF;
        cancelled = reason == PT_END_CANCEL;
        inputChanged.notify_all();
    }
    join();
}

void SnapshotRestore::join()
{
    std::call_once(joined, [&] { worker.join(); });
}
