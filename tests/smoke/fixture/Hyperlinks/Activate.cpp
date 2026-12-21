#include <unknwn.h>
#undef GetCurrentTime
#include <winrt/Windows.Foundation.h>
#include <winrt/Microsoft.Terminal.Core.h>
#include "../../../../src/Porchlight.App/Native/TerminalHost.h"

namespace term = winrt::Microsoft::Terminal::Control;

static term::ControlInteractivity fixtureContent(void* host)
{
    return hostBorder(host).Child().as<term::TermControl>().Tag().as<term::ControlInteractivity>();
}

// Use real Ctrl+wheel and monitor-scale paths without desktop input or Windows settings changes.
extern "C" __declspec(dllexport) HRESULT __stdcall ZoomFixture(void* host, int32_t step) noexcept
{
    try
    {
        auto content = fixtureContent(host);
        if (!step) content.Core().ResetFontSize();
        else if (content.MouseWheel({ LEFT_CTRL_PRESSED }, { 0, step * WHEEL_DELTA }, {}, {})) return E_FAIL;
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall ScaleFixture(void* host, float offset) noexcept
{
    try
    {
        const auto scale = static_cast<float>(hostBorder(host).XamlRoot().RasterizationScale());
        fixtureContent(host).Core().ScaleChanged(scale + offset);
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

// A collapsed Mark anchor forces the control to look up the link rather than selecting its text.
extern "C" __declspec(dllexport) HRESULT __stdcall ActivateFixtureLink(void* host) noexcept
{
    try
    {
        auto core = fixtureContent(host).Core();
        core.SetHoveredCell(core.CursorPosition());
        bool ready = !core.HoveredUriText().empty();
        core.ClearHoveredCell();
        if (!ready) return S_FALSE; // Plain-text detection is debounced after a repaint.
        core.ClearSelection();
        core.ToggleMarkMode();
        bool handled = core.TryMarkModeKeybinding(VK_RETURN, { LEFT_CTRL_PRESSED });
        core.ClearSelection();
        return handled ? S_OK : E_FAIL;
    }
    catch (...) { return winrt::to_hresult(); }
}
