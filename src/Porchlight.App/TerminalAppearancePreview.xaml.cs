using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Porchlight.App;

public sealed partial class TerminalAppearancePreview : UserControl
{
    internal ulong OwningHwnd { private get; set; }
    PreviewConnection? output;
    ControlSettings? installed;
    TerminalAppearance? applied;
    internal event Action<Size>? CellMeasured;

    public TerminalAppearancePreview()
    {
        InitializeComponent();
        Unloaded += (_, _) => Close();
    }

    internal void Close()
    {
        if (output == null) return;
        output.Close();
        output = null;
        installed = null;
        applied = null;
        PreviewHost.Close(TerminalPreviewSample);
    }

    internal void ApplyAppearance(TerminalAppearance appearance)
    {
        AutomationProperties.SetHelpText(TerminalPreviewSample, appearance.BlinkEnabled
            ? $"Blinking {appearance.Cursor} cursor" : $"{appearance.Cursor} cursor");
        PreviewConnection? pendingConnection = null;
        try
        {
            if (output is not null && installed is { } currentSettings && applied is { } previous)
            {
                var (prevFont, prevScheme, prevCursor, prevBlink, prevScrollbar) = previous;
                var (nextFont, nextScheme, nextCursor, nextBlink, nextScrollbar) = appearance;
                if (nextFont == prevFont && nextScheme == prevScheme && nextCursor == prevCursor && nextBlink == prevBlink)
                {
                    if (nextScrollbar == prevScrollbar) return;
                    currentSettings.SetScrollbar(appearance);
                    PreviewHost.RefreshScrollbar(TerminalPreviewSample);
                    applied = appearance;
                    return;
                }
            }

            var settings = appearance.CreateSettings();
            ToolTipService.SetToolTip(TerminalPreviewSample, settings.FontFace);
            var connection = output ?? (pendingConnection = new PreviewConnection(DispatcherQueue, FitSample));
            connection.CursorBlink = appearance.BlinkEnabled;
            PreviewHost.Show(TerminalPreviewSample, OwningHwnd, settings, connection);
            output = connection;
            pendingConnection = null;
            installed = settings;
            applied = appearance;
            connection.Refresh();
        }
        catch (Exception ex) when (TerminalAppearance.IsNativeFailure(ex))
        {
            pendingConnection?.Close();
            try { Close(); }
            catch (Exception closeEx) when (TerminalAppearance.IsNativeFailure(closeEx)) { }
            TerminalPreviewSample.Child = new TextBlock { Text = "Terminal preview unavailable.", Margin = new(12) };
        }
    }

    void FitSample(PreviewConnection source, uint prefixLines)
    {
        if (source != output) return;
        var cell = PreviewHost.Fit(TerminalPreviewSample, prefixLines);
        CellMeasured?.Invoke(cell);
    }
}
