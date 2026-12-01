using System.Text;
using Tomlyn;
using Tomlyn.Model;

namespace Porchlight.Core.Configuration;

/// Debounced, atomic TOML settings store with per-section typed adapters and fidelity-preserving patching.
public sealed class SettingsStore
{
    static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(250);
    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    static readonly TomlTable EmptyTable = new();

    sealed class SectionState(object value, bool blocked, string? blockReason = null)
    {
        public object Value = value;
        public readonly bool Blocked = blocked;
        public readonly string? BlockReason = blockReason;
        public bool DirtyWhileBlocked;
    }

    readonly object gate = new();
    readonly StorageRoot? root;
    readonly TomlTable document;
    readonly IProgress<string>? warnings;
    readonly TimeSpan debounce;
    readonly Dictionary<string, SectionState> sections = new(StringComparer.Ordinal);
    readonly bool fileBlocked;
    readonly string? fileBlockReason;

    bool dirtyWhileFileBlocked;
    long revision;
    long persistedRevision;
    bool flushRequested;
    CancellationTokenSource? debounceCts;
    Task? writerTask;
    Exception? lastWriteError;

    private SettingsStore(StorageRoot? root, TomlTable document, bool fileBlocked, string? fileBlockReason,
        IProgress<string>? warnings, TimeSpan debounce)
    {
        this.root = root;
        this.document = document;
        this.fileBlocked = fileBlocked;
        this.fileBlockReason = fileBlockReason;
        this.warnings = warnings;
        this.debounce = debounce;
    }

    public static Task<SettingsStore> OpenAsync(StorageRoot? root, IProgress<string>? warnings = null) =>
        OpenAsync(root, warnings, DefaultDebounce);

    internal static async Task<SettingsStore> OpenAsync(StorageRoot? root, IProgress<string>? warnings, TimeSpan debounce)
    {
        if (root == null)
            return new SettingsStore(null, new TomlTable(), false, null, warnings, debounce);

        var (doc, blocked, reason, warning) = await Task.Run(() => LoadDocument(root)).ConfigureAwait(false);
        if (warning != null) warnings?.Report(warning);
        return new SettingsStore(root, doc, blocked, reason, warnings, debounce);
    }

