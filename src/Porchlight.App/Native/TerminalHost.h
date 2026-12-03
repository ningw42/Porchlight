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

// Mirror TermControl::_ApplyUISettings's native scrollbar visibility policy in place on both
// live panes and the Settings preview without calling UpdateControlSettings.
// If the control is not yet loaded and its ScrollBar part is not yet realized, return S_OK so
// callers keep the latest ScrollState for native initialization; missing parts on a realized
// control and wrongly typed parts normalize to E_FAIL (COMException).
inline void applyHostedScrollbar(winrt::Microsoft::Terminal::Control::TermControl const& control)
{
    using winrt::Microsoft::Terminal::Control::ScrollbarState;
    using winrt::Microsoft::UI::Xaml::Visibility;
    using winrt::Microsoft::UI::Xaml::Controls::Primitives::ScrollBar;
    using winrt::Microsoft::UI::Xaml::Controls::Primitives::ScrollingIndicatorMode;

    auto part = control.FindName(L"ScrollBar");
    if (!part)
    {
        if (control.IsLoaded()) winrt::throw_hresult(E_FAIL);
        return;
    }
    auto scrollBar = part.try_as<ScrollBar>();
    if (!scrollBar) winrt::throw_hresult(E_FAIL);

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
