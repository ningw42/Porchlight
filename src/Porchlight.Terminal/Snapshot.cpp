#include "Snapshot.h"
#include "Images.h"
#include <algorithm>
#include <string>

void DecodedSnapshot::ready()
{
    images::configure(decoder);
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

// Ghostty 1.1.0 latches the APC limit at the introducer, which READY has
// already consumed. Restart only that unfinished string under the host limit.
static void restartPendingApc(GhosttyTerminal terminal)
{
    size_t length{};
    auto result = ghostty_terminal_continuation_buf(terminal, nullptr, 0, &length);
    if (result != GHOSTTY_OUT_OF_SPACE) check(result);
    std::string continuation(length, '\0');
    if (length) check(ghostty_terminal_continuation_buf(terminal,
        reinterpret_cast<uint8_t*>(continuation.data()), length, &length));
    constexpr size_t disabled = 0;
    check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_CONTINUATION_MAX_BYTES, &disabled));

    // Ghostty exports replay-safe ESC introducers and uses the APC handler
    // for SOS and PM too. CAN discards the pending string without executing it.
    if (continuation.starts_with("\x1b_") || continuation.starts_with("\x1bX") || continuation.starts_with("\x1b^")) {
        constexpr uint8_t cancel = 0x18;
        ghostty_terminal_vt_write(terminal, &cancel, 1);
        ghostty_terminal_vt_write(terminal, reinterpret_cast<const uint8_t*>(continuation.data()), length);
    }
}

void SnapshotRestore::run() noexcept
{
    auto status = boundary([&] {
        constexpr bool retain = true;
        check(ghostty_snapshot_decoder_set(snapshot.decoder, GHOSTTY_SNAPSHOT_DECODER_OPT_RETAIN_CONTINUATION, &retain));
        snapshot.ready();
        images::configure(snapshot.terminal);
        restartPendingApc(snapshot.terminal);
        publishCheckpoints(surface, snapshot);
    });
    ghostty_snapshot_decoder_free(std::exchange(snapshot.decoder, nullptr));
    std::lock_guard lock(inputMutex);
    chunk = {};
    result = status == PT_OK ? Result::Finished : Result::Failed;
    inputChanged.notify_all();
}

SnapshotRestore::Result SnapshotRestore::feed(std::span<const uint8_t>& bytes)
{
    std::unique_lock lock(inputMutex);
    const auto offerStart = consumed;
    if (result == Result::Waiting && !cancelled) {
        chunk = bytes;
        pending = true;
        inputChanged.notify_all();
    }
    inputChanged.wait(lock, [&] { return result != Result::Waiting || (!cancelled && !pending); });
    if (result == Result::Waiting) return result;
    lock.unlock();
    join();
    // SOURCE_OFFSET excludes any lookahead already copied into Ghostty.
    if (result != Result::Finished || snapshot.offset < offerStart || snapshot.offset > consumed)
        return Result::Failed;
    bytes = bytes.subspan(snapshot.offset - offerStart);
    return Result::Finished;
}

void SnapshotRestore::end(End reason)
{
    {
        std::lock_guard lock(inputMutex);
        eof = reason == End::Eof;
        cancelled = !eof;
        inputChanged.notify_all();
    }
    join();
}

void SnapshotRestore::join()
{
    std::call_once(joined, [&] { worker.join(); });
}
