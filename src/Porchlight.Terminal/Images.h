#pragma once
#include "Graphics.h"
#include <ghostty/vt/types.h>
#include <dcommon.h>
#include <mutex>
#include <vector>

struct ID3D11Device;
struct ID2D1DeviceContext;
struct ID2D1Bitmap1;

namespace images {
    void initialize();
    void configure(GhosttyTerminal terminal);
    void configure(GhosttySnapshotDecoder decoder);
}

enum class ImageLayer : uint8_t { BelowBackground, BelowText, AboveText };

struct ImageFrame {
    struct Data;
    std::shared_ptr<const Data> data;
    uint8_t layerMask{};
    explicit operator bool() const noexcept { return data != nullptr; }
    bool has(ImageLayer layer) const noexcept { return (layerMask & (1u << uint8_t(layer))) != 0; }
};

struct PixelBank;
using SharedPixelBank = std::shared_ptr<const PixelBank>;

// Includes the text update. Releases the live terminal lock after begin_update;
// a restore worker already has exclusive terminal access.
ImageFrame captureFrame(GhosttyRenderState render, GhosttyTerminal terminal, const CellGeometry& geometry,
    std::unique_lock<std::mutex>& surfaceLock, SharedPixelBank& memo);
ImageFrame captureFrame(GhosttyRenderState render, GhosttyTerminal terminal, const CellGeometry& geometry,
    SharedPixelBank& memo);

class ImageBitmapCache {
    struct State;
    std::unique_ptr<State> state;
public:
    ImageBitmapCache() noexcept;
    ~ImageBitmapCache() noexcept;
    void trim() noexcept;
    void clear() noexcept;
    void drawLayer(ID3D11Device* device, ID2D1DeviceContext* context, const ImageFrame& frame,
        ImageLayer layer, D2D1_RECT_F gridClip, std::vector<ComPtr<ID2D1Bitmap1>>& framePins);
};
