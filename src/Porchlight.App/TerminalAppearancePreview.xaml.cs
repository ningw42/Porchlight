using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using Windows.Foundation;

namespace Porchlight.App;

public sealed partial class TerminalAppearancePreview : UserControl, ITerminalOptionsTarget
{
    internal ulong OwningHwnd { private get; set; }
    PreviewConnection? output;
    TerminalOptionsSession? session;
    internal event Action<Size>? CellMeasured;

    public TerminalAppearancePreview()
    {
        InitializeComponent();
        Unloaded += (_, _) => Close();
    }

    internal void Close()
    {
        session = null;
        if (output == null) return;
        output.Close();
        output = null;
        PreviewHost.Close(TerminalPreviewSample);
    }

    internal void ApplyTerminalOptions(TerminalOptions options)
    {
        session ??= new TerminalOptionsSession(this, TerminalOptionsDispatchMode.Preview);
        try { session.Apply(options); }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex))
        {
            try { Close(); }
            catch (Exception closeEx) when (TerminalHost.IsNativeFailure(closeEx)) { }
            TerminalPreviewSample.Child = new TextBlock { Text = "Terminal preview unavailable.", Margin = new(12) };
        }
    }

    void ITerminalOptionsTarget.Apply(TerminalOptionsStep step)
    {
        if (step.Kind != TerminalOptionsStepKind.ReloadSettings) throw new ArgumentOutOfRangeException(nameof(step));
        var options = step.Options;
        AutomationProperties.SetHelpText(TerminalPreviewSample, options.BlinkEnabled
            ? $"Blinking {options.Cursor} cursor" : $"{options.Cursor} cursor");
        PreviewConnection? pendingConnection = null;
        try
        {
            var settings = new ControlSettings(options);
            ToolTipService.SetToolTip(TerminalPreviewSample, settings.FontFace);
            var connection = output ?? (pendingConnection = new PreviewConnection(DispatcherQueue, FitSample));
            connection.CursorBlink = options.BlinkEnabled;
            PreviewHost.Show(TerminalPreviewSample, OwningHwnd, settings, connection);
            output = connection;
            pendingConnection = null;
            connection.Refresh();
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
