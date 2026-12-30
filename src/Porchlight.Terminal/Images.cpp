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
#include <ghostty/vt/kitty_graphics.h>
#include <algorithm>
#include <cstring>
#include <list>
#include <tuple>
#include <unordered_map>
#include <utility>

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

struct PixelBank {
    struct Image {
        uint64_t generation;
        uint32_t width, height;
        GhosttyKittyImageFormat format;
        std::vector<uint8_t> bytes;
    };
    uint64_t storageGen{};
    std::unordered_map<uint32_t, std::shared_ptr<const Image>> images;
};

static_assert(uint8_t(ImageLayer::BelowBackground) == GHOSTTY_IMAGE_LAYER_BELOW_BACKGROUND);
static_assert(uint8_t(ImageLayer::BelowText) == GHOSTTY_IMAGE_LAYER_BELOW_TEXT);
static_assert(uint8_t(ImageLayer::AboveText) == GHOSTTY_IMAGE_LAYER_ABOVE_TEXT);

struct ImageFrame::Data {
    struct Placement {
        std::shared_ptr<const PixelBank::Image> image;
        int32_t z;
        uint32_t imageId, placementId;
        D2D1_RECT_F source, destination;
        D2D1_INTERPOLATION_MODE interpolation;
    };
    std::vector<Placement> layers[3];
};

