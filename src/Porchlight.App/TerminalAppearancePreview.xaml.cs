using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Porchlight.Core.Configuration;
using Windows.Foundation;

namespace Porchlight.App;

public sealed partial class TerminalAppearancePreview : UserControl
{
    internal ulong OwningHwnd { private get; set; }
    PreviewConnection? output;
    ControlSettings? installed;
    TerminalAppearanceSession? session;
    internal event Action<Size>? CellMeasured;

    sealed class PreviewTarget(TerminalAppearancePreview owner) : ITerminalAppearanceTarget
    {
        public void Apply(AppearanceStep step)
        {
            switch (step.Kind)
            {
                case AppearanceStepKind.RefreshScrollbar:
                {
                    var current = owner.installed ?? throw new InvalidOperationException("Preview settings are not initialized.");
                    current.SetScrollbar(step.Next);
                    try { PreviewHost.RefreshScrollbar(owner.TerminalPreviewSample); }
                    catch { current.SetScrollbar(step.Previous!); throw; }
                    break;
                }
                case AppearanceStepKind.ReloadSettings:
                {
                    PreviewConnection? pendingConnection = null;
                    try
                    {
                        var settings = new ControlSettings(step.Next);
                        ToolTipService.SetToolTip(owner.TerminalPreviewSample, settings.FontFace);
                        var connection = owner.output ?? (pendingConnection = new PreviewConnection(owner.DispatcherQueue, owner.FitSample));
                        connection.CursorBlink = step.Next.BlinkEnabled;
                        PreviewHost.Show(owner.TerminalPreviewSample, owner.OwningHwnd, settings, connection);
                        owner.output = connection;
                        pendingConnection = null;
                        owner.installed = settings;
                        connection.Refresh();
                    }
                    catch
                    {
                        pendingConnection?.Close();
                        throw;
                    }
                    break;
                }
                default:
                    throw new InvalidOperationException($"Unsupported preview appearance step: {step.Kind}.");
            }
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
        if (output == null) return;
        output.Close();
        output = null;
        installed = null;
        PreviewHost.Close(TerminalPreviewSample);
    }

    internal void ApplyAppearance(TerminalAppearance appearance)
    {
        AutomationProperties.SetHelpText(TerminalPreviewSample, appearance.BlinkEnabled
            ? $"Blinking {appearance.Cursor} cursor" : $"{appearance.Cursor} cursor");
        session ??= new TerminalAppearanceSession(new PreviewTarget(this), initial: null, AppearanceDispatchMode.ScrollbarOnly);
        try
        {
            session.Apply(appearance);
        }
        catch (Exception ex) when (TerminalAppearanceState.IsNativeFailure(ex))
        {
            try { Close(); }
            catch (Exception closeEx) when (TerminalAppearanceState.IsNativeFailure(closeEx)) { }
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
