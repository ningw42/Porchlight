#include <unknwn.h>
#include <windows.graphics.capture.interop.h>
#include <memory>
#undef GetCurrentTime
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.System.h>
#include "TerminalHost.h"
#include <winrt/Microsoft.UI.Xaml.Input.h>
#include <winrt/Microsoft.UI.Input.h>
#include <winrt/Microsoft.Terminal.TerminalConnection.h>

namespace xaml = winrt::Microsoft::UI::Xaml;
namespace term = winrt::Microsoft::Terminal::Control;
using winrt::Microsoft::Terminal::TerminalConnection::ITerminalConnection;
using Inspectable = winrt::Windows::Foundation::IInspectable;
using winrt::Windows::Foundation::TypedEventHandler;
using winrt::Windows::System::VirtualKeyModifiers;
#include "RexPrototype.h"

template<typename T> static T fromAbi(void* ptr)
{
    T value{ nullptr };
    winrt::copy_from_abi(value, ptr);
    return value;
}

// The active control owns its bindings, never the other way round.
struct TerminalViewKeys : winrt::implements<TerminalViewKeys, term::IKeyBindings>
{
    winrt::weak_ref<term::TermControl> target;
    explicit TerminalViewKeys(term::TermControl const& control) : target(control) {}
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

#ifdef HYPERLINK_FIXTURE
static bool takeFixtureFault(xaml::Controls::Border const& border, winrt::hstring const& expected)
{
    auto fault = border.Tag();
    if (!fault || winrt::unbox_value<winrt::hstring>(fault) != expected) return false;
    border.Tag(nullptr);
    return true;
}
#endif

// RoutedEventArgs.OriginalSource can keep the terminal alive just like a projected sender.
// Revoke before closing the control, including on a partially failed mount.
struct TerminalViewSubscriptions
{
    xaml::UIElement::GotFocus_revoker got;
    xaml::UIElement::LostFocus_revoker lost;
    term::ControlCore::FontSizeChanged_revoker fontSize;
    xaml::UIElement::PointerWheelChanged_revoker wheel;
};

extern "C" __declspec(dllexport) HRESULT __stdcall MountTerminalView(void* host, uint64_t hwnd, void* settings, void* connection,
    void* copy, void* paste, void* open, void* focus, void* measureCell, void* zoom, TerminalViewSubscriptions** subscriptions) noexcept
{
    try
    {
        auto border = hostBorder(host);
        term::ControlInteractivity content(fromAbi<term::IControlSettings>(settings), nullptr, fromAbi<ITerminalConnection>(connection));
        term::TermControl control(content);
        try
        {
            control.Tag(content); // #260: expose the native core to probe input only.
            control.OwningHwnd(hwnd);
            control.KeyBindings(winrt::make<TerminalViewKeys>(control));
            using TextHandler = TypedEventHandler<Inspectable, winrt::hstring>;
            auto onCopy = fromAbi<TextHandler>(copy);
            auto onPaste = fromAbi<TypedEventHandler<Inspectable, TextHandler>>(paste);
            auto onOpen = fromAbi<TextHandler>(open);
            control.OpenHyperlink([onOpen](auto&&, auto&& args) { onOpen(nullptr, args.Uri()); });
            control.WriteToClipboard([onCopy](auto&&, auto&& args) { onCopy(nullptr, args.Plain()); });
            control.PasteFromClipboard([onPaste, core = winrt::make_weak(content.Core())](auto&&, auto&&) {
                // The original paste args capture a *strong* core. Pass only a weak destination
                // across the asynchronous clipboard read, then use the same native PasteText path.
                onPaste(nullptr, [core](auto&&, winrt::hstring const& text) {
                    if (auto target = core.get()) target.PasteText(text);
                });
            });
            auto onFocus = fromAbi<TypedEventHandler<Inspectable, bool>>(focus);
            auto events = std::make_unique<TerminalViewSubscriptions>();
            events->got = border.GotFocus(winrt::auto_revoke, [onFocus](auto&&, auto&&) { onFocus(nullptr, true); });
            events->lost = border.LostFocus(winrt::auto_revoke, [onFocus](auto&&, auto&&) { onFocus(nullptr, false); });
            // TermControl handles VT mouse reports and leaves its Ctrl+wheel zoom unhandled.
            // Observe the bubbling gesture without changing its routing or replaying the input.
            auto onZoom = fromAbi<TypedEventHandler<Inspectable, int32_t>>(zoom);
            events->wheel = control.PointerWheelChanged(winrt::auto_revoke, [onZoom](auto&&, auto&& args) {
                constexpr auto ctrl = VirtualKeyModifiers::Control;
                if (args.Handled() || (args.KeyModifiers() & (ctrl | VirtualKeyModifiers::Shift)) != ctrl) return;
                auto wheel = args.GetCurrentPoint(nullptr).Properties();
                // ControlInteractivity steps down only for a negative vertical delta.
                onZoom(nullptr, !wheel.IsHorizontalMouseWheel() && wheel.MouseWheelDelta() < 0 ? -1 : 1);
            });
            // Parenting can initialize the renderer and start the connection synchronously.
            auto measure = fromAbi<TypedEventHandler<int32_t, int32_t>>(measureCell);
            events->fontSize = content.Core().FontSizeChanged(winrt::auto_revoke, [measure](auto&&, auto&& args) {
                measure(args.Width(), args.Height());
            });
#ifdef HYPERLINK_FIXTURE
            if (takeFixtureFault(border, L"fail-mount")) winrt::throw_hresult(E_FAIL);
#endif
            border.Child(control);
            *subscriptions = events.release();
            return S_OK;
        }
        catch (...)
        {
            try { control.Close(); } catch (...) {}
            // A failed mount may not have installed the child. Never detach it while parented.
            try
            {
                if (border.Child() == control) border.Child(nullptr);
                control.Detach();
            }
            catch (...) {}
            throw;
        }
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall ApplyTerminalViewSettings(void* host, void* settings) noexcept
{
    try
    {
        auto control = hostBorder(host).Child().as<term::TermControl>();
        control.UpdateControlSettings(fromAbi<term::IControlSettings>(settings), nullptr);
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall CloseTerminalView(void* host, TerminalViewSubscriptions* subscriptions) noexcept
{
    delete subscriptions;
    try
    {
        closeHostedTerminal(host, AfterUnparent::DetachRenderer);
#ifdef HYPERLINK_FIXTURE
        // Exercise a native cleanup error after releasing the real renderer.
        if (takeFixtureFault(hostBorder(host), L"fail-close")) return E_FAIL;
#endif
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall SetTerminalViewEnabled(void* host, int enabled) noexcept
{
    try
    {
        auto control = hostBorder(host).Child().as<term::TermControl>();
        control.IsTabStop(enabled != 0);
        control.IsEnabled(enabled != 0);
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall FocusTerminalView(void* host) noexcept
{
    try { hostBorder(host).Child().as<term::TermControl>().Focus(xaml::FocusState::Programmatic); return S_OK; }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall GetTerminalViewFocusMarker(void* host, void** marker) noexcept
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

extern "C" __declspec(dllexport) HRESULT __stdcall GetTerminalViewSwapChainPanel(void* host, void** panel) noexcept
{
    try
    {
        auto control = hostBorder(host).Child().try_as<term::TermControl>();
        *panel = control ? winrt::detach_abi(control.FindName(L"SwapChainPanel")) : nullptr;
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}
