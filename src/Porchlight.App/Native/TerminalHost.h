#pragma once
#include <exception>
#include <winrt/Microsoft.UI.Xaml.h>
#include <winrt/Microsoft.UI.Xaml.Controls.h>
#include <winrt/Microsoft.UI.Xaml.Controls.Primitives.h>
#include <winrt/Microsoft.Terminal.Control.h>

// A managed Border is passed as IInspectable, not as the control's default interface.
inline winrt::Microsoft::UI::Xaml::Controls::Border hostBorder(void* ptr)
{
    winrt::Windows::Foundation::IInspectable host{ nullptr };
    winrt::copy_from_abi(host, ptr);
    return host.as<winrt::Microsoft::UI::Xaml::Controls::Border>();
}

// Missing and wrongly typed ScrollBar template parts both normalize to E_FAIL (COMException)
// so managed callers handle them through the native appearance failure path rather than InvalidCastException.
inline winrt::Microsoft::UI::Xaml::Controls::Primitives::ScrollBar requireHostedScrollBar(
    winrt::Microsoft::Terminal::Control::TermControl const& control)
{
    using winrt::Microsoft::UI::Xaml::Controls::Primitives::ScrollBar;
    auto part = control.FindName(L"ScrollBar");
    auto scrollBar = part ? part.try_as<ScrollBar>() : nullptr;
    if (!scrollBar) winrt::throw_hresult(E_FAIL);
    return scrollBar;
}

// Mirror TermControl::_ApplyUISettings's native scrollbar visibility policy in place
// without calling UpdateControlSettings (which would reset program colors and cursor shape).
inline void applyHostedScrollbar(winrt::Microsoft::Terminal::Control::TermControl const& control)
{
    using winrt::Microsoft::Terminal::Control::ScrollbarState;
    using winrt::Microsoft::UI::Xaml::Visibility;
    using winrt::Microsoft::UI::Xaml::Controls::Primitives::ScrollingIndicatorMode;

    auto scrollBar = requireHostedScrollBar(control);
    if (control.Settings().ScrollState() == ScrollbarState::Hidden)
    {
        scrollBar.IndicatorMode(ScrollingIndicatorMode::None);
        scrollBar.Visibility(Visibility::Collapsed);
    }
    else
    {
        scrollBar.IndicatorMode(ScrollingIndicatorMode::MouseIndicator);
        scrollBar.Visibility(Visibility::Visible);
    }
}

enum class AfterUnparent { Release, DetachRenderer };

// Keep the last reference on the UI thread, even if Close fails. Only a live viewer
// needs explicit renderer teardown. XAML must never try to focus a detached control.
inline void closeHostedTerminal(void* host, AfterUnparent policy)
{
    auto border = hostBorder(host);
    auto terminal = border.Child().try_as<winrt::Microsoft::Terminal::Control::TermControl>();
    if (!terminal) return;
    std::exception_ptr closeError;
    try { terminal.Close(); }
    catch (...) { closeError = std::current_exception(); }
    try
    {
        border.Child(nullptr);
        if (policy == AfterUnparent::DetachRenderer) terminal.Detach();
    }
    catch (...) { if (!closeError) throw; }
    if (closeError) std::rethrow_exception(closeError);
}
