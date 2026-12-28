// Throwaway #260 instrumentation. Never project TermControl into managed code.
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Microsoft.UI.Xaml.Media.h>
#include <winrt/Microsoft.UI.Xaml.Controls.Primitives.h>

extern "C" __declspec(dllexport) HRESULT __stdcall CaptureOnlyThisWindow(HWND hwnd, void** result) noexcept
{
    try
    {
        using winrt::Windows::Graphics::Capture::GraphicsCaptureItem;
        auto factory = winrt::get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        return factory->CreateForWindow(hwnd, winrt::guid_of<GraphicsCaptureItem>(), result);
    }
    catch (...) { return winrt::to_hresult(); }
}

using Bar = xaml::Controls::Primitives::ScrollBar;
static Bar scrollBar(xaml::DependencyObject const& node)
{
    if (auto bar = node.try_as<Bar>()) return bar;
    using Tree = xaml::Media::VisualTreeHelper;
    for (int i = 0; i < Tree::GetChildrenCount(node); ++i)
        if (auto bar = scrollBar(Tree::GetChild(node, i))) return bar;
    return nullptr;
}

extern "C" __declspec(dllexport) HRESULT __stdcall ProbeView(void* host, int action, double* info, void** buffer) noexcept
{
    try
    {
        const auto control = hostBorder(host).Child().as<term::TermControl>();
        const auto core = control.Tag().as<term::ControlInteractivity>().Core();
        if (action > 0)
        {
            if (action == 1) {
                core.TrySendKeyEvent(VK_UP, 0x48, { ENHANCED_KEY }, true);
                core.TrySendKeyEvent(VK_UP, 0x48, { ENHANCED_KEY }, false);
            }
            else if (action == 2) core.PasteText(L"paste");
            else core.SendCharEvent(static_cast<char16_t>(action), 0, {});
            return S_OK;
        }
        auto cell = control.CharacterDimensions();
        auto cur = control.CursorPositionInDips();
        info[0] = control.BufferHeight();
        info[1] = control.ViewHeight();
        info[2] = control.ScrollOffset();
        info[3] = cur.X / cell.Width;
        info[4] = cur.Y / cell.Height;
        info[5] = core.BracketedPasteEnabled();
        info[6] = cell.Width;
        info[7] = cell.Height;
        if (auto bar = scrollBar(control)) {
            info[8] = bar.Value();
            info[9] = bar.Maximum();
            info[10] = bar.ViewportSize();
        } else info[9] = -1;
        if (action == -1) *buffer = winrt::detach_abi(control.ReadEntireBuffer());
        return S_OK;
    }
    catch (...) { return winrt::to_hresult(); }
}
