#pragma once
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <dwrite.h>
#include <unknwn.h>
#include <cstdint>
#include <memory>
#include <string>
#include <utility>

// Classic COM only: the SDK's WRL smart pointer also imports WinRT headers.
template<class T>
class ComPtr {
    T* ptr{};
public:
    ComPtr() = default;
    ComPtr(const ComPtr& other) noexcept : ptr(other.ptr) { if (ptr) ptr->AddRef(); }
    ComPtr(ComPtr&& other) noexcept : ptr(std::exchange(other.ptr, nullptr)) {}
    ComPtr& operator=(ComPtr other) noexcept
    {
        std::swap(ptr, other.ptr);
        return *this;
    }
    ~ComPtr() { Reset(); }

    T* Get() const noexcept { return ptr; }
    T* operator->() const noexcept { return ptr; }
    explicit operator bool() const noexcept { return ptr != nullptr; }
    void Reset() noexcept { if (auto old = std::exchange(ptr, nullptr)) old->Release(); }
    T** Put() noexcept { Reset(); return &ptr; }
};

inline void checkHR(HRESULT hr)
{
    if (FAILED(hr)) throw hr;
}

// The first member of each owner, destroyed after all of its other resources.
struct GraphicsLifetime {
    enum Kind { Surface, Target };
    explicit GraphicsLifetime(Kind kind);
    ~GraphicsLifetime();
    GraphicsLifetime(const GraphicsLifetime&) = delete;
    GraphicsLifetime& operator=(const GraphicsLifetime&) = delete;

    Kind kind;
    uint64_t identity;
};

inline bool sameFamily(const wchar_t* left, const wchar_t* right)
{
    return CompareStringOrdinal(left, -1, right, -1, TRUE) == CSTR_EQUAL;
}

struct FontSpec {
    std::wstring family;
    float sizeDip{14};
    uint16_t weight{400};
    bool operator==(const FontSpec& other) const
    {
        return sizeDip == other.sizeDip && weight == other.weight && sameFamily(family.c_str(), other.family.c_str());
    }
};

struct FontRequest {
    FontSpec font;
    float scaleX{1}, scaleY{1};
    uint32_t explicitHeight{};
    bool operator==(const FontRequest&) const = default;
};

struct Fonts;

struct Columns {
    uint32_t first{}, count{};
    bool operator==(const Columns&) const = default;
};

struct PixelBox {
    uint64_t left{}, top{}, right{}, bottom{};
    bool operator==(const PixelBox&) const = default;
};

struct CellGeometry {
    uint32_t width, height;
    float baseline;
    float underline, underlineThickness, strike, strikeThickness;
    float barWidth, underlineHeight, hollowStroke;
    float scaleX, scaleY;
    std::shared_ptr<const Fonts> fonts;
    bool fallback;

    PixelBox bounds(uint32_t row, Columns columns, uint32_t rowCount = 1) const noexcept
    {
        const uint64_t x = columns.first, y = row;
        return {x * width, y * height, (x + columns.count) * width, (y + rowCount) * height};
    }
};

CellGeometry measure(FontRequest request);
