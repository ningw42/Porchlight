using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(TerminalHost.Library, ExactSpelling = true)]
    static extern int ActivateFixtureLink(nint host);

    TaskCompletionSource<string>? processed;
    string? shellDigest;
    int shellCalls, clipboardWrites;
    void SetClipboardText(string text) => clipboardWrites++;
    bool failLaunch;
    readonly int uiThread = Environment.CurrentManagedThreadId;

    static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // This is the only shell boundary compiled into HyperlinkFixture, including when no driver connects.
    void OpenWithShell(string destination)
    {
        Interlocked.Increment(ref shellCalls);
        shellDigest = Environment.CurrentManagedThreadId == uiThread ? "unexpected UI thread" : Digest(destination);
        if (failLaunch) throw new Win32Exception();
    }

    async partial void ObserveFixtureDelivery(string text, Task delivery)
    {
        await delivery;
        processed?.SetResult($"{Digest(text)} {shellCalls} {shellDigest ?? "-"}");
    }

    async partial void StartHyperlinkFixture()
    {
        if (Environment.GetEnvironmentVariable("PORCHLIGHT_HYPERLINK_FIXTURE") is not { } name) return;
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var stop = lifetime.Token;
            await pipe.ConnectAsync(3000, stop);
            using var reader = new StreamReader(pipe);
            using var writer = new StreamWriter(pipe) { AutoFlush = true };
            const double share = 0.88;
            var layer = new Grid();
            foreach (double width in new[] { (1 - share) / 2, share, (1 - share) / 2 })
                layer.ColumnDefinitions.Add(new() { Width = new GridLength(width, GridUnitType.Star) });
            var second = new Border { Margin = new Thickness(0, 32, 0, 32) };
            Grid.SetColumn(second, 1);
            AutomationProperties.SetName(second, "Auxiliary");
            AutomationProperties.SetAutomationId(second, "AuxiliaryHost");
            layer.Children.Add(second);
            while (await reader.ReadLineAsync(stop) is { } command)
            {
                if (command == "mount")
                {
                    WorkspaceFrame.Children.Insert(1, layer);
                    bool mounted = await OpenAuxiliaryAsync(second, new("core-studio", "studio/t74"), share);
                    if (!mounted) WorkspaceFrame.Children.Remove(layer);
                    await writer.WriteLineAsync(mounted ? "mounted" : "refused");
                    continue;
                }
                if (command == "dismiss")
                {
                    await CloseAuxiliaryAsync();
                    WorkspaceFrame.Children.Remove(layer);
                    await writer.WriteLineAsync("dismissed");
                    continue;
                }
                if (command == "fail-close")
                {
                    second.Tag = "fail-close";
                    await writer.WriteLineAsync("armed");
                    continue;
                }
                if (command == "copies")
                {
                    await writer.WriteLineAsync(clipboardWrites.ToString());
                    continue;
                }
                if (command is not ("open" or "fail" or "retire" or "auxiliary-link")) return;
                shellCalls = 0;
                shellDigest = null;
                failLaunch = command == "fail";
                processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var host = MarshalInspectable<Border>.CreateMarshaler(command == "auxiliary-link" ? second : PaneHost))
                {
                    int hr;
                    while ((hr = ActivateFixtureLink(host.ThisPtr)) == 1) await Task.Delay(50, stop);
                    Marshal.ThrowExceptionForHR(hr);
                }
                if (command == "retire") TerminalTabs.SelectedIndex = 1;
                await writer.WriteLineAsync(await processed.Task.WaitAsync(stop));
                processed = null;
            }
        }
        catch (OperationCanceledException) when (closing) { }
    }
}
