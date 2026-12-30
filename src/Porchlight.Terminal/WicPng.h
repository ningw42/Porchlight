#pragma once
#include "Platform.h"
#include <span>

bool decodeWicPng(std::span<const uint8_t> png, PngDecodeLimits limits,
    PngOutputBuffer output, DecodedPng& out) noexcept;
