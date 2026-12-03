#pragma once
#include <exception>
#include <vector>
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

struct PendingScrollbarSync
{
    winrt::weak_ref<winrt::Microsoft::Terminal::Control::TermControl> control;
    winrt::event_token token{};
};

inline std::vector<PendingScrollbarSync>& pendingScrollbarSyncs()
{
    thread_local std::vector<PendingScrollbarSync> entries;
    return entries;
}

inline void cancelPendingScrollbarSync(winrt::Microsoft::Terminal::Control::TermControl const& control)
{
    auto& entries = pendingScrollbarSyncs();
    std::erase_if(entries, [&](PendingScrollbarSync const& entry) {
        auto target = entry.control.get();
        if (!target) return true;
        if (target == control)
        {
            try { target.Loaded(entry.token); }
            catch (...) {}
            return true;
        }
        return false;
    });
}

inline void applyHostedScrollbarState(
    winrt::Microsoft::Terminal::Control::TermControl const& control,
    winrt::Microsoft::UI::Xaml::Controls::Primitives::ScrollBar const& scrollBar)
{
    using winrt::Microsoft::Terminal::Control::ScrollbarState;
    using winrt::Microsoft::UI::Xaml::Visibility;
    using winrt::Microsoft::UI::Xaml::Controls::Primitives::ScrollingIndicatorMode;

    if (control.Settings().ScrollState() == ScrollbarState::Hidden)
    {
        scrollBar.IndicatorMode(ScrollingIndicatorMode::None);
        scrollBar.Visibility(Visibility::Collapsed);
        return;
    }

    scrollBar.Visibility(Visibility::Visible);
    // Pulsing IndicatorMode through TouchIndicator (rather than None, whose NoIndicator
    // storyboard zeroes track/arrow opacities even when already in ExpandedWithoutAnimation)
    // runs ScrollBar::RefreshTrackLayout -> ChangeVisualState -> ScrollBarVisualStateManager::GoToStateCore
    // against the live ScrollState without clobbering an already-expanded Always scrollbar.
    if (scrollBar.IndicatorMode() == ScrollingIndicatorMode::MouseIndicator)
        scrollBar.IndicatorMode(ScrollingIndicatorMode::TouchIndicator);
    scrollBar.IndicatorMode(ScrollingIndicatorMode::MouseIndicator);
}

inline void syncHostedScrollbar(winrt::Microsoft::Terminal::Control::TermControl const& control)
{
    using winrt::Microsoft::UI::Xaml::Controls::Primitives::ScrollBar;

    auto part = control.FindName(L"ScrollBar");
    if (part)
    {
        auto scrollBar = part.as<ScrollBar>();
        applyHostedScrollbarState(control, scrollBar);
        if (control.IsLoaded())
        {
            cancelPendingScrollbarSync(control);
            return;
        }
    }
    else if (control.IsLoaded())
    {
        winrt::throw_hresult(E_FAIL);
    }

    // Edits arriving before template/visual-tree realization apply once on Loaded against live ScrollState.
    auto& entries = pendingScrollbarSyncs();
    std::erase_if(entries, [](PendingScrollbarSync const& entry) { return !entry.control.get(); });
    for (auto const& entry : entries)
        if (entry.control.get() == control) return;

    auto weak = winrt::make_weak(control);
    auto token = control.Loaded([weak](auto&&, auto&&) {
        auto target = weak.get();
        if (!target)
        {
            std::erase_if(pendingScrollbarSyncs(), [](PendingScrollbarSync const& entry) { return !entry.control.get(); });
            return;
        }
        cancelPendingScrollbarSync(target);
        try
        {
            if (auto found = target.FindName(L"ScrollBar"))
                if (auto scrollBar = found.try_as<ScrollBar>())
                    applyHostedScrollbarState(target, scrollBar);
        }
        catch (...) {}
    });
    entries.push_back({ std::move(weak), token });
}

enum class AfterUnparent { Release, DetachRenderer };

// Keep the last reference on the UI thread, even if Close fails. Only a live viewer
// needs explicit renderer teardown. XAML must never try to focus a detached control.
inline void closeHostedTerminal(void* host, AfterUnparent policy)
{
    auto border = hostBorder(host);
    auto terminal = border.Child().try_as<winrt::Microsoft::Terminal::Control::TermControl>();
    if (!terminal) return;
    cancelPendingScrollbarSync(terminal);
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