namespace {
    // All borrowed storage and pixel pointers expire at the next terminal mutation.
    SharedPixelBank freeze(GhosttyTerminal terminal, const SharedPixelBank& memo)
    {
        GhosttyKittyGraphics storage;
        check(ghostty_terminal_get(terminal, GHOSTTY_TERMINAL_DATA_KITTY_GRAPHICS, &storage));
        uint64_t storageGen;
        check(ghostty_kitty_graphics_get(storage, GHOSTTY_KITTY_GRAPHICS_DATA_GENERATION, &storageGen));
        if (!storageGen) return {};
        if (memo && memo->storageGen == storageGen) return memo;

        auto bank = std::make_shared<PixelBank>();
        bank->storageGen = storageGen;
        GhosttyKittyGraphicsPlacementIterator placements;
        check(ghostty_kitty_graphics_placement_iterator_new(nullptr, &placements));
        std::unique_ptr<GhosttyKittyGraphicsPlacementIteratorImpl, decltype(&ghostty_kitty_graphics_placement_iterator_free)>
            owner(placements, ghostty_kitty_graphics_placement_iterator_free);
        check(ghostty_kitty_graphics_get(storage, GHOSTTY_KITTY_GRAPHICS_DATA_PLACEMENT_ITERATOR, &placements));
        // Scrolling may reveal any placement without changing storageGen.
        while (ghostty_kitty_graphics_placement_next(placements)) {
            uint32_t id;
            check(ghostty_kitty_graphics_placement_get(placements, GHOSTTY_KITTY_GRAPHICS_PLACEMENT_DATA_IMAGE_ID, &id));
            if (bank->images.contains(id)) continue;
            auto image = ghostty_kitty_graphics_image(storage, id);
            if (!image) continue;
            uint64_t generation;
            auto result = ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_GENERATION, &generation);
            if (result == GHOSTTY_NO_VALUE) continue;
            check(result);
            if (memo) {
                auto old = memo->images.find(id);
                if (old != memo->images.end() && old->second->generation == generation) {
                    bank->images.emplace(id, old->second);
                    continue;
                }
            }
            GhosttyString pixels;
            result = ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_PIXELS, &pixels);
            // READY knows the generation before IMAGE delivers the bytes.
            if (result == GHOSTTY_NO_VALUE) continue;
            check(result);
            auto copy = std::make_shared<PixelBank::Image>();
            copy->generation = generation;
            check(ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_WIDTH, &copy->width));
            check(ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_HEIGHT, &copy->height));
            check(ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_FORMAT, &copy->format));
            copy->bytes.assign(pixels.ptr, pixels.ptr + pixels.len);
            bank->images.emplace(id, std::move(copy));
        }
        return bank;
    }

    template<typename T = uint32_t>
    T field(GhosttyRenderStateImageIterator it, GhosttyRenderStateImageData key)
    {
        T value;
        check(ghostty_render_state_image_get(it, key, &value));
        return value;
    }

    ImageFrame resolve(GhosttyRenderState render, const CellGeometry& cell, const PixelBank& bank)
    {
        GhosttyRenderStateImageIterator it;
        check(ghostty_render_state_image_iterator_new(nullptr, &it));
        std::unique_ptr<GhosttyRenderStateImageIteratorImpl, decltype(&ghostty_render_state_image_iterator_free)>
            owner(it, ghostty_render_state_image_iterator_free);
        check(ghostty_render_state_get(render, GHOSTTY_RENDER_STATE_DATA_IMAGE_ITERATOR, &it));
        uint16_t cols, rows;
        check(ghostty_render_state_get(render, GHOSTTY_RENDER_STATE_DATA_COLS, &cols));
        check(ghostty_render_state_get(render, GHOSTTY_RENDER_STATE_DATA_ROWS, &rows));
        const auto gridWidth = int64_t(cols) * cell.width;
        const auto gridHeight = int64_t(rows) * cell.height;
        std::shared_ptr<ImageFrame::Data> data;
        uint8_t mask = 0;
        while (ghostty_render_state_image_iterator_next(it)) {
            if (field<GhosttyImageProtocol>(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_PROTOCOL) != GHOSTTY_IMAGE_PROTOCOL_KITTY) continue;
            auto id = field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_IMAGE_ID);
            auto found = bank.images.find(id);
            if (found == bank.images.end()) continue;
            const auto& image = found->second;
            if (image->generation != field<uint64_t>(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_IMAGE_GENERATION)) continue;
            auto layer = field<GhosttyImageLayer>(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_LAYER);
            if (unsigned(layer) > unsigned(ImageLayer::AboveText)) continue;
            auto sx = field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_SOURCE_X);
            auto sy = field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_SOURCE_Y);
            if (sx >= image->width || sy >= image->height) continue;
            auto sw = std::min(image->width - sx, field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_SOURCE_WIDTH));
            auto sh = std::min(image->height - sy, field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_SOURCE_HEIGHT));
            auto w = field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_PIXEL_WIDTH);
            auto h = field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_PIXEL_HEIGHT);
            if (!sw || !sh || !w || !h) continue;
            auto x = int64_t(field<int32_t>(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_VIEWPORT_COL)) * cell.width +
                field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_CELL_OFFSET_X);
            auto y = int64_t(field<int32_t>(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_VIEWPORT_ROW)) * cell.height +
                field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_CELL_OFFSET_Y);
            if (x + w <= 0 || y + h <= 0 || x >= gridWidth || y >= gridHeight) continue;
            if (!data) data = std::make_shared<ImageFrame::Data>();
            data->layers[layer].push_back({image, field<int32_t>(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_Z),
                id, field(it, GHOSTTY_RENDER_STATE_IMAGE_DATA_KITTY_PLACEMENT_ID),
                {float(sx), float(sy), float(sx + sw), float(sy + sh)},
                {float(x), float(y), float(x + w), float(y + h)},
                sw == w && sh == h ? D2D1_INTERPOLATION_MODE_NEAREST_NEIGHBOR : D2D1_INTERPOLATION_MODE_LINEAR});
            mask |= uint8_t(1u << layer);
        }
        if (!data) return {};
        for (auto& layer : data->layers) {
            std::stable_sort(layer.begin(), layer.end(), [](const auto& a, const auto& b) {
                return std::tie(a.z, a.imageId, a.placementId) < std::tie(b.z, b.imageId, b.placementId);
            });
        }
        return {std::move(data), mask};
    }
}

ImageFrame captureFrame(GhosttyRenderState render, GhosttyTerminal terminal, const CellGeometry& geometry,
    std::unique_lock<std::mutex>& surfaceLock, SharedPixelBank& memo)
{
    // Reset can detach the memo as soon as the terminal lock is released.
    auto bank = freeze(terminal, memo);
    auto retired = std::exchange(memo, bank);
    auto result = ghostty_render_state_begin_update(render, terminal);
    if (surfaceLock.owns_lock()) surfaceLock.unlock();
    check(result);
    check(ghostty_render_state_end_update(render));
    retired.reset();
    if (!bank || bank->images.empty() || !geometry.width || !geometry.height) return {};
    return resolve(render, geometry, *bank);
}

ImageFrame captureFrame(GhosttyRenderState render, GhosttyTerminal terminal, const CellGeometry& geometry,
    SharedPixelBank& memo)
{
    std::unique_lock<std::mutex> exclusive;
    return captureFrame(render, terminal, geometry, exclusive, memo);
}

