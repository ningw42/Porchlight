using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using Windows.Foundation;

namespace Porchlight.App;

public sealed partial class TerminalAppearancePreview : UserControl
{
    internal ulong OwningHwnd { private get; set; }
    PreviewConnection? output;
    TerminalOptions? applied;
    internal event Action<Size>? CellMeasured;

    public TerminalAppearancePreview()
    {
        InitializeComponent();
        Unloaded += (_, _) => Close();
    }

    internal void Close()
    {
        applied = null;
        if (output == null) return;
        output.Close();
        output = null;
        PreviewHost.Close(TerminalPreviewSample);
    }

    internal void ApplyTerminalOptions(TerminalOptions options)
    {
        if (applied is not null && options.RendersSamePreviewAs(applied)) return;
        PreviewConnection? pendingConnection = null;
        try
        {
            AutomationProperties.SetHelpText(TerminalPreviewSample, options.BlinkEnabled
                ? $"Blinking {options.Cursor} cursor" : $"{options.Cursor} cursor");
            var settings = new ControlSettings(options);
            ToolTipService.SetToolTip(TerminalPreviewSample, settings.FontFace);
            var connection = output ?? (pendingConnection = new PreviewConnection(DispatcherQueue, FitSample));
            connection.CursorBlink = options.BlinkEnabled;
            PreviewHost.Show(TerminalPreviewSample, OwningHwnd, settings, connection);
            output = connection;
            pendingConnection = null;
            applied = options;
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
