using System.Text;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace Porchlight.Core.Configuration;

/// Debounced, atomic TOML settings store with per-section typed adapters and CST-preserving patching.
public sealed class SettingsStore
{
    static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(250);
    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    sealed class SectionState(object value, bool blocked)
    {
        public object Value = value;
        public readonly bool Blocked = blocked;
        public bool DirtyWhileBlocked;
    }

    readonly record struct LoadResult(DocumentSyntax Syntax, TomlTable Model, string? BlockReason, string? Warning, string? BlockedSection = null)
    {
        public static LoadResult Blocked(StorageRoot root, string action, string reason) =>
            new(new DocumentSyntax(), new TomlTable(), reason,
                $"Could not {action} settings in '{root.SettingsPath}': {reason} Using defaults; file will not be overwritten.");
    }

    readonly object gate = new();
    readonly StorageRoot? root;
    readonly DocumentSyntax syntax;
    readonly TomlTable initialModel;
    readonly IProgress<string>? warnings;
    readonly Dictionary<string, SectionState> sections = new(StringComparer.Ordinal);
    readonly string? fileBlockReason, blockedSection;

    long revision;
    long persistedRevision;
    bool flushRequested;
    CancellationTokenSource? debounceCts;
    Task? writerTask;
    Exception? lastWriteError;

    private SettingsStore(StorageRoot? root, LoadResult loaded, IProgress<string>? warnings)
    {
        this.root = root;
        syntax = loaded.Syntax;
        initialModel = loaded.Model;
        fileBlockReason = loaded.BlockReason;
        blockedSection = loaded.BlockedSection;
        this.warnings = warnings;
    }