namespace {
    struct GridClip {
        ID2D1DeviceContext* context;
        GridClip(ID2D1DeviceContext* context, D2D1_RECT_F bounds) : context(context)
        {
            context->PushAxisAlignedClip(bounds, D2D1_ANTIALIAS_MODE_ALIASED);
        }
        ~GridClip() { context->PopAxisAlignedClip(); }
    };

    ComPtr<ID2D1Bitmap1> upload(ID3D11Device* device, ID2D1DeviceContext* context, const PixelBank::Image& image)
    {
        const auto count = uint64_t(image.width) * image.height;
        size_t bpp;
        switch (image.format) {
        case GHOSTTY_KITTY_IMAGE_FORMAT_RGBA: bpp = 4; break;
        case GHOSTTY_KITTY_IMAGE_FORMAT_RGB: bpp = 3; break;
        case GHOSTTY_KITTY_IMAGE_FORMAT_GRAY_ALPHA: bpp = 2; break;
        case GHOSTTY_KITTY_IMAGE_FORMAT_GRAY: bpp = 1; break;
        default: return {};
        }
        const auto maximum = context->GetMaximumBitmapSize();
        if (!count || image.width > maximum || image.height > maximum || count > SIZE_MAX / 4 ||
            image.bytes.size() != count * bpp) return {};
        std::vector<uint8_t> bgra(count * 4);
        auto src = image.bytes.data();
        auto dst = bgra.data();
        for (size_t i = 0; i < count; ++i, src += bpp) {
            uint8_t alpha = bpp == 2 || bpp == 4 ? src[bpp - 1] : 255;
            auto premultiply = [alpha](uint8_t channel) { return uint8_t((channel * alpha + 127) / 255); };
            *dst++ = premultiply(bpp < 3 ? src[0] : src[2]);
            *dst++ = premultiply(bpp < 3 ? src[0] : src[1]);
            *dst++ = premultiply(src[0]);
            *dst++ = alpha;
        }
        return createImageBitmap(device, context, image.width, image.height, bgra.data(), image.width * 4);
    }
}

struct ImageBitmapCache::State {
    struct Entry {
        uint64_t generation;
        ComPtr<ID2D1Bitmap1> bitmap;
        size_t bytes;
    };
    std::list<Entry> recent;
    std::unordered_map<uint64_t, std::list<Entry>::iterator> index;
    size_t bytes{};

    ComPtr<ID2D1Bitmap1> get(ID3D11Device* device, ID2D1DeviceContext* context, const PixelBank::Image& image)
    {
        auto hit = index.find(image.generation);
        if (hit != index.end()) {
            recent.splice(recent.begin(), recent, hit->second);
            return hit->second->bitmap;
        }
        auto bitmap = upload(device, context, image);
        if (!bitmap) return {};
        recent.push_front({image.generation, bitmap, size_t(image.width) * image.height * 4});
        try {
            index.emplace(image.generation, recent.begin());
        } catch (...) {
            recent.pop_front();
            throw;
        }
        bytes += recent.front().bytes;
        return bitmap;
    }
};

ImageBitmapCache::ImageBitmapCache() noexcept = default;
ImageBitmapCache::~ImageBitmapCache() noexcept = default;

void ImageBitmapCache::clear() noexcept
{
    state.reset();
}

void ImageBitmapCache::trim() noexcept
{
    if (!state) return;
    const auto policy = gpuBitmapCachePolicy();
    while (state->bytes > policy.maxBytes || state->recent.size() > policy.maxEntries) {
        auto& oldest = state->recent.back();
        state->bytes -= oldest.bytes;
        state->index.erase(oldest.generation);
        state->recent.pop_back();
    }
}

void ImageBitmapCache::drawLayer(ID3D11Device* device, ID2D1DeviceContext* context, const ImageFrame& frame,
    ImageLayer layer, D2D1_RECT_F gridClip, std::vector<ComPtr<ID2D1Bitmap1>>& framePins)
{
    if (!frame.has(layer)) return;
    if (!state) state = std::make_unique<State>();
    GridClip clip(context, gridClip);
    for (const auto& placement : frame.data->layers[uint8_t(layer)]) {
        auto bitmap = state->get(device, context, *placement.image);
        if (!bitmap) continue;
        framePins.push_back(std::move(bitmap));
        context->DrawBitmap(framePins.back().Get(), &placement.destination, 1, placement.interpolation, &placement.source);
    }
}
