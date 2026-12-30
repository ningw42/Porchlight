#pragma once
#include "Shaping.h"

namespace text {
    // Prepare both representations without a device. The same fitted row may
    // be replayed on a different context or after the GPU generation changes.
    void prepareColor(IDWriteFactory* factory, Shaped& shaped);
    void drawColor(RendererCore& core, const Shaped& shaped, Ink ink);
}
