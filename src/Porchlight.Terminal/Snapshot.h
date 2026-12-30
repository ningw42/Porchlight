#pragma once
#include "Native.h"
#include <ghostty/vt/formatter.h>
#include <ghostty/vt/snapshot.h>
#include <condition_variable>
#include <span>
#include <thread>

struct DecodedSnapshot {
    GhosttySnapshotDecoder decoder{};
    GhosttyTerminal terminal{};
    GhosttyFormatter formatter{};
    size_t offset{};
    uint64_t primaryRows{};
    SharedPixelBank pixels;

    DecodedSnapshot() = default;
    DecodedSnapshot(const DecodedSnapshot&) = delete;
    DecodedSnapshot& operator=(const DecodedSnapshot&) = delete;

    ~DecodedSnapshot()
    {
        // next() borrows the terminal even if we abandon a partial decode.
        ghostty_snapshot_decoder_free(decoder);
        ghostty_formatter_free(formatter);
        ghostty_terminal_free(terminal);
    }

    template<typename T>
    T get(GhosttySnapshotDecoderData key) const
    {
        T value{};
        check(ghostty_snapshot_decoder_get(decoder, key, &value));
        return value;
    }

    void ready();
    bool next();
};

void publishCheckpoints(pt_surface& surface, DecodedSnapshot& snapshot);

// The worker owns the restored terminal until feed() reports FINISH. A single
// ordered writer lends one chunk at a time. Only PT_END_CANCEL may race it.
class SnapshotRestore {
public:
    enum class Result { Waiting, Finished, Failed };
    enum class End { Eof, Cancel };
    explicit SnapshotRestore(pt_surface& owner);
    // On FINISH leave only the live suffix in bytes.
    Result feed(std::span<const uint8_t>& bytes);
    void end(End reason);

    DecodedSnapshot snapshot;

private:
    pt_surface& surface;
    std::mutex inputMutex;
    std::condition_variable inputChanged;
    std::span<const uint8_t> chunk;
    size_t consumed{};
    bool pending{}, eof{}, cancelled{};
    Result result{Result::Waiting};
    std::once_flag joined;
    std::thread worker;

    static bool read(void* data, uint8_t* buffer, size_t capacity, size_t* count) noexcept;
    void run() noexcept;
    void join();
};
