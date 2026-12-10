using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using Windows.Foundation;

namespace Porchlight.App;

public sealed partial class TerminalAppearancePreview : UserControl
{
    internal ulong OwningHwnd { private get; set; }
    PreviewTarget? target;
    TerminalAppearanceSession? session;
    internal event Action<Size>? CellMeasured;

    sealed class PreviewTarget(TerminalAppearancePreview owner) : ITerminalAppearanceTarget
    {
        PreviewConnection? output;

        public void ReloadSettings(TerminalAppearance appearance)
        {
            PreviewConnection? pendingConnection = null;
            try
            {
                var settings = new ControlSettings(appearance);
                ToolTipService.SetToolTip(owner.TerminalPreviewSample, settings.FontFace);
                var connection = output ?? (pendingConnection = new PreviewConnection(owner.DispatcherQueue, FitSample)
                    { CursorBlink = appearance.BlinkEnabled });
                PreviewHost.Show(owner.TerminalPreviewSample, owner.OwningHwnd, settings, connection);
                output = connection;
                pendingConnection = null;
                connection.Refresh();
            }
            catch
            {
                pendingConnection?.Close();
                throw;
            }
        }

        public void SetCursorBlink(bool enabled)
        {
            var connection = output ?? throw new InvalidOperationException("Preview is not mounted.");
            connection.CursorBlink = enabled;
            connection.Refresh();
        }

        internal void Close()
        {
            if (output == null) return;
            output.Close();
            output = null;
            PreviewHost.Close(owner.TerminalPreviewSample);
        }

        void FitSample(PreviewConnection source, uint prefixLines)
        {
            if (source != output) return;
            var cell = PreviewHost.Fit(owner.TerminalPreviewSample, prefixLines);
            owner.CellMeasured?.Invoke(cell);
        }
    }

    public TerminalAppearancePreview()
    {
        InitializeComponent();
        Unloaded += (_, _) => Close();
    }

    internal void Close()
    {
        session?.Revoke();
        session = null;
        var current = target;
        target = null;
        current?.Close();
    }

    internal void ApplyAppearance(TerminalAppearance appearance)
    {
        AutomationProperties.SetHelpText(TerminalPreviewSample, appearance.BlinkEnabled
            ? $"Blinking {appearance.Cursor} cursor" : $"{appearance.Cursor} cursor");
        if (session == null)
        {
            target = new PreviewTarget(this);
            session = new TerminalAppearanceSession(target, initial: null);
        }
        try
        {
            // Unlike a live program, the specimen always has a definite blink mode.
            session.Apply(appearance with { Blink = appearance.BlinkEnabled });
        }
        catch (Exception ex) when (TerminalHost.IsNativeFailure(ex))
        {
            try { Close(); }
            catch (Exception closeEx) when (TerminalHost.IsNativeFailure(closeEx)) { }
            TerminalPreviewSample.Child = new TextBlock { Text = "Terminal preview unavailable.", Margin = new(12) };
        }
    }
}
