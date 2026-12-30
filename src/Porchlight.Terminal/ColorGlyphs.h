#pragma once
#include "Shaping.h"

namespace text {
    // Prepare both representations without a device. The same fitted row may
    // be replayed on a different context or after the GPU generation changes.
    D2D1_RECT_F prepareColor(IDWriteFactory* factory, Shaped& shaped, D2D1_RECT_F monochrome);
    void drawColor(RendererCore& core, const Shaped& shaped, Ink ink);
}