    public T Read<T>(SettingsSection<T> section) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(section);
        T value;
        string? warning;
        lock (gate)
        {
            var state = EnsureLoadedLocked(section, out warning);
            value = (T)state.Value;
        }
        if (warning != null) warnings?.Report(warning);
        return value;
    }

    public T Edit<T>(SettingsSection<T> section, Func<T, T> change) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(section);
        ArgumentNullException.ThrowIfNull(change);

        T result;
        string? warning;
        lock (gate)
        {
            var state = EnsureLoadedLocked(section, out warning);
            var before = (T)state.Value;
            var after = change(before);
            ArgumentNullException.ThrowIfNull(after);

            if (EqualityComparer<T>.Default.Equals(before, after))
            {
                result = before;
            }
            else
            {
                var afterEncoded = section.Encode(after);
                _ = section.Decode(afterEncoded);
                state.Value = after;
                result = after;

                if (root != null)
                {
                    if (fileBlocked)
                    {
                        dirtyWhileFileBlocked = true;
                    }
                    else if (state.Blocked)
                    {
                        state.DirtyWhileBlocked = true;
                    }
                    else
                    {
                        var beforeEncoded = section.Encode(before);
                        PatchSection(document, section.Name, beforeEncoded, afterEncoded);
                        revision++;
                        ScheduleWriteLocked();
                    }
                }
            }
        }
        if (warning != null) warnings?.Report(warning);
        return result;
    }

    public async Task FlushAsync()
    {
        if (root == null) return;

        long targetRevision;
        lock (gate) targetRevision = revision;

        bool attempted = false;
        while (true)
        {
            Task? activeWriter;
            lock (gate)
            {
                if (persistedRevision >= targetRevision)
                    break;

                if (writerTask != null)
                {
                    flushRequested = true;
                    CancelDebounceLocked();
                    activeWriter = writerTask;
                }
                else if (attempted && lastWriteError != null)
                {
                    throw new IOException($"Could not save settings to '{root.SettingsPath}': {lastWriteError.Message}", lastWriteError);
                }
                else
                {
                    lastWriteError = null;
                    flushRequested = true;
                    writerTask = Task.Run(WriteLoopAsync);
                    activeWriter = writerTask;
                }
            }
            await activeWriter.ConfigureAwait(false);
            attempted = true;
        }

        string? blockedMessage = null;
        lock (gate)
        {
            if (fileBlocked && dirtyWhileFileBlocked)
            {
                blockedMessage = $"Settings changes could not be saved because '{root.SettingsPath}' could not be loaded ({fileBlockReason}).";
            }
            else
            {
                var blockedSections = sections
                    .Where(p => p.Value.Blocked && p.Value.DirtyWhileBlocked)
                    .Select(p => $"[{p.Key}]")
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToArray();
                if (blockedSections.Length > 0)
                {
                    blockedMessage = $"Settings changes for {string.Join(", ", blockedSections)} could not be saved because '{root.SettingsPath}' contains invalid values.";
                }
            }
        }
        if (blockedMessage != null)
            throw new IOException(blockedMessage);
    }

    SectionState EnsureLoadedLocked<T>(SettingsSection<T> section, out string? warning) where T : notnull
    {
        warning = null;
        if (sections.TryGetValue(section.Name, out var existing))
        {
            if (existing.Value is not T)
                throw new InvalidOperationException($"Settings section '{section.Name}' is already bound to a different type.");
            return existing;
        }

        SectionState state;
        if (fileBlocked || !document.TryGetValue(section.Name, out var rawEntry))
        {
            state = new SectionState(section.Defaults, blocked: false);
        }
        else if (rawEntry is not TomlTable sectionTable)
        {
            warning = $"Invalid section [{section.Name}] in '{root?.SettingsPath}': expected a TOML table. Using defaults for [{section.Name}].";
            state = new SectionState(section.Defaults, blocked: true, blockReason: $"[{section.Name}] is not a TOML table.");
        }
        else
        {
            try
            {
                var decoded = section.Decode(sectionTable);
                state = new SectionState(decoded, blocked: false);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidCastException or OverflowException)
            {
                warning = $"Invalid setting in '{root?.SettingsPath}' ([{section.Name}]): {ex.Message} Using defaults for [{section.Name}].";
                state = new SectionState(section.Defaults, blocked: true, blockReason: ex.Message);
            }
        }

        sections[section.Name] = state;
        return state;
    }

    void ScheduleWriteLocked()
    {
        lastWriteError = null;
        if (!flushRequested)
        {
            CancelDebounceLocked();
            debounceCts = new CancellationTokenSource();
        }
        writerTask ??= Task.Run(WriteLoopAsync);
    }

    void CancelDebounceLocked()
    {
        if (debounceCts is not { } cts) return;
        debounceCts = null;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { cts.Dispose(); }
    }

    async Task WriteLoopAsync()
    {
        while (true)
        {
            CancellationToken delayToken;
            bool waitDebounce;
            lock (gate)
            {
                if (persistedRevision >= revision)
                {
                    flushRequested = false;
                    CancelDebounceLocked();
                    writerTask = null;
                    return;
                }
                waitDebounce = !flushRequested && debounce > TimeSpan.Zero;
                if (waitDebounce)
                {
                    debounceCts ??= new CancellationTokenSource();
                    delayToken = debounceCts.Token;
                }
                else
                {
                    delayToken = default;
                }
            }

            if (waitDebounce)
            {
                try { await Task.Delay(debounce, delayToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { continue; }
            }

            long snapshotRevision;
            string serialized;
            lock (gate)
            {
                if (persistedRevision >= revision)
                {
                    flushRequested = false;
                    CancelDebounceLocked();
                    writerTask = null;
                    return;
                }
                snapshotRevision = revision;
                serialized = Toml.FromModel(document);
            }

            try
            {
                WriteFileAtomically(root!, serialized);
                lock (gate)
                {
                    persistedRevision = snapshotRevision;
                    lastWriteError = null;
                    if (persistedRevision >= revision)
                    {
                        flushRequested = false;
                        CancelDebounceLocked();
                        writerTask = null;
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings?.Report($"Could not save settings to '{root!.SettingsPath}': {ex.Message}");
                lock (gate)
                {
                    lastWriteError = ex;
                    flushRequested = false;
                    CancelDebounceLocked();
                    writerTask = null;
                    return;
                }
            }
        }
    }

    static (TomlTable Document, bool Blocked, string? Reason, string? Warning) LoadDocument(StorageRoot root)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(root.SettingsPath);
        }
        catch (FileNotFoundException)
        {
            return (new TomlTable(), false, null, null);
        }
        catch (DirectoryNotFoundException)
        {
            return (new TomlTable(), false, null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (new TomlTable(), true, ex.Message,
                $"Could not read settings from '{root.SettingsPath}': {ex.Message} Using defaults; file will not be overwritten.");
        }

        string text;
        try
        {
            var span = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
                ? bytes.AsSpan(3) : bytes.AsSpan();
            text = StrictUtf8.GetString(span);
        }
        catch (DecoderFallbackException ex)
        {
            return (new TomlTable(), true, ex.Message,
                $"Could not decode UTF-8 settings in '{root.SettingsPath}': {ex.Message} Using defaults; file will not be overwritten.");
        }

        try
        {
            var syntax = Toml.Parse(text, root.SettingsPath);
            if (syntax.HasErrors)
            {
                var detail = syntax.Diagnostics.FirstOrDefault()?.ToString() ?? "Invalid TOML syntax.";
                return (new TomlTable(), true, detail,
                    $"Could not parse settings in '{root.SettingsPath}': {detail} Using defaults; file will not be overwritten.");
            }
            return (syntax.ToModel(), false, null, null);
        }
        catch (TomlException ex)
        {
            return (new TomlTable(), true, ex.Message,
                $"Could not parse settings in '{root.SettingsPath}': {ex.Message} Using defaults; file will not be overwritten.");
        }
    }

    static void WriteFileAtomically(StorageRoot root, string content)
    {
        Directory.CreateDirectory(root.DirectoryPath);
        var tempPath = Path.Combine(root.DirectoryPath, $".{Path.GetFileName(root.SettingsPath)}.{Guid.NewGuid():N}.tmp");
        var bytes = StrictUtf8.GetBytes(content);
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(root.SettingsPath))
            {
                try
                {
                    File.Replace(tempPath, root.SettingsPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                catch (FileNotFoundException)
                {
                    File.Move(tempPath, root.SettingsPath, overwrite: false);
                }
            }
            else
            {
                try
                {
                    File.Move(tempPath, root.SettingsPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(root.SettingsPath))
                {
                    File.Replace(tempPath, root.SettingsPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
            }
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { }
            throw;
        }
    }

    static void PatchSection(TomlTable document, string sectionName, TomlTable beforeEncoded, TomlTable afterEncoded)
    {
        if (TomlValuesEqual(beforeEncoded, afterEncoded)) return;

        if (document.TryGetValue(sectionName, out var existingRaw) && existingRaw is TomlTable existing)
        {
            PatchTable(existing, beforeEncoded, afterEncoded);
            if (existing.Count == 0 && !HasMetadataTrivia(document, sectionName))
                document.Remove(sectionName);
            return;
        }

        var created = new TomlTable();
        PatchTable(created, beforeEncoded, afterEncoded);
        if (created.Count > 0)
            document[sectionName] = created;
    }

    static void PatchTable(TomlTable target, TomlTable before, TomlTable after)
    {
        foreach (var (key, beforeVal) in before)
        {
            if (after.ContainsKey(key)) continue;

            if (beforeVal is TomlTable beforeSub && target.TryGetValue(key, out var existing) && existing is TomlTable targetSub)
            {
                PatchTable(targetSub, beforeSub, EmptyTable);
                if (targetSub.Count == 0 && !HasMetadataTrivia(target, key))
                    target.Remove(key);
            }
            else
            {
                target.Remove(key);
            }
        }

        foreach (var (key, afterVal) in after)
        {
            if (before.TryGetValue(key, out var beforeVal))
            {
                if (TomlValuesEqual(beforeVal, afterVal)) continue;

                if (beforeVal is TomlTable beforeSub && afterVal is TomlTable afterSub)
                {
                    var targetSub = target.TryGetValue(key, out var existing) && existing is TomlTable table
                        ? table
                        : (TomlTable)(target[key] = new TomlTable());
                    PatchTable(targetSub, beforeSub, afterSub);
                    if (targetSub.Count == 0 && !HasMetadataTrivia(target, key))
                        target.Remove(key);
                }
                else
                {
                    target[key] = CloneTomlValue(afterVal);
                }
            }
            else
            {
                if (afterVal is TomlTable afterSub)
                {
                    var targetSub = target.TryGetValue(key, out var existing) && existing is TomlTable table
                        ? table
                        : (TomlTable)(target[key] = new TomlTable());
                    PatchTable(targetSub, EmptyTable, afterSub);
                }
                else
                {
                    target[key] = CloneTomlValue(afterVal);
                }
            }
        }
    }

    static bool HasMetadataTrivia(TomlTable table, string key) =>
        table.PropertiesMetadata is { } metadata &&
        metadata.TryGetProperty(key, out var prop) &&
        prop is not null &&
        (HasComment(prop.LeadingTrivia) || HasComment(prop.TrailingTrivia));

    static bool HasComment(List<TomlSyntaxTriviaMetadata>? trivia) =>
        trivia is not null && trivia.Any(t => t.Kind == Tomlyn.Syntax.TokenKind.Comment);

    static bool TomlValuesEqual(object? left, object? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.GetType() != right.GetType()) return false;

        if (left is TomlTable lt && right is TomlTable rt)
        {
            if (lt.Count != rt.Count) return false;
            foreach (var (key, value) in lt)
                if (!rt.TryGetValue(key, out var other) || !TomlValuesEqual(value, other)) return false;
            return true;
        }

        if (left is TomlArray la && right is TomlArray ra)
        {
            if (la.Count != ra.Count) return false;
            for (int i = 0; i < la.Count; i++)
                if (!TomlValuesEqual(la[i], ra[i])) return false;
            return true;
        }

        return Equals(left, right);
    }

    static object CloneTomlValue(object value)
    {
        if (value is TomlTable table)
        {
            var copy = new TomlTable();
            foreach (var (key, item) in table)
                copy[key] = CloneTomlValue(item);
            return copy;
        }
        if (value is TomlArray array)
        {
            var copy = new TomlArray();
            foreach (var item in array)
                copy.Add(item is null ? null : CloneTomlValue(item));
            return copy;
        }
        return value;
    }
}
