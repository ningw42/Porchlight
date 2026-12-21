using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Porchlight.App;

public sealed partial class MainWindow
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(TerminalHost.Library, ExactSpelling = true)]
    static extern int ActivateFixtureLink(nint host);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(TerminalHost.Library, ExactSpelling = true)]
    static extern int ZoomFixture(nint host, int step);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory), DllImport(TerminalHost.Library, ExactSpelling = true)]
    static extern int ScaleFixture(nint host, float offset);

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
            while (await reader.ReadLineAsync(stop) is { } command)
            {
                if (command is "zoom-in" or "zoom-out")
                {
                    var view = cardView ?? terminalViewHost!;
                    using var host = MarshalInspectable<Border>.CreateMarshaler(view.Host);
                    int step = command == "zoom-in" ? 1 : -1;
                    Marshal.ThrowExceptionForHR(ZoomFixture(host.ThisPtr, step));
                    // Direct ControlInteractivity input bypasses the bubbling XAML wheel event.
                    view.TrackZoom(step);
                    await writer.WriteLineAsync("ok");
                    continue;
                }
                if (command is "scale" or "restore-scale")
                {
                    foreach (var view in paneViewHosts.Values.Append(cardView!))
                    {
                        using var host = MarshalInspectable<Border>.CreateMarshaler(view.Host);
                        Marshal.ThrowExceptionForHR(ScaleFixture(host.ThisPtr, command == "scale" ? 0.5f : 0));
                    }
                    await writer.WriteLineAsync("ok");
                    continue;
                }
                if (command is "spacing" or "restore-spacing")
                {
                    var options = terminalOptions.Current;
                    ApplyLiveTerminalOptions(command == "spacing"
                        ? options with { Font = options.Font with { CellWidth = "1.3", CellHeight = "1.2" } }
                        : options);
                    await writer.WriteLineAsync("ok");
                    continue;
                }
                if (command is "hold-hidden" or "hold-exit")
                {
                    // Hold the real attachment callback after native delivery, without blocking the UI thread.
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var view = command == "hold-exit" ? terminalViewHost! : paneViewHosts.Values.Single(view => view != terminalViewHost);
                    var pane = view.Mounted!;
                    bool flushed = false;
                    pane.TerminalOutput += chars => {
                        if (chars.AsSpan().SequenceEqual("\uFFFD")) flushed = true;
                        entered.TrySetResult();
                        release.Task.GetAwaiter().GetResult();
                    };
                    try
                    {
                        await writer.WriteLineAsync("armed");
                        await entered.Task.WaitAsync(stop);
                        await writer.WriteLineAsync("blocked");
                        if (await reader.ReadLineAsync(stop) != "release") return;
                    }
                    finally { release.TrySetResult(); }
                    if (command == "hold-exit")
                    {
                        await pane.Completion.WaitAsync(stop);
                        await writer.WriteLineAsync(flushed ? "flushed" : "truncated");
                    }
                    continue;
                }
                if (command == "check-fault-cleared")
                {
                    await writer.WriteLineAsync(BackstageHost.Tag == null ? "ok" : "fault still armed");
                    continue;
                }
                if (command is "fail-close" or "fail-mount")
                {
                    BackstageHost.Tag = command;
                    await writer.WriteLineAsync("armed");
                    continue;
                }
                if (command == "copies")
                {
                    await writer.WriteLineAsync(clipboardWrites.ToString());
                    continue;
                }
                if (command is not ("open" or "fail" or "retire" or "card-link")) return;
                shellCalls = 0;
                shellDigest = null;
                failLaunch = command == "fail";
                processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var host = MarshalInspectable<Border>.CreateMarshaler(command == "card-link" ? BackstageHost : terminalViewHost!.Host))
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
