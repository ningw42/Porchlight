// #260 throwaway only: drive one actual Porchlight view at a time. No catalog or production adapter.
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Porchlight.Core.Configuration;
using Porchlight.Multiplexer;

namespace Porchlight.App;

sealed class Trial(Action<string> log) : ITerminalAttachment
{
    public TerminalSize Size;
    public ITerminalOutput Sink = null!;
    public readonly List<string> Keys = [];
    public bool Driving;
    public int Replies;
    readonly TaskCompletionSource<AttachmentEnd> end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ITerminalAttachment Start(TerminalSize size, ITerminalOutput sink, TerminalDisplay display)
    {
        Sink = sink;
        Resize(size);
        return this;
    }
    public bool IsEnding => Completion.IsCompleted;
    public Task<bool> Ready => Task.FromResult(true); // local sink installed, NOT presentation
    public Task<AttachmentEnd> Completion => end.Task;
    public void SendInput(ReadOnlySpan<byte> bytes)
    {
        if (Driving) Keys.Add(Encoding.UTF8.GetString(bytes)); // only the scripted core actions
        else log($"not forwarded: asynchronous input ({bytes.Length} bytes)");
    }
    public void SendAutomaticReply(ReadOnlySpan<byte> bytes)
    {
        log($"suppressed reply #{++Replies}: {Convert.ToHexString(bytes)}");
    }
    public void Resize(TerminalSize size) { Size = size; log($"local grid {size.Columns}x{size.Rows}"); }
    public void Focus(bool focused) { }
    public void UpdateDisplay(TerminalDisplay display) { }
    public ValueTask DisposeAsync() { end.TrySetResult(new(AttachmentEndKind.Detached, null)); return default; }
}

