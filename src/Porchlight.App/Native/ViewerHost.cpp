#include <unknwn.h>
#undef GetCurrentTime
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.System.h>
#include "TerminalHost.h"
#include <winrt/Microsoft.UI.Xaml.Input.h>
#include <winrt/Microsoft.Terminal.TerminalConnection.h>

namespace xaml = winrt::Microsoft::UI::Xaml;
namespace term = winrt::Microsoft::Terminal::Control;
using winrt::Microsoft::Terminal::TerminalConnection::ITerminalConnection;
using winrt::Windows::Foundation::IInspectable;
using winrt::Windows::Foundation::TypedEventHandler;
using winrt::Windows::System::VirtualKeyModifiers;

template<typename T> static T fromAbi(void* ptr)
{
    T value{ nullptr };
    winrt::copy_from_abi(value, ptr);
    return value;
}

// The active control owns its bindings, never the other way round.
struct ViewerKeys : winrt::implements<ViewerKeys, term::IKeyBindings>
{
    winrt::weak_ref<term::TermControl> target;
    explicit ViewerKeys(term::TermControl const& control) : target(control) {}
    bool IsKeyChordExplicitlyUnbound(term::KeyChord const&) const { return false; }
    bool TryKeyChord(term::KeyChord const& key) const
    {
        constexpr auto ctrl = VirtualKeyModifiers::Control;
        auto mods = key.Modifiers();
        if (mods != ctrl && mods != (ctrl | VirtualKeyModifiers::Shift)) return false;
        auto control = target.get();
        if (!control) return false;
        switch (key.Vkey())
        {
        case 'C':
            if (control.SelectedText(false).empty()) return false; // Pass Ctrl+C through to the program.
            control.CopySelectionToClipboard(mods == ctrl, false, false, term::CopyFormat::None);
            return true;
        case 'V':
            control.PasteTextFromClipboard();
            return true;
        }
        return false;
    }
};

// As in the settings preview, keep the TermControl itself on the XAML thread. Even an
// event's sender projected to C# would defer native destruction to managed finalization.
extern "C" __declspec(dllexport) HRESULT __stdcall MountViewerWithClipboardText(void* host, uint64_t hwnd, void* settings, void* connection, void* copy, void* paste) noexcept
{
    try
    {
        term::ControlInteractivity content(fromAbi<term::IControlSettings>(settings), nullptr, fromAbi<ITerminalConnection>(connection));
        term::TermControl control(content);
        bool attached = false;
        auto border = hostBorder(host);
        try
        {
            control.OwningHwnd(hwnd);
            control.KeyBindings(winrt::make<ViewerKeys>(control));
            using ClipboardText = TypedEventHandler<IInspectable, winrt::hstring>;
            auto onCopy = fromAbi<ClipboardText>(copy);
            auto onPaste = fromAbi<TypedEventHandler<IInspectable, ClipboardText>>(paste);
            control.WriteToClipboard([onCopy](auto&&, auto&& args) { onCopy(nullptr, args.Plain()); });
            control.PasteFromClipboard([onPaste, core = winrt::make_weak(content.Core())](auto&&, auto&&) {
                // The original paste args capture a *strong* core. Pass only a weak destination
                // across the asynchronous clipboard read, then use the same native PasteText path.
                onPaste(nullptr, [core](auto&&, winrt::hstring const& text) {
                    if (auto target = core.get()) target.PasteText(text);
                });
            });
            border.Child(control);
            attached = true;
            return S_OK;
        }
        catch (...)
        {
            try { control.Close(); } catch (...) {}
            if (attached) { try { border.Child(nullptr); } catch (...) {} }
            try { control.Detach(); } catch (...) {}
            throw;
        }
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall ApplyViewerSettings(void* host, void* settings) noexcept
{
    try
    {
        auto control = hostBorder(host).Child().as<term::TermControl>();
        control.UpdateControlSettings(fromAbi<term::IControlSettings>(settings), nullptr);
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall RefreshViewerFont(void* host, bool resetZoom) noexcept
{
    try
    {
        auto control = hostBorder(host).Child().as<term::TermControl>();
        if (resetZoom) control.ResetFontSize();
        else control.AdjustFontSize(0);
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall RefreshViewerScrollbar(void* host) noexcept
{
    try
    {
        auto control = hostBorder(host).Child().as<term::TermControl>();
        applyHostedScrollbar(control);
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall CloseViewer(void* host) noexcept
{
    try
    {
        closeHostedTerminal(host, AfterUnparent::DetachRenderer);
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall FocusViewer(void* host) noexcept
{
    try { hostBorder(host).Child().as<term::TermControl>().Focus(xaml::FocusState::Programmatic); return S_OK; }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall GetViewerFocusMarker(void* host, void** marker) noexcept
{
    try
    {
        auto border = hostBorder(host);
        auto focus = xaml::Input::FocusManager::GetFocusedElement(border.XamlRoot());
        // Only the current terminal stands for the host. Never project a foreign or retiring terminal.
        if (focus && focus == border.Child()) focus = border;
        else if (focus && focus.try_as<term::TermControl>())
        {
            *marker = nullptr;
            return S_FALSE; // Neither ordinary focus (S_OK) nor absence of focus (S_OK + null).
        }
        *marker = winrt::detach_abi(focus);
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall GetViewerSurface(void* host, void** surface) noexcept
{
    try
    {
        auto control = hostBorder(host).Child().try_as<term::TermControl>();
        *surface = control ? winrt::detach_abi(control.FindName(L"SwapChainPanel")) : nullptr;
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}
