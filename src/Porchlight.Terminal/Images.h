#pragma once
#include <ghostty/vt/types.h>

namespace images {
    void initialize();
    void configure(GhosttyTerminal terminal);
    void configure(GhosttySnapshotDecoder decoder);
}