sealed class RexExperiment : Window
{
    readonly long origin = Stopwatch.GetTimestamp();
    readonly string root;
    readonly Wire wire;
    readonly Grid stage = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.DarkGoldenrod), RequestedTheme = ElementTheme.Dark };
    readonly object trace = new();
    readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(110));
    TerminalViewHost view = null!;
    Trial trial = null!;
    ClientWebSocket data = null!;
    Live live = null!;
    string dest = "";
    int seq;
    TerminalSize original;
    nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);
    static string Env(string name) => Environment.GetEnvironmentVariable("REX260_" + name)!;

    public RexExperiment(string dir)
    {
        root = dir;
        wire = new(Env("PIPE"), Env("SESSION"), Env("BLOCK"), Log);
        Title = "#260 · disposable Rex / TermControl prototype";
        AppWindow.Resize(new(1070, 735));
        Content = stage;
        stage.Loaded += Run;
    }
    void Log(string line)
    {
        lock (trace) File.AppendAllText(Path.Combine(root, "trace.txt"), $"{Stopwatch.GetElapsedTime(origin).TotalMilliseconds,9:F1} {line}\n");
    }
    string Command(string cmd)
    {
        string tag = $"ack{++seq}";
        File.WriteAllText(Path.Combine(root, "command.tmp"), tag + ":" + cmd);
        File.Move(Path.Combine(root, "command.tmp"), Path.Combine(root, "command"));
        return tag;
    }
    async Task<string> Ack(string tag)
    {
        var path = Path.Combine(root, tag);
        using var limit = new CancellationTokenSource(6500);
        while (!File.Exists(path)) await Task.Delay(5, limit.Token);
        return File.ReadAllText(path);
    }
    static Task Tick()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? s, object e) { CompositionTarget.Rendering -= Handler; done.SetResult(); }
        CompositionTarget.Rendering += Handler;
        return done.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }
    async Task Mount()
    {
        trial = new(Log);
        var settings = TerminalOptions.Default with { Scrollbar = ScrollbarVisibility.Always };
        var connection = new PaneConnection(trial, settings);
        view = new(new Border { Opacity = 0 });
        stage.Children.Add(view.Host);
        view.Mount((ulong)Handle, settings, connection, (_, _) => { }, (_, _) => { }, (_, _) => { });
        await connection.Ready.WaitAsync(TimeSpan.FromSeconds(5));
        view.Focus();
        await Tick();
    }
    async Task Dismiss()
    {
        await view.DismissAsync();
        stage.Children.Clear();
        await Tick();
    }
    static string Stats(double[] a) => $"buf={a[0]} view={a[1]} top={a[2]} cursor0={a[3]:F1},{a[4]:F1} paste={a[5]} cell={a[6]}x{a[7]} bar={a[8]}/{a[9]} page={a[10]}";
    static string Rows(string s, string letter, int n)
    {
        var ids = Regex.Matches(s, letter + @"(\d{4}):").Select(m => int.Parse(m.Groups[1].Value)).ToArray();
        if (ids.Length == 0) return "-";
        bool contiguous = ids.SequenceEqual(Enumerable.Range(ids[0], ids.Length));
        return $"{ids.Length} [{ids[0]}..{ids[^1]}] contiguous={contiguous} full={contiguous && ids.Length == n && ids[0] == 1}";
    }
    void Inspect(string tag)
    {
        var (info, text) = Camera.Inspect(view.Host, -1);
        File.WriteAllText(Path.Combine(dest, tag + ".txt"), text);
        string wrap = "WRAP<" + string.Concat(Enumerable.Repeat("abcdefghij", 14)) + ">END";
        Log($"{tag} {Stats(info)} H={Rows(text,"H",2100)} L={Rows(text,"L",400)} bottom={text.Contains("BOTTOM-2100")} alt={text.Contains("ALT-260")} wrap={text.Replace("\r", "").Replace("\n", "").Contains(wrap)} metadata={text.Contains("rex1;")}");
    }

    async Task Until(string marker)
    {
        await Task.Run(async () => {
            using var limit = new CancellationTokenSource(7500);
            while (live.Delivered.GetBuffer().AsSpan(0, (int)live.Delivered.Length).IndexOf(Encoding.UTF8.GetBytes(marker)) < 0)
                live.Feed(await Wire.Message(data, limit.Token));
        });
    }

    async Task Cold(string name, bool slow = false, bool both = true, bool exposed = false, bool reflow = false, bool resizeFirst = false,
        bool gate = false, bool patch = false, bool delayReader = false)
    {
        Log($"--- {name} ---");
        dest = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        await Mount();
        await wire.Attach();
        if (resizeFirst) await wire.Resize(trial.Size);
        using var camera = new Camera(Handle, origin);
        await camera.Started; // masked baseline
        if (exposed) view.Host.Opacity = 1;
        var opened = await wire.Data();
        data = opened.Socket;
        live = new(opened.Nonce, trial.Sink, Log);
        var snap = new Snapshot(data, timeout.Token, Log);
        var (primary, alt) = await Task.Run(() => snap.Decode(both, slow || delayReader, reflow ? trial.Size : null, patch));
        File.WriteAllBytes(Path.Combine(dest, "primary.vt"), primary);
        File.WriteAllBytes(Path.Combine(dest, "alternate.vt"), alt);
        Log($"VT primary={primary.Length} H={Rows(Encoding.UTF8.GetString(primary),"H",2100)} L={Rows(Encoding.UTF8.GetString(primary),"L",400)} alternate={alt.Length}");
        await Task.Run(() => {
            if (slow)
            {
                for (int i = 0; i < primary.Length; i += 32768)
                {
                    trial.Sink.Write(primary.AsSpan(i, Math.Min(32768, primary.Length - i)));
                    Log($"wrote primary @{i}");
                    if (i + 32768 < primary.Length || alt.Length != 0) Thread.Sleep(155);
                }
                if (alt.Length != 0) trial.Sink.Write(alt);
            }
            else trial.Sink.Write([.. primary, .. alt]);
        });
        Log("last TerminalOutput returned");
        var tail = snap.Tail;
        await Task.Run(() => {
            // Force the Rex APC introducer across reads; never discard the suffix.
            live.Feed(tail[..Math.Min(4, tail.Length)]);
            if (tail.Length > 4) live.Feed(tail[4..]);
        });
        if (name == "sync-release")
        {
            // Positive control: this fixture can provide a real release and marker on demand.
            await Ack(Command("release"));
            await Until("RELEASED");
            Log("live release + marker delivered under mask");
        }
        if (gate)
        {
            // Observe state, not a duration. No dispatcher barrier is assumed to flush DXGI.
            do
            {
                await Tick();
                timeout.Token.ThrowIfCancellationRequested();
                var a = Camera.Inspect(view.Host).Info;
                Log("gate " + Stats(a));
                if (a[8] == a[2] && a[9] == a[0] - a[1] && a[10] == a[1]) break;
            } while (true);
        }
        if (name.StartsWith("sync-")) Inspect("under-mask");
        view.Host.Opacity = 1;
        Log((exposed ? "already exposed " : "revealed ") + Stats(Camera.Inspect(view.Host).Info));
        var pump = name == "cut" ? Until("FLOW-DONE") : Task.CompletedTask;
        await Tick();
        Log("next XAML Rendering " + Stats(Camera.Inspect(view.Host).Info));
        await Task.Delay(430); // observation window AFTER reveal, never a readiness condition
        Inspect("cold");
        await camera.Save(dest, Log);
        await pump;
    }
    async Task End()
    {
        File.WriteAllBytes(Path.Combine(dest, "live.vt"), live.Delivered.ToArray());
        Log($"live={live.Delivered.Length} APCs={live.Metadata} suppressed={trial.Replies}");
        data.Dispose();
        await wire.Detach();
        await Dismiss();
    }
    async Task Keys()
    {
        var tag = Command("input");
        trial.Driving = true;
        foreach (var key in new[] { (int)'x', 1, 2 }) Camera.Inspect(view.Host, key);
        trial.Driving = false;
        foreach (var key in trial.Keys) await wire.Write(key);
        Log($"core x/Up/paste sent={Convert.ToHexString(Encoding.UTF8.GetBytes(string.Concat(trial.Keys)))} child={await Ack(tag)}");
        await Until("INPUT-ACK");
    }
    async Task ExitAlt()
    {
        using var camera = new Camera(Handle, origin);
        await camera.Started;
        await Ack(Command("normal"));
        await Until("RETURNED");
        await Task.Delay(300);
        Inspect("exit");
        await camera.Save(Directory.CreateDirectory(Path.Combine(dest, "exit")).FullName, Log);
    }
    async Task Scenario()
    {
        Log($"one child pid={await Ack("started")} API=65 history cap=12000");
        await wire.Open();
        await Mount();
        original = trial.Size;
        await wire.Attach();
        await wire.Resize(original);
        await Ack(Command("seed"));
        await wire.Detach();
        await Dismiss();
        await Cold("primary");
        await End();
        await Cold("bar-gate", gate: true);
        await End();
        await Cold("visible-control", slow: true, exposed: true);
        await End();
        await Cold("delayed", slow: true);
        // Reference for cold replay: watch this same child enter the alternate screen live.
        using (var camera = new Camera(Handle, origin))
        {
            await camera.Started;
            await Ack(Command("alt"));
            await Until("\x1b[6;12H");
            await Task.Delay(300);
            Inspect("reference");
            await camera.Save(Directory.CreateDirectory(Path.Combine(dest, "reference")).FullName, Log);
        }
        await End();
        await Cold("only-alt", both: false);
        await ExitAlt();
        await End();
        await Ack(Command("seed"));
        await Ack(Command("alt"));
        await Cold("both");
        await Keys();
        await ExitAlt();
        await End();
        await Ack(Command("seed"));
        await Ack(Command("alt"));
        await Cold("delayed-both", slow: true);
        await ExitAlt();
        var questions = Command("queries");
        await Until("QUERIES-DONE");
        Log("child replies " + await Ack(questions));
        Inspect("queries");
        await End();
        await Ack(Command("seed"));
        await Ack(Command("alt"));
        await Cold("bar-alt", slow: true, gate: true, patch: true);
        await End();
        await Ack(Command("sync"));
        await Cold("sync-alt", slow: true, gate: true, patch: true);
        await End();
        // Same held update. Avoid intermediate writes: one contiguous replay on a fresh view.
        await Cold("sync-batch", delayReader: true, gate: true, patch: true);
        await End();
        await Cold("sync-release", delayReader: true, gate: true, patch: true);
        await ExitAlt();
        await End();
        var flow = Command("stream");
        await Ack("flowing");
        await Cold("cut", slow: true);
        await Ack(flow);
        Inspect("joined");
        Log("live L=" + Rows(Encoding.UTF8.GetString(live.Delivered.ToArray()), "L", 400));
        await End();
        await Ack(Command("seed"));
        AppWindow.Resize(new(1490, 900));
        await Tick(); await Tick();
        await Cold("wider", gate: true);
        await End();
        await Cold("wider-reflow", gate: true, reflow: true);
        await End();
        AppWindow.Resize(new(820, 610));
        await Tick(); await Tick();
        await Cold("mismatch");
        await End();
        await Cold("reflow", reflow: true);
        await End();
        await Cold("resize-first", resizeFirst: true);
        await Ack(Command("grid"));
        await Until($"GRID-{trial.Size.Columns}x{trial.Size.Rows}!");
        Inspect("sized");
        var size = trial.Size;
        AppWindow.Resize(new(1070, 735));
        while (trial.Size == size) { timeout.Token.ThrowIfCancellationRequested(); await Tick(); }
        await wire.Resize(trial.Size);
        await Ack(Command("grid"));
        await Until($"GRID-{original.Columns}x{original.Rows}!");
        Log($"child GRID-{size.Columns}x{size.Rows}! then GRID-{original.Columns}x{original.Rows}!");
        Inspect("resized");
        await End();
    }
    async void Run(object sender, RoutedEventArgs e)
    {
        stage.Loaded -= Run;
        try { await Scenario(); File.WriteAllText(Path.Combine(root, "done"), "ok"); }
        catch (Exception ex) { Log(ex.ToString()); }
        finally
        {
            data?.Dispose();
            wire.Dispose();
            if (stage.Children.Count != 0 && view.Mounted != null) await view.DismissAsync();
            Close();
        }
    }
}
