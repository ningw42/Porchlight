#pragma once
#include <exception>
#include <winrt/Microsoft.UI.Xaml.h>
#include <winrt/Microsoft.UI.Xaml.Controls.h>
#include <winrt/Microsoft.Terminal.Control.h>

// A managed Border is passed as IInspectable, not as the control's default interface.
inline winrt::Microsoft::UI::Xaml::Controls::Border hostBorder(void* ptr)
{
    winrt::Windows::Foundation::IInspectable host{ nullptr };
    winrt::copy_from_abi(host, ptr);
    return host.as<winrt::Microsoft::UI::Xaml::Controls::Border>();
}

enum class AfterUnparent { Release, DetachRenderer };

// Keep the last reference on the UI thread, even if Close fails. Only a live terminal view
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
