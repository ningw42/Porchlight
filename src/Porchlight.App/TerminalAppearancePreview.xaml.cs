using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Porchlight.App;

public sealed partial class TerminalAppearancePreview : UserControl
{
    internal ulong OwningHwnd { private get; set; }
    PreviewConnection? output;
    internal event Action<Size>? CellMeasured;

    public TerminalAppearancePreview()
    {
        InitializeComponent();
        Unloaded += (_, _) => Close();
    }

    internal void Close()
    {
        var current = output;
        output = null;
        current?.Close();
        if (current != null || TerminalPreviewSample.Child is not (null or TextBlock))
            PreviewHost.Close(TerminalPreviewSample);
    }

    internal void ApplyAppearance(TerminalAppearance appearance)
    {
        AutomationProperties.SetHelpText(TerminalPreviewSample, appearance.BlinkEnabled
            ? $"Blinking {appearance.Cursor} cursor" : $"{appearance.Cursor} cursor");
        PreviewConnection? pendingConnection = null;
        try
        {
            var settings = appearance.CreateSettings();
            ToolTipService.SetToolTip(TerminalPreviewSample, settings.FontFace);
            var connection = output ?? (pendingConnection = new PreviewConnection(DispatcherQueue, FitSample));
            connection.CursorBlink = appearance.BlinkEnabled;
            PreviewHost.Show(TerminalPreviewSample, OwningHwnd, settings, connection);
            output = connection;
            pendingConnection = null;
            connection.Refresh();
        }
        catch (Exception ex) when (TerminalAppearance.IsNativeFailure(ex))
        {
            pendingConnection?.Close();
            FailPreview();
        }
    }

    void FailPreview()
    {
        try { Close(); }
        catch (Exception ex) when (TerminalAppearance.IsNativeFailure(ex))
        {
            output = null;
            TerminalPreviewSample.Child = null;
        }
        TerminalPreviewSample.Child = new TextBlock { Text = "Terminal preview unavailable.", Margin = new(12) };
    }

    void FitSample(PreviewConnection source, uint prefixLines)
    {
        if (source != output) return;
        var cell = PreviewHost.Fit(TerminalPreviewSample, prefixLines);
        CellMeasured?.Invoke(cell);
    }
}
