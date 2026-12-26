using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

internal sealed class WarningCollector : IProgress<string>
{
    readonly object gate = new();
    readonly List<string> messages = [];

    public void Report(string value)
    {
        lock (gate) messages.Add(value);
    }

    public string[] Snapshot()
    {
        lock (gate) return [.. messages];
    }
}

internal sealed class TempSettingsDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(),
        "porchlight-settings-test-" + Guid.NewGuid().ToString("N"));

    public StorageRoot Root => StorageRoot.InDirectory(Path);

    public async Task<SettingsStore> OpenSeededAsync(string toml, IProgress<string>? warnings = null)
    {
        Directory.CreateDirectory(Path);
        await File.WriteAllTextAsync(Root.SettingsPath, toml);
        return await SettingsStore.OpenAsync(Root, warnings);
    }

    public void Dispose()
    {
        if (!Directory.Exists(Path)) return;
        foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Path, recursive: true);
    }
}
