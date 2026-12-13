#include <unknwn.h>
#undef GetCurrentTime
#include <winrt/Windows.Foundation.h>
#include <winrt/Microsoft.Terminal.Core.h>
#include "../../../../src/Porchlight.App/Native/TerminalHost.h"

namespace term = winrt::Microsoft::Terminal::Control;

// A collapsed Mark anchor forces the control to look up the link rather than selecting its text.
extern "C" __declspec(dllexport) HRESULT __stdcall ActivateFixtureLink(void* host) noexcept
{
    try
    {
        auto core = hostBorder(host).Child().as<term::TermControl>().Tag().as<term::ControlCore>();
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