    public static async Task<SettingsStore> OpenAsync(StorageRoot? root, IProgress<string>? warnings = null)
    {
        if (root == null)
            return new SettingsStore(null, new LoadResult(new DocumentSyntax(), new TomlTable(), null, null), warnings);

        var loaded = await Task.Run(() => LoadDocument(root)).ConfigureAwait(false);
        if (loaded.Warning != null) warnings?.Report(loaded.Warning);
        return new SettingsStore(root, loaded, warnings);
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
        string? warning = null;
        try
        {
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

                    if (root != null)
                    {
                        if (fileBlockReason != null || state.Blocked)
                        {
                            state.Value = after;
                            state.DirtyWhileBlocked = true;
                        }
                        else
                        {
                            var beforeEncoded = section.Encode(before);
                            var patch = TomlDocumentPatcher.PrepareSection(section.Name, beforeEncoded, afterEncoded);
                            TomlDocumentPatcher.Apply(syntax, patch);
                            state.Value = after;
                            revision++;
                            ScheduleWriteLocked();
                        }
                    }
                    else
                    {
                        state.Value = after;
                    }
                    result = after;
                }
            }
        }
        finally
        {
            if (warning != null) warnings?.Report(warning);
        }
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
            var dirtyBlocked = sections
                .Where(p => p.Value.DirtyWhileBlocked)
                .Select(p => $"[{p.Key}]")
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            if (dirtyBlocked.Length > 0)
            {
                blockedMessage = fileBlockReason != null
                    ? $"Settings changes could not be saved because '{root.SettingsPath}' could not be loaded ({fileBlockReason})."
                    : $"Settings changes for {string.Join(", ", dirtyBlocked)} could not be saved because '{root.SettingsPath}' contains invalid values.";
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
        if (section.Name == blockedSection)
        {
            state = new SectionState(section.Defaults, blocked: true);
        }
        else if (fileBlockReason != null || !initialModel.TryGetValue(section.Name, out var rawEntry))
        {
            state = new SectionState(section.Defaults, blocked: false);
        }
        else if (rawEntry is not TomlTable sectionTable)
        {
            warning = $"Invalid section [{section.Name}] in '{root?.SettingsPath}': expected a TOML table. Using defaults for [{section.Name}].";
            state = new SectionState(section.Defaults, blocked: true);
        }
        else
        {
            try
            {
                var decoded = section.Decode(sectionTable);
                state = new SectionState(decoded, blocked: false);
            }
            catch (Exception ex) when (IsSectionDecodeException(ex))
            {
                warning = $"Invalid setting in '{root?.SettingsPath}' ([{section.Name}]): {ex.Message} Using defaults for [{section.Name}].";
                state = new SectionState(section.Defaults, blocked: true);
            }
        }

        sections[section.Name] = state;
        return state;
    }

    static bool IsSectionDecodeException(Exception ex) =>
        ex is FormatException or InvalidDataException or KeyNotFoundException
            or InvalidOperationException or ArgumentException or InvalidCastException or OverflowException;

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

    void ExitWriterLocked()
    {
        flushRequested = false;
        CancelDebounceLocked();
        writerTask = null;
    }

    async Task WriteLoopAsync()
    {
        while (true)
        {
            CancellationToken delayToken;
            long scheduledRevision;
            bool waitDebounce;
            lock (gate)
            {
                scheduledRevision = revision;
                waitDebounce = !flushRequested;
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
                try { await Task.Delay(DefaultDebounce, delayToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { continue; }
            }

            long snapshotRevision;
            string serialized;
            lock (gate)
            {
                // If another edit arrived just as the delay elapsed (before reacquiring the lock),
                // give the newest revision its own full quiet period unless FlushAsync was requested.
                if (waitDebounce && !flushRequested && (delayToken.IsCancellationRequested || revision != scheduledRevision))
                    continue;
                snapshotRevision = revision;
                serialized = syntax.ToString();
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
                        ExitWriterLocked();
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
                    ExitWriterLocked();
                    return;
                }
            }
        }
    }

    static LoadResult LoadDocument(StorageRoot root)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(root.SettingsPath);
        }
        catch (FileNotFoundException)
        {
            return new LoadResult(new DocumentSyntax(), new TomlTable(), null, null);
        }
        catch (DirectoryNotFoundException)
        {
            return new LoadResult(new DocumentSyntax(), new TomlTable(), null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LoadResult.Blocked(root, "read", ex.Message);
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
            return LoadResult.Blocked(root, "decode UTF-8", ex.Message);
        }

        try
        {
            var parsed = SyntaxParser.Parse(text, root.SettingsPath);
            if (parsed.HasErrors)
            {
                var detail = parsed.Diagnostics.FirstOrDefault()?.ToString() ?? "Invalid TOML syntax.";
                return IsolateNotificationErrors(root, text, parsed, detail) ?? LoadResult.Blocked(root, "parse", detail);
            }
            return new LoadResult(parsed, TomlSerializer.Deserialize<TomlTable>(text)!, null, null);
        }
        catch (TomlException ex)
        {
            return LoadResult.Blocked(root, "parse", ex.Message);
        }
    }

    // Tomlyn may omit bad tokens from its recovery tree. Only isolate errors inside recognized
    // notification tables when the other sections parse and we can reproduce the exact input.
    static LoadResult? IsolateNotificationErrors(StorageRoot root, string text, DocumentSyntax parsed, string detail)
    {
        string section = NotificationSettings.Section.Name;
        var tables = parsed.Tables.ToArray();
        var clean = new StringBuilder(text);
        var bodies = new Dictionary<int, string>();
        for (int i = tables.Length - 1; i >= 0; i--)
        {
            var table = tables[i];
            if (table.Name?.Key?.ToString() != section || table.EndOfLineToken == null) continue;
            int start = table.EndOfLineToken.Span.End.Offset + 1;
            int end = i + 1 == tables.Length ? text.Length : tables[i + 1].Span.Start.Offset;
            if (start < 0 || end < start || end > text.Length) return null;
            bodies[i] = text[start..end];
            clean.Remove(start, end - start);
        }
        if (bodies.Count == 0) return null;
        string remaining = clean.ToString();
        var syntax = SyntaxParser.Parse(remaining, root.SettingsPath);
        if (syntax.HasErrors || syntax.Tables.ChildrenCount != tables.Length) return null;
        foreach (var (index, raw) in bodies)
            syntax.Tables.GetChild(index)!.TrailingTrivia = [new SyntaxTrivia(TokenKind.Comment, raw)];
        if (syntax.ToString() != text) return null;
        return new(syntax, TomlSerializer.Deserialize<TomlTable>(remaining)!, null,
            $"Invalid syntax in [{section}] in '{root.SettingsPath}': {detail} Using defaults for [{section}].", section);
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

            try
            {
                File.Replace(tempPath, root.SettingsPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            catch (FileNotFoundException)
            {
                File.Move(tempPath, root.SettingsPath, overwrite: true);
            }
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { }
            throw;
        }
    }
}
