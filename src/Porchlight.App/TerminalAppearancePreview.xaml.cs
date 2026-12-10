using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using Windows.Foundation;

namespace Porchlight.App;

public sealed partial class TerminalAppearancePreview : UserControl
{
    internal ulong OwningHwnd { private get; set; }
    PreviewConnection? output;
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
        applied = null;
        PreviewHost.Close(TerminalPreviewSample);
    }

    internal void ApplyAppearance(TerminalAppearance appearance)
    {
        if (appearance == applied) return;
        AutomationProperties.SetHelpText(TerminalPreviewSample, appearance.BlinkEnabled
            ? $"Blinking {appearance.Cursor} cursor" : $"{appearance.Cursor} cursor");
        PreviewConnection? pendingConnection = null;
        try
        {
            var settings = new ControlSettings(appearance);
            ToolTipService.SetToolTip(TerminalPreviewSample, settings.FontFace);
            var connection = output ?? (pendingConnection = new PreviewConnection(DispatcherQueue, FitSample));
            connection.CursorBlink = appearance.BlinkEnabled;
            PreviewHost.Show(TerminalPreviewSample, OwningHwnd, settings, connection);
            output = connection;
            pendingConnection = null;
            applied = appearance;
            connection.Refresh();
        }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex))
        {
            try { Close(); }
            catch (Exception closeEx) when (TerminalHost.IsNativeFailure(closeEx)) { }
            TerminalPreviewSample.Child = new TextBlock { Text = "Terminal preview unavailable.", Margin = new(12) };
        }
        finally { pendingConnection?.Close(); }
    }

    void FitSample(PreviewConnection source, uint prefixLines)
    {
        if (source != output) return;
        var cell = PreviewHost.Fit(TerminalPreviewSample, prefixLines);
        CellMeasured?.Invoke(cell);
    }
}
