#include "Images.h"
// The standalone 1.1.0 allocator header lacks C++ linkage guards.
extern "C" {
#include <ghostty/vt/allocator.h>
}
#include <ghostty/vt/sys.h>
#include <ghostty/vt/terminal.h>
#include <ghostty/vt/snapshot.h>
#include "Native.h"
#include "Platform.h"
#include <cstring>

namespace {
    constexpr uint64_t storagePerScreen = 16 * 1024 * 1024;
    constexpr size_t maxKittyApc = 24 * 1024 * 1024;
    constexpr size_t maxEncodedBytes = 16 * 1024 * 1024;
    constexpr PngDecodeLimits limits{8192, 8192, 16 * 1024 * 1024};

    struct PngAllocation {
        const GhosttyAllocator* allocator;
        uint8_t* pixels{};
        size_t length{};

        static uint8_t* allocate(void* context, size_t bytes) noexcept
        {
            auto& self = *static_cast<PngAllocation*>(context);
            if (self.pixels || !bytes || bytes > limits.maxBytes) return nullptr;
            self.length = bytes;
            return self.pixels = ghostty_alloc(self.allocator, bytes);
        }
    };

    bool decode(void*, const GhosttyAllocator* allocator, const uint8_t* data, size_t len, GhosttySysImage* out) noexcept
    {
        constexpr uint8_t signature[]{0x89, 'P', 'N', 'G', 0x0d, 0x0a, 0x1a, 0x0a};
        if (!data || len < sizeof signature || len > maxEncodedBytes || len > UINT32_MAX ||
            std::memcmp(data, signature, sizeof signature)) return false;

        PngAllocation allocation{allocator};
        DecodedPng image;
        if (!decodePng(data, len, limits, {&allocation, PngAllocation::allocate}, image) ||
            !image.width || image.width > limits.maxWidth || !image.height || image.height > limits.maxHeight ||
            !image.rgba || image.rgba != allocation.pixels || image.byteLen != allocation.length ||
            image.byteLen != uint64_t(image.width) * image.height * 4) {
            if (allocation.pixels) ghostty_free(allocator, allocation.pixels, allocation.length);
            return false;
        }
        *out = {image.width, image.height, image.rgba, image.byteLen};
        return true;
    }
}

void images::initialize()
{
    static std::once_flag initialized;
    std::call_once(initialized, [] {
        GhosttySysDecodePngFn callback = decode;
        check(ghostty_sys_set(GHOSTTY_SYS_OPT_DECODE_PNG, reinterpret_cast<const void*>(callback)));
    });
}

void images::configure(GhosttyTerminal terminal)
{
    constexpr bool disabled = false;
    check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_STORAGE_LIMIT, &storagePerScreen));
    check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_APC_MAX_BYTES_KITTY, &maxKittyApc));
    check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_MEDIUM_FILE, &disabled));
    check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_MEDIUM_SHARED_MEM, &disabled));
    check(ghostty_terminal_set(terminal, GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_MEDIUM_TEMP_FILE, nullptr));
}

void images::configure(GhosttySnapshotDecoder decoder)
{
    check(ghostty_snapshot_decoder_set(decoder, GHOSTTY_SNAPSHOT_DECODER_OPT_KITTY_IMAGE_STORAGE_LIMIT, &storagePerScreen));
}
