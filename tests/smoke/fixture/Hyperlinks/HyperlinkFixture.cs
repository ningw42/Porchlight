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
                if (command is "hold-hidden" or "hold-exit")
                {
                    // Hold the real attachment callback after native delivery, without blocking the UI thread.
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var view = command == "hold-exit" ? viewerHost! : roots.Values.Single(view => view != viewerHost);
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
                if (command == "fail-close")
                {
                    BackstageHost.Tag = "fail-close";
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
                using (var host = MarshalInspectable<Border>.CreateMarshaler(command == "card-link" ? BackstageHost : viewerHost!.Host))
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
