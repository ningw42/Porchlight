#include <unknwn.h>
#include <string_view>
#undef GetCurrentTime
#include <winrt/Windows.Foundation.h>
#include <winrt/Microsoft.Terminal.Core.h>
#include "../../../../src/Porchlight.App/Native/TerminalHost.h"

namespace term = winrt::Microsoft::Terminal::Control;

// Use the real Ctrl+wheel and monitor-scale paths without desktop input or Windows settings changes.
extern "C" __declspec(dllexport) HRESULT __stdcall ChangeFixtureGeometry(void* host, wchar_t const* action) noexcept
{
    try
    {
        auto border = hostBorder(host);
        auto content = border.Child().as<term::TermControl>().Tag().as<term::ControlInteractivity>();
        std::wstring_view command{ action };
        if (command == L"zoom") content.MouseWheel({ LEFT_CTRL_PRESSED }, { 0, WHEEL_DELTA }, {}, {});
        else if (command == L"reset") content.Core().ResetFontSize();
        else if (command == L"scale" || command == L"restore-scale")
        {
            const auto scale = static_cast<float>(border.XamlRoot().RasterizationScale());
            content.Core().ScaleChanged(command == L"scale" ? scale + 0.5f : scale);
        }
        else return E_INVALIDARG;
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

// A collapsed Mark anchor forces the control to look up the link rather than selecting its text.
extern "C" __declspec(dllexport) HRESULT __stdcall ActivateFixtureLink(void* host) noexcept
{
    try
    {
        auto core = hostBorder(host).Child().as<term::TermControl>().Tag().as<term::ControlInteractivity>().Core();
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
