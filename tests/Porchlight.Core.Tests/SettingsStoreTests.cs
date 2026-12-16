using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;

namespace Porchlight.Core.Tests;

[TestClass]
public class SettingsStoreTests
{
    sealed record CustomSectionData(int Scrollback, string? Profile);

    static readonly SettingsSection<CustomSectionData> CustomSection = new(
        "behavior",
        table =>
        {
            int scrollback = 2000;
            if (table.TryGetValue("scrollback", out var raw))
            {
                if (raw is not long l || l < 0 || l > int.MaxValue)
                    throw new FormatException("behavior.scrollback must be a non-negative integer.");
                scrollback = (int)l;
            }
            string? profile = null;
            if (table.TryGetValue("profile", out var rawProfile))
            {
                if (rawProfile is not string s)
                    throw new FormatException("behavior.profile must be a string.");
                profile = s;
            }
            return new CustomSectionData(scrollback, profile);
        },
        value =>
        {
            if (value.Scrollback < 0) throw new FormatException("behavior.scrollback must be non-negative.");
            var table = new TomlTable { ["scrollback"] = (long)value.Scrollback };
            if (value.Profile != null) table["profile"] = value.Profile;
            return table;
        });

    [TestMethod]
    public async Task MissingFileAndMemoryOnlyModeLeaveFilesystemUntouched()
    {
        using var temp = new TempSettingsDirectory();
        var warnings = new WarningCollector();

        var store = await SettingsStore.OpenAsync(temp.Root, warnings);
        Assert.AreEqual(AppearanceSettings.Section.Defaults, store.Read(AppearanceSettings.Section));
        Assert.AreEqual(TerminalSettings.Section.Defaults, store.Read(TerminalSettings.Section));

        // Value-equal no-op edit must not create the directory or file.
        store.Edit(AppearanceSettings.Section, s => s with { Mode = ColorMode.System });
        store.Edit(TerminalSettings.Section, s => s with { FontFeatures = TerminalSettings.EmptyFeatures });
        await store.FlushAsync();

        Assert.IsFalse(Directory.Exists(temp.Path));
        Assert.IsEmpty(warnings.Snapshot());

        // Null StorageRoot operates purely in memory without I/O.
        var memory = await SettingsStore.OpenAsync(null, warnings);
        memory.Edit(AppearanceSettings.Section, s => s with { Mode = ColorMode.Dark, TintApp = true });
        await memory.FlushAsync();
        Assert.AreEqual(ColorMode.Dark, memory.Read(AppearanceSettings.Section).Mode);
        Assert.IsTrue(memory.Read(AppearanceSettings.Section).TintApp);
    }

    [TestMethod]
    public async Task RoundTripPreservesCommentsLiteralQuotingUnknownKeysUnknownTablesAndArrayNotes()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        const string initial = """
            # User header comment
            [appearance]
            # Mode comment
            mode = 'Dark' # keep literal style and inline note
            user_flag = "keep-me"

            [terminal]
            # Existing terminal note
            font_size = 13.5
            future_knob = true

            [future_plugin]
            enabled = true
            colors = [
                "red", # low contrast warning
                "blue", # accent reserved
            ]
            """;
        await File.WriteAllTextAsync(temp.Root.SettingsPath, initial, new UTF8Encoding(false));

        var store = await SettingsStore.OpenAsync(temp.Root);
        Assert.AreEqual(ColorMode.Dark, store.Read(AppearanceSettings.Section).Mode);
        Assert.AreEqual(13.5m, store.Read(TerminalSettings.Section).FontSize);

        store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
        store.Edit(TerminalSettings.Section, s => s with {
            FontFamilies = ["Cascadia Code", "Family, With Comma"],
            FontSize = 12.3m,
            FontFeatures = TerminalSettings.EmptyFeatures.Add("ss01", 0u).Add("cv11", 3u),
            CursorShape = CursorShape.Underscore,
            CursorBlink = false
        });
        await store.FlushAsync();

        var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        StringAssert.Contains(saved, "# User header comment");
        StringAssert.Contains(saved, "# Mode comment");
        StringAssert.Contains(saved, "mode = 'Dark' # keep literal style and inline note");
        StringAssert.Contains(saved, "user_flag = \"keep-me\"");
        StringAssert.Contains(saved, "# Existing terminal note");
        StringAssert.Contains(saved, "future_knob = true");
        StringAssert.Contains(saved, "[future_plugin]");
        StringAssert.Contains(saved, "enabled = true");
        StringAssert.Contains(saved, "# low contrast warning");
        StringAssert.Contains(saved, "# accent reserved");
        StringAssert.Contains(saved, "font_size = 12.3");
        Assert.IsFalse(saved.Contains("12.3000", StringComparison.Ordinal));
        // Untouched defaults (appearance.light, appearance.dark) were not dumped as boilerplate.
        Assert.IsFalse(saved.Contains("Catppuccin Latte", StringComparison.Ordinal));
        Assert.IsFalse(saved.Contains("Catppuccin Mocha", StringComparison.Ordinal));

        // Reopen in a fresh store and verify full typed state.
        var reopened = await SettingsStore.OpenAsync(temp.Root);
        var app = reopened.Read(AppearanceSettings.Section);
        var term = reopened.Read(TerminalSettings.Section);
        Assert.AreEqual(ColorMode.Dark, app.Mode);
        Assert.IsTrue(app.TintApp);
        CollectionAssert.AreEqual(new[] { "Cascadia Code", "Family, With Comma" }, term.FontFamilies!.Value.ToArray());
        Assert.AreEqual(12.3m, term.FontSize);
        Assert.AreEqual(0u, term.FontFeatures["ss01"]);
        Assert.AreEqual(3u, term.FontFeatures["cv11"]);
        Assert.AreEqual(CursorShape.Underscore, term.CursorShape);
        Assert.IsFalse(term.CursorBlink);

        // Clearing nullable overrides removes their keys without touching unknown keys or comments.
        reopened.Edit(TerminalSettings.Section, s => s with {
            FontFamilies = null,
            FontFeatures = TerminalSettings.EmptyFeatures,
            CursorBlink = null
        });
        await reopened.FlushAsync();

        var afterReset = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        Assert.IsFalse(afterReset.Contains("font_families", StringComparison.Ordinal));
        Assert.IsFalse(afterReset.Contains("font_features", StringComparison.Ordinal));
        Assert.IsFalse(afterReset.Contains("cursor_blink", StringComparison.Ordinal));
        StringAssert.Contains(afterReset, "future_knob = true");
        StringAssert.Contains(afterReset, "[future_plugin]");
        StringAssert.Contains(afterReset, "# low contrast warning");
    }

    [TestMethod]
    public async Task CommentsOnlyAndUnterminatedEofCommentsSurviveNewTableCreation()
    {
        // 1. Comments-only file without trailing newline.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            await File.WriteAllTextAsync(temp.Root.SettingsPath, "# notes before first edit", new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
            await store.FlushAsync();

            var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(saved, "# notes before first edit");
            var reopened = await SettingsStore.OpenAsync(temp.Root);
            Assert.IsTrue(reopened.Read(AppearanceSettings.Section).TintApp);
        }

        // 2. Unterminated final comment after an unrelated table (including colliding key name in [plugin]).
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            const string input = "[terminal]\nfont_families = [\n    \"First\", # my regular font\n    \"Second\" # CJK fallback\n]\n[plugin]\ntint_app = false\n# end";
            await File.WriteAllTextAsync(temp.Root.SettingsPath, input, new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
            await store.FlushAsync();

            var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(saved, "# my regular font");
            StringAssert.Contains(saved, "# CJK fallback");
            StringAssert.Contains(saved, "# end");
            Assert.IsFalse(saved.Contains("# end[appearance]", StringComparison.Ordinal));

            Assert.IsFalse(SyntaxParser.Parse(saved).HasErrors, saved);
            var model = TomlSerializer.Deserialize<TomlTable>(saved)!;
            Assert.IsFalse((bool)((TomlTable)model["plugin"])["tint_app"]);

            var reopened = await SettingsStore.OpenAsync(temp.Root);
            Assert.IsTrue(reopened.Read(AppearanceSettings.Section).TintApp);
            CollectionAssert.AreEqual(new[] { "First", "Second" }, reopened.Read(TerminalSettings.Section).FontFamilies!.Value.ToArray());
        }
    }

    [TestMethod]
    public async Task EditValidatesBeforePublishingAndRollsBackOnException()
    {
        using var temp = new TempSettingsDirectory();
        var store = await SettingsStore.OpenAsync(temp.Root);

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            store.Edit<AppearanceSettings>(AppearanceSettings.Section, _ => throw new InvalidOperationException("boom")));
        Assert.ThrowsExactly<FormatException>(() =>
            store.Edit(TerminalSettings.Section, s => s with { FontSize = 0m }));
        Assert.ThrowsExactly<FormatException>(() =>
            store.Edit(AppearanceSettings.Section, s => s with { Dark = "No Such Scheme" }));

        Assert.AreEqual(AppearanceSettings.Section.Defaults, store.Read(AppearanceSettings.Section));
        Assert.AreEqual(TerminalSettings.Section.Defaults, store.Read(TerminalSettings.Section));
        await store.FlushAsync();
        Assert.IsFalse(Directory.Exists(temp.Path));
    }

    [TestMethod]
    [DataRow("[appearance\nmode = \"Dark\"\n")]
    [DataRow("[appearance]\nmode = 'Dark'\n[plugin]\ncount = 1\ncount = 2\n", DisplayName = "Duplicate TOML keys block writes and preserve the original bytes")]
    [DataRow("[notifications]\nenabled = false\n[terminal]\nfont_size = \n")]
    [DataRow("notifications.enabled = \n[appearance]\nmode = 'Dark'\n")]
    [DataRow("notifications = { enabled = }\n[appearance]\nmode = 'Dark'\n")]
    public async Task InvalidTomlBlocksWritesAndPreservesOriginalBytes(string toml)
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        byte[] original = Encoding.UTF8.GetBytes(toml);
        await File.WriteAllBytesAsync(temp.Root.SettingsPath, original);

        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);
        StringAssert.Contains(warnings.Snapshot().Single(), $"Could not parse settings in '{temp.Root.SettingsPath}'");
        Assert.AreEqual(AppearanceSettings.Section.Defaults, store.Read(AppearanceSettings.Section));

        // Clean flush with no edits succeeds and leaves file untouched.
        await store.FlushAsync();
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(temp.Root.SettingsPath));

        // In-session edits still work in memory, never touch disk, and report failure on FlushAsync.
        store.Edit(AppearanceSettings.Section, s => s with { Mode = ColorMode.Light, TintApp = true });
        Assert.AreEqual(ColorMode.Light, store.Read(AppearanceSettings.Section).Mode);
        await Assert.ThrowsExactlyAsync<IOException>(() => store.FlushAsync());
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(temp.Root.SettingsPath));
    }

    [TestMethod]
    public async Task InvalidUtf8BlocksWritesAndPreservesOriginalBytes()
    {
        using var utf8Temp = new TempSettingsDirectory();
        Directory.CreateDirectory(utf8Temp.Path);
        byte[] invalidUtf8 = [0xFF, 0xFE, 0x00, 0x80];
        await File.WriteAllBytesAsync(utf8Temp.Root.SettingsPath, invalidUtf8);
        var utf8Warnings = new WarningCollector();
        var utf8Store = await SettingsStore.OpenAsync(utf8Temp.Root, utf8Warnings);
        Assert.IsNotEmpty(utf8Warnings.Snapshot());
        utf8Store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
        await Assert.ThrowsExactlyAsync<IOException>(() => utf8Store.FlushAsync());
        CollectionAssert.AreEqual(invalidUtf8, await File.ReadAllBytesAsync(utf8Temp.Root.SettingsPath));
    }

    [TestMethod]
    public async Task PerSectionValidationFailureIsolatesOnlyBadSectionAndPreservesRawTomlWithComments()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        const string text = """
            [appearance]
            mode = "Light"

            [terminal]
            font_families = [
                123, # repair this
            ]
            cursor_shape = "Bar"
            """;
        await File.WriteAllTextAsync(temp.Root.SettingsPath, text, new UTF8Encoding(false));

        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);

        // Valid section loads cleanly.
        Assert.AreEqual(ColorMode.Light, store.Read(AppearanceSettings.Section).Mode);
        Assert.IsEmpty(warnings.Snapshot());

        // Invalid section falls back to defaults and emits a targeted warning.
        Assert.AreEqual(TerminalSettings.Section.Defaults, store.Read(TerminalSettings.Section));
        Assert.HasCount(1, warnings.Snapshot());
        StringAssert.Contains(warnings.Snapshot()[0], "terminal.font_families");

        // Editing the valid section persists without stripping the invalid section or its inline array comment.
        store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
        await store.FlushAsync();

        var afterValidEdit = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        StringAssert.Contains(afterValidEdit, "tint_app = true");
        StringAssert.Contains(afterValidEdit, "123, # repair this");
        StringAssert.Contains(afterValidEdit, "cursor_shape = \"Bar\"");

        // Editing the blocked section updates memory only and fails FlushAsync without modifying disk.
        store.Edit(TerminalSettings.Section, s => s with { CursorShape = CursorShape.EmptyBox });
        Assert.AreEqual(CursorShape.EmptyBox, store.Read(TerminalSettings.Section).CursorShape);
        await Assert.ThrowsExactlyAsync<IOException>(() => store.FlushAsync());

        var afterBlockedEdit = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        StringAssert.Contains(afterBlockedEdit, "123, # repair this");
        Assert.IsFalse(afterBlockedEdit.Contains("EmptyBox", StringComparison.Ordinal));

        // Reopen still loads the persisted valid edit while keeping the blocked section intact.
        var reopened = await SettingsStore.OpenAsync(temp.Root);
        Assert.IsTrue(reopened.Read(AppearanceSettings.Section).TintApp);
    }

    [TestMethod]
    [DataRow("copy_on_selection", "'true'")]
    [DataRow("allow_osc52_clipboard_write", "'true'")]
    public async Task InvalidClipboardSettingIsolatesTerminalAndPreservesFileBytes(string key, string raw)
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        var brokenTerminal = $"[terminal]\r\nfont_size = 18\r\n{key} = {raw} # fix me";
        var bytes = Encoding.UTF8.GetBytes("[appearance]\r\nmode = 'Dark'\r\n" + brokenTerminal);
        await File.WriteAllBytesAsync(temp.Root.SettingsPath, bytes);
        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);
        Assert.AreEqual(TerminalSettings.Section.Defaults, store.Read(TerminalSettings.Section));
        Assert.AreEqual(ColorMode.Dark, store.Read(AppearanceSettings.Section).Mode);
        StringAssert.Contains(warnings.Snapshot().Single(), $"terminal.{key}");
        await store.FlushAsync();
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(temp.Root.SettingsPath));

        store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
        await store.FlushAsync();
        var reopened = await SettingsStore.OpenAsync(temp.Root);
        Assert.IsTrue(reopened.Read(AppearanceSettings.Section).TintApp);
        StringAssert.Contains(await File.ReadAllTextAsync(temp.Root.SettingsPath), brokenTerminal);
    }

    [TestMethod]
    public async Task CustomSectionMalformedDataLookupExceptionIsIsolatedWithoutSwallowingCancellation()
    {
        var strictKeySection = new SettingsSection<string>(
            "custom_required",
            table => table.Count == 0 ? "default" : (string)table["required_key"],
            value => new TomlTable { ["required_key"] = value });

        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        await File.WriteAllTextAsync(temp.Root.SettingsPath, "[appearance]\nmode = \"Dark\"\n\n[custom_required]\nwrong_key = 1 # keep note\n", new UTF8Encoding(false));

        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);
        Assert.AreEqual("default", store.Read(strictKeySection));
        Assert.HasCount(1, warnings.Snapshot());
        StringAssert.Contains(warnings.Snapshot()[0], "custom_required");

        store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
        await store.FlushAsync();
        var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        StringAssert.Contains(saved, "tint_app = true");
        StringAssert.Contains(saved, "wrong_key = 1 # keep note");

        // OperationCanceledException is not treated as a malformed-data decode failure.
        var cancellingSection = new SettingsSection<int>(
            "custom_required",
            table => table.Count == 0 ? 0 : throw new OperationCanceledException(),
            v => new TomlTable { ["x"] = (long)v });
        var store2 = await SettingsStore.OpenAsync(temp.Root);
        Assert.ThrowsExactly<OperationCanceledException>(() => store2.Read(cancellingSection));
    }

    [TestMethod]
    public async Task RapidEditBurstCoalescesAndCommitsAtomicallyViaReplacementNotInPlaceTruncation()
    {
        using var temp = new TempSettingsDirectory();
        var store = await SettingsStore.OpenAsync(temp.Root);

        // Rapid edit burst must coalesce off the UI thread rather than eagerly writing on every edit.
        for (int i = 1; i <= 40; i++)
        {
            decimal size = 10m + i * 0.5m;
            store.Edit(TerminalSettings.Section, s => s with { FontSize = size });
        }
        store.Edit(AppearanceSettings.Section, s => s with { Mode = ColorMode.Dark, Dark = "Catppuccin Frappe" });
        Assert.IsFalse(File.Exists(temp.Root.SettingsPath), "Edits should be debounced rather than eagerly written inline.");

        // FlushAsync bypasses debounce and commits immediately.
        await store.FlushAsync();
        CollectionAssert.AreEqual(new[] { temp.Root.SettingsPath }, Directory.GetFiles(temp.Path));

        // Prove atomic file replacement (not in-place overwrite/truncation): an existing handle with
        // ReadWrite|Delete sharing continues to read the pre-edit bytes while a fresh open sees the update.
        using (var priorHandle = new FileStream(temp.Root.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            store.Edit(AppearanceSettings.Section, s => s with { Mode = ColorMode.Light, TintApp = true });
            await store.FlushAsync();

            priorHandle.Position = 0;
            using var reader = new StreamReader(priorHandle, Encoding.UTF8, leaveOpen: true);
            var oldBytesSeen = await reader.ReadToEndAsync();
            StringAssert.Contains(oldBytesSeen, "mode = \"Dark\"");
            Assert.IsFalse(oldBytesSeen.Contains("tint_app = true", StringComparison.Ordinal));

            var freshText = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(freshText, "mode = \"Light\"");
            StringAssert.Contains(freshText, "tint_app = true");
        }

        CollectionAssert.AreEqual(new[] { temp.Root.SettingsPath }, Directory.GetFiles(temp.Path));

        var reopened = await SettingsStore.OpenAsync(temp.Root);
        Assert.AreEqual(30m, reopened.Read(TerminalSettings.Section).FontSize);
        Assert.AreEqual(ColorMode.Light, reopened.Read(AppearanceSettings.Section).Mode);
        Assert.AreEqual("Catppuccin Frappe", reopened.Read(AppearanceSettings.Section).Dark);
        Assert.IsTrue(reopened.Read(AppearanceSettings.Section).TintApp);
    }

    [TestMethod]
    public async Task FailedWriteCleansUpTempFilePreservesPriorFileAndRetriesWhenUnblocked()
    {
        using var temp = new TempSettingsDirectory();
        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);

        store.Edit(AppearanceSettings.Section, s => s with { Mode = ColorMode.Dark });
        await store.FlushAsync();
        var priorBytes = await File.ReadAllBytesAsync(temp.Root.SettingsPath);

        // Lock settings.toml exclusively so atomic replacement fails.
        using (new FileStream(temp.Root.SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
            await Assert.ThrowsExactlyAsync<IOException>(() => store.FlushAsync());

            // No leftover sibling temp files and warning reported.
            CollectionAssert.AreEqual(new[] { temp.Root.SettingsPath }, Directory.GetFiles(temp.Path));
            Assert.IsNotEmpty(warnings.Snapshot());
        }

        // Prior bytes remained intact during the failure.
        CollectionAssert.AreEqual(priorBytes, await File.ReadAllBytesAsync(temp.Root.SettingsPath));

        // Dirty state was retained: once unlocked, FlushAsync retries and commits cleanly.
        await store.FlushAsync();
        var reopened = await SettingsStore.OpenAsync(temp.Root);
        Assert.AreEqual(ColorMode.Dark, reopened.Read(AppearanceSettings.Section).Mode);
        Assert.IsTrue(reopened.Read(AppearanceSettings.Section).TintApp);
    }

    [TestMethod]
    public async Task SyntheticCustomSectionWorksWithoutModifyingSettingsStore()
    {
        using var temp = new TempSettingsDirectory();
        var store = await SettingsStore.OpenAsync(temp.Root);

        Assert.AreEqual(new CustomSectionData(2000, null), store.Read(CustomSection));
        store.Edit(CustomSection, s => s with { Scrollback = 5000, Profile = "work" });
        store.Edit(AppearanceSettings.Section, s => s with { Mode = ColorMode.Light });
        await store.FlushAsync();

        var reopened = await SettingsStore.OpenAsync(temp.Root);
        Assert.AreEqual(new CustomSectionData(5000, "work"), reopened.Read(CustomSection));
        Assert.AreEqual(ColorMode.Light, reopened.Read(AppearanceSettings.Section).Mode);
    }

    [TestMethod]
    public async Task DebouncedWriteCommitsWithoutFlushAndUtf8BomLoadsCleanly()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        await File.WriteAllTextAsync(temp.Root.SettingsPath, "[appearance]\nmode = \"Dark\"\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);
        Assert.IsEmpty(warnings.Snapshot());
        Assert.AreEqual(ColorMode.Dark, store.Read(AppearanceSettings.Section).Mode);

        store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
        store.Edit(TerminalSettings.Section, s => s with { FontSize = 14m });

        // The edits may land in separate replacements. Inspect each snapshot without locking out the writer.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        string persisted;
        do
        {
            using var stream = new FileStream(temp.Root.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            persisted = await reader.ReadToEndAsync();
            if (persisted.Contains("tint_app = true") && persisted.Contains("font_size = 14")) break;
            await Task.Delay(30);
        } while (DateTime.UtcNow < deadline);

        Assert.IsEmpty(warnings.Snapshot(), string.Join("; ", warnings.Snapshot()));
        StringAssert.Contains(persisted, "tint_app = true");
        StringAssert.Contains(persisted, "font_size = 14");
    }

    [TestMethod]
    public async Task NonTableTopLevelSectionEntryBlocksOnlyThatSection()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        await File.WriteAllTextAsync(temp.Root.SettingsPath, "terminal = \"oops\"\n[appearance]\nmode = \"Dark\"\n", new UTF8Encoding(false));

        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);
        Assert.AreEqual(ColorMode.Dark, store.Read(AppearanceSettings.Section).Mode);
        Assert.AreEqual(TerminalSettings.Section.Defaults, store.Read(TerminalSettings.Section));
        Assert.HasCount(1, warnings.Snapshot());

        store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
        await store.FlushAsync();

        var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        StringAssert.Contains(saved, "terminal = \"oops\"");
        StringAssert.Contains(saved, "tint_app = true");
    }

    [TestMethod]
    public async Task UnreadableFileAtStartupLatchesWritesBlockedAndPreservesOriginalBytes()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        byte[] original = Encoding.UTF8.GetBytes("[appearance]\nmode = \"Dark\"\n");
        await File.WriteAllBytesAsync(temp.Root.SettingsPath, original);

        var warnings = new WarningCollector();
        SettingsStore store;
        using (new FileStream(temp.Root.SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store = await SettingsStore.OpenAsync(temp.Root, warnings);
        }

        Assert.HasCount(1, warnings.Snapshot());
        StringAssert.Contains(warnings.Snapshot()[0], temp.Root.SettingsPath);
        Assert.AreEqual(AppearanceSettings.Section.Defaults, store.Read(AppearanceSettings.Section));

        // Even after the lock is released, writes stay latched blocked for the run.
        store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
        Assert.IsTrue(store.Read(AppearanceSettings.Section).TintApp);
        await Assert.ThrowsExactlyAsync<IOException>(() => store.FlushAsync());
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(temp.Root.SettingsPath));
    }

    [TestMethod]
    public async Task ThrowingFirstEditOnInvalidSectionStillReportsDecodeWarning()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        await File.WriteAllTextAsync(temp.Root.SettingsPath, "[terminal]\nfont_size = -1\n", new UTF8Encoding(false));

        var warnings = new WarningCollector();
        var store = await SettingsStore.OpenAsync(temp.Root, warnings);

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            store.Edit<TerminalSettings>(TerminalSettings.Section, _ => throw new InvalidOperationException("cancel")));
        Assert.HasCount(1, warnings.Snapshot());
        StringAssert.Contains(warnings.Snapshot()[0], "terminal.font_size");
    }

    [TestMethod]
    public async Task PatcherHandlesDottedKeysInlineTablesAndCommentsAdjacentToRemovedKeys()
    {
        using var temp = new TempSettingsDirectory();
        Directory.CreateDirectory(temp.Path);
        const string input = """
            appearance.mode = 'Dark' # keep mode note
            [terminal]
            font_families = ["Consolas"]
            font_features = { cv11 = 3 }
            # comment before next section
            [extension]
            flag = true
            """;
        await File.WriteAllTextAsync(temp.Root.SettingsPath, input, new UTF8Encoding(false));

        var store = await SettingsStore.OpenAsync(temp.Root);
        store.Edit(AppearanceSettings.Section, s => s with { Mode = ColorMode.Light, TintApp = true });
        store.Edit(TerminalSettings.Section, s => s with {
            FontFamilies = null,
            FontFeatures = s.FontFeatures.SetItem("ss01", 0u)
        });
        await store.FlushAsync();

        var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        Assert.IsFalse(SyntaxParser.Parse(saved).HasErrors, saved);
        StringAssert.Contains(saved, "# keep mode note");
        StringAssert.Contains(saved, "# comment before next section");
        Assert.IsFalse(saved.Contains("font_families", StringComparison.Ordinal));

        var reopened = await SettingsStore.OpenAsync(temp.Root);
        Assert.AreEqual(ColorMode.Light, reopened.Read(AppearanceSettings.Section).Mode);
        Assert.IsTrue(reopened.Read(AppearanceSettings.Section).TintApp);
        Assert.IsNull(reopened.Read(TerminalSettings.Section).FontFamilies);
        Assert.AreEqual(3u, reopened.Read(TerminalSettings.Section).FontFeatures["cv11"]);
        Assert.AreEqual(0u, reopened.Read(TerminalSettings.Section).FontFeatures["ss01"]);
    }

    [TestMethod]
    public async Task InlineTableNestedResetAndInsertPreserveAncestorSiblingsAndReopenCleanly()
    {
        // P9: removing the last entry of a nested inline table removes only that nested entry, never the parent section.
        foreach (var initial in new[] {
            "terminal = { font_size = 16, future_knob = true, font_features = { ss01 = 0 } }",
            "terminal = { font_size = 16, font_features = { ss01 = 0 }, future_knob = true }"
        })
        {
            using var temp = new TempSettingsDirectory();
            Directory.CreateDirectory(temp.Path);
            await File.WriteAllTextAsync(temp.Root.SettingsPath, initial, new UTF8Encoding(false));

            var warnings = new WarningCollector();
            var store = await SettingsStore.OpenAsync(temp.Root, warnings);
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
            coord.ResetFeatures();
            await store.FlushAsync();

            var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(SyntaxParser.Parse(saved).HasErrors, saved);
            StringAssert.Contains(saved, "future_knob = true");
            Assert.IsFalse(saved.Contains("font_features", StringComparison.Ordinal));

            var reopenWarnings = new WarningCollector();
            var reopened = new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root, reopenWarnings), LaunchAppearanceOverrides.None);
            Assert.IsEmpty(reopenWarnings.Snapshot());
            Assert.AreEqual(16m, reopened.FontSize);
            Assert.IsFalse(reopened.CanResetFeatures);
        }

        // P10: adding the first nested feature inside an inline section (and dotted inline section) produces valid TOML.
        foreach (var initial in new[] {
            "terminal = { font_size = 16, future_knob = true }",
            "terminal = { font_size = 16, future_knob = true, font_features.ss01 = 0 }"
        })
        {
            using var temp = new TempSettingsDirectory();
            Directory.CreateDirectory(temp.Path);
            await File.WriteAllTextAsync(temp.Root.SettingsPath, initial, new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
            coord.SetFeatureEnabled("cv11", true);
            await store.FlushAsync();

            var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(SyntaxParser.Parse(saved).HasErrors, saved);
            StringAssert.Contains(saved, "future_knob = true");

            var reopenWarnings = new WarningCollector();
            var reopened = new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root, reopenWarnings), LaunchAppearanceOverrides.None);
            Assert.IsEmpty(reopenWarnings.Snapshot());
            Assert.AreEqual(16m, reopened.FontSize);
            Assert.AreEqual(1u, reopened.ResolvedFont.Features["cv11"]);
        }
    }

    [TestMethod]
    public async Task EditingAnnotatedArrayRetainsCommentsOnExistingEntries()
    {
        // P11: both trailing-comma and no-trailing-comma multiline arrays retain item comments on append/edit.
        foreach (var initial in new[] {
            "[terminal]\nfont_families = [\n 'First', # my regular font\n 'Second', # fallback\n]",
            "[terminal]\nfont_families = [\n 'First', # my regular font\n 'Second' # fallback\n]"
        })
        {
            using var temp = new TempSettingsDirectory();
            Directory.CreateDirectory(temp.Path);
            await File.WriteAllTextAsync(temp.Root.SettingsPath, initial, new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
            coord.SetFontFamilies(["First", "Second", "Third"]);
            await store.FlushAsync();

            var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(SyntaxParser.Parse(saved).HasErrors, saved);
            StringAssert.Contains(saved, "# my regular font");
            StringAssert.Contains(saved, "# fallback");

            var reopenedStore = await SettingsStore.OpenAsync(temp.Root);
            var reopened = new SettingsCoordinator(reopenedStore, LaunchAppearanceOverrides.None);
            CollectionAssert.AreEqual(new[] { "First", "Second", "Third" }, reopened.FontFamilies!.Value.ToArray());

            // Reordering retained items keeps comments on both entries as well.
            reopened.SetFontFamilies(["Second", "First"]);
            await reopenedStore.FlushAsync();

            var reorderedSaved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(SyntaxParser.Parse(reorderedSaved).HasErrors, reorderedSaved);
            StringAssert.Contains(reorderedSaved, "# my regular font");
            StringAssert.Contains(reorderedSaved, "# fallback");

            var afterReorder = new SettingsCoordinator(await SettingsStore.OpenAsync(temp.Root), LaunchAppearanceOverrides.None);
            CollectionAssert.AreEqual(new[] { "Second", "First" }, afterReorder.FontFamilies!.Value.ToArray());
        }
    }

    [TestMethod]
    public async Task FailedPatchRollsBackBothTypedStateAndPartialDocumentBeforeOtherSectionsSave()
    {
        // P12: leaf 1 ("count" = 42) would succeed, leaf 2 ("bad" = unsupported object) throws during CST patching.
        var partialFailSection = new SettingsSection<int>(
            "plugin",
            table => table.TryGetValue("count", out var raw) && raw is long l ? (int)l : 0,
            value => value == 0
                ? new TomlTable()
                : new TomlTable { ["count"] = 42L, ["bad"] = new object() });

        using var temp = new TempSettingsDirectory();
        var store = await SettingsStore.OpenAsync(temp.Root);

        Assert.ThrowsExactly<NotSupportedException>(() => store.Edit(partialFailSection, _ => 1));
        Assert.AreEqual(0, store.Read(partialFailSection));

        // Saving an unrelated valid section must not leak the partial [plugin] count = 42 edit to disk.
        store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
        await store.FlushAsync();

        var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        StringAssert.Contains(saved, "tint_app = true");
        Assert.IsFalse(saved.Contains("plugin", StringComparison.Ordinal));
        Assert.IsFalse(saved.Contains("count = 42", StringComparison.Ordinal));
    }

    sealed record RichCustomData(string? RuleName, long RuleCount, DateTimeOffset? UpdatedAt, DateOnly? ReviewDate);

    [TestMethod]
    public async Task CustomSectionSupportsTomlynArraysOfInlineTablesAndDateTimeScalars()
    {
        // P13: TomlArray containing inline TomlTable + TOML date/time scalars round-trip cleanly.
        var richSection = new SettingsSection<RichCustomData>(
            "rules",
            table =>
            {
                string? name = null;
                long count = 0;
                if (table.TryGetValue("entries", out var rawEntries) && rawEntries is TomlArray { Count: > 0 } arr &&
                    arr[0] is TomlTable first)
                {
                    name = first["name"] as string;
                    count = (long)first["count"];
                }
                DateTimeOffset? updatedAt = table.TryGetValue("updated_at", out var rawDt)
                    ? rawDt switch {
                        TomlDateTime td => td.DateTime,
                        DateTimeOffset dto => dto,
                        _ => throw new FormatException("rules.updated_at invalid")
                    }
                    : null;
                DateOnly? reviewDate = table.TryGetValue("review_date", out var rawDate)
                    ? rawDate switch {
                        TomlDateTime td => DateOnly.FromDateTime(td.DateTime.DateTime),
                        DateOnly d => d,
                        _ => throw new FormatException("rules.review_date invalid")
                    }
                    : null;
                return new RichCustomData(name, count, updatedAt, reviewDate);
            },
            value =>
            {
                var table = new TomlTable();
                if (value.RuleName != null)
                {
                    var entry = new TomlTable(true) { ["name"] = value.RuleName, ["count"] = value.RuleCount };
                    table["entries"] = new TomlArray { entry };
                }
                if (value.UpdatedAt is { } dt) table["updated_at"] = dt;
                if (value.ReviewDate is { } rd) table["review_date"] = rd;
                return table;
            });

        using var temp = new TempSettingsDirectory();
        var store = await SettingsStore.OpenAsync(temp.Root);
        var expected = new RichCustomData(
            "highlight",
            7,
            new DateTimeOffset(2026, 12, 1, 14, 30, 0, TimeSpan.Zero),
            new DateOnly(2026, 12, 15));

        store.Edit(richSection, _ => expected);
        await store.FlushAsync();

        var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
        Assert.IsFalse(SyntaxParser.Parse(saved).HasErrors, saved);

        var reopened = await SettingsStore.OpenAsync(temp.Root);
        Assert.AreEqual(expected, reopened.Read(richSection));
    }

    [TestMethod]
    public async Task CustomSectionCreatesReopensAndUpdatesStandardTomlTableArraysWithoutCompetingKeys()
    {
        // P15: standard [[plugin.rules]] encoded/decoded as TomlTableArray across create, reopen, grow, edit, and shrink.
        var rulesSection = new SettingsSection<string[]>(
            "plugin",
            table =>
            {
                if (!table.TryGetValue("rules", out var raw)) return [];
                if (raw is not TomlTableArray array)
                    throw new FormatException("plugin.rules must be an array of tables.");
                return array.Select(t => (string)t["name"]).ToArray();
            },
            names =>
            {
                var table = new TomlTable();
                if (names.Length > 0)
                {
                    var array = new TomlTableArray();
                    foreach (var name in names) array.Add(new TomlTable { ["name"] = name });
                    table["rules"] = array;
                }
                return table;
            });

        // 1. Update pre-existing on-disk [[plugin.rules]] while preserving surrounding unknown keys and comments.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            const string existing = """
                [plugin]
                unknown = true # keep parent unknown

                [[plugin.rules]]
                name = 'One' # rule note
                extra = 99
                """;
            await File.WriteAllTextAsync(temp.Root.SettingsPath, existing, new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            CollectionAssert.AreEqual(new[] { "One" }, store.Read(rulesSection));
            store.Edit(rulesSection, _ => ["Two"]);
            await store.FlushAsync();

            var saved = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(SyntaxParser.Parse(saved).HasErrors, saved);
            StringAssert.Contains(saved, "unknown = true # keep parent unknown");
            StringAssert.Contains(saved, "# rule note");
            StringAssert.Contains(saved, "extra = 99");
            Assert.IsFalse(saved.Contains("rules =", StringComparison.Ordinal));

            var warnings = new WarningCollector();
            var reopened = await SettingsStore.OpenAsync(temp.Root, warnings);
            CollectionAssert.AreEqual(new[] { "Two" }, reopened.Read(rulesSection));
            Assert.IsEmpty(warnings.Snapshot());
        }

        // 2. Create missing [[plugin.rules]], reopen, edit One -> Two -> Two+Three -> Two, and clear.
        using (var temp = new TempSettingsDirectory())
        {
            var store1 = await SettingsStore.OpenAsync(temp.Root);
            store1.Edit(rulesSection, _ => ["One"]);
            await store1.FlushAsync();

            var saved1 = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(SyntaxParser.Parse(saved1).HasErrors, saved1);
            StringAssert.Contains(saved1, "[[plugin.rules]]");

            var store2 = await SettingsStore.OpenAsync(temp.Root);
            CollectionAssert.AreEqual(new[] { "One" }, store2.Read(rulesSection));
            store2.Edit(rulesSection, _ => ["Two", "Three"]);
            await store2.FlushAsync();

            var store3 = await SettingsStore.OpenAsync(temp.Root);
            CollectionAssert.AreEqual(new[] { "Two", "Three" }, store3.Read(rulesSection));
            store3.Edit(rulesSection, _ => ["Two"]);
            await store3.FlushAsync();

            var store4 = await SettingsStore.OpenAsync(temp.Root);
            CollectionAssert.AreEqual(new[] { "Two" }, store4.Read(rulesSection));
            store4.Edit(rulesSection, _ => []);
            await store4.FlushAsync();

            var store5 = await SettingsStore.OpenAsync(temp.Root);
            CollectionAssert.AreEqual(Array.Empty<string>(), store5.Read(rulesSection));
        }
    }

    [TestMethod]
    public async Task ScrollbarVisibilityPatchesFlatLeafPreservesOmissionAndIsolatesInvalidSection()
    {
        // 1. Omitted default stays absent on unrelated edits; editing patches flat leaf while preserving comments and unknown keys.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            const string initial = """
                [terminal]
                # keep comment
                font_size = 14
                unknown_key = "preserve"
                """;
            await File.WriteAllTextAsync(temp.Root.SettingsPath, initial, new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            Assert.AreEqual(ScrollbarVisibility.Visible, store.Read(TerminalSettings.Section).ScrollbarVisibility);

            store.Edit(TerminalSettings.Section, s => s with { FontSize = 15m });
            await store.FlushAsync();

            var afterUnrelated = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(afterUnrelated.Contains("scrollbar_visibility", StringComparison.Ordinal));
            StringAssert.Contains(afterUnrelated, "# keep comment");
            StringAssert.Contains(afterUnrelated, "unknown_key = \"preserve\"");

            store.Edit(TerminalSettings.Section, s => s with { ScrollbarVisibility = ScrollbarVisibility.Hidden });
            await store.FlushAsync();

            var afterHidden = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(afterHidden, "scrollbar_visibility = \"Hidden\"");
            Assert.IsFalse(afterHidden.Contains("[terminal.scrolling]", StringComparison.Ordinal));
            StringAssert.Contains(afterHidden, "# keep comment");
            StringAssert.Contains(afterHidden, "unknown_key = \"preserve\"");

            var reopened = await SettingsStore.OpenAsync(temp.Root);
            Assert.AreEqual(ScrollbarVisibility.Hidden, reopened.Read(TerminalSettings.Section).ScrollbarVisibility);

            reopened.Edit(TerminalSettings.Section, s => s with { ScrollbarVisibility = ScrollbarVisibility.Always });
            await reopened.FlushAsync();

            var reopenedAgain = await SettingsStore.OpenAsync(temp.Root);
            Assert.AreEqual(ScrollbarVisibility.Always, reopenedAgain.Read(TerminalSettings.Section).ScrollbarVisibility);
        }

        // 2. Invalid terminal.scrollbar_visibility isolates [terminal], warns clearly, preserves raw bytes, and leaves [appearance] working.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            byte[] originalBytes = new UTF8Encoding(false).GetBytes("""
                [appearance]
                mode = "Dark"

                [terminal]
                scrollbar_visibility = "visible" # wrong casing
                font_size = 18
                """);
            await File.WriteAllBytesAsync(temp.Root.SettingsPath, originalBytes);

            var warnings = new WarningCollector();
            var store = await SettingsStore.OpenAsync(temp.Root, warnings);
            Assert.AreEqual(ColorMode.Dark, store.Read(AppearanceSettings.Section).Mode);
            Assert.AreEqual(TerminalSettings.Section.Defaults, store.Read(TerminalSettings.Section));
            Assert.HasCount(1, warnings.Snapshot());
            StringAssert.Contains(warnings.Snapshot()[0], "terminal.scrollbar_visibility");

            // Unchanged coordinator selection returns false and flush preserves exact raw bytes on disk.
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
            Assert.AreEqual(ScrollbarVisibility.Visible, coord.ScrollbarVisibility);
            Assert.IsFalse(coord.SetScrollbarVisibility(ScrollbarVisibility.Visible));
            await store.FlushAsync();
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(temp.Root.SettingsPath));

            // Editing [appearance] succeeds and keeps the broken [terminal] raw TOML intact.
            store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
            await store.FlushAsync();
            var afterAppearanceEdit = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(afterAppearanceEdit, "tint_app = true");
            StringAssert.Contains(afterAppearanceEdit, "scrollbar_visibility = \"visible\" # wrong casing");
            StringAssert.Contains(afterAppearanceEdit, "font_size = 18");
        }
    }

    [TestMethod]
    public async Task BackdropPatchesFlatLeafPreservesOmissionAndIsolatesInvalidSection()
    {
        // 1. Omitted default stays absent on unrelated edits; SetBackdrop inserts and replaces the flat leaf
        // while preserving comments and unknown keys across reloads.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            const string initial = """
                [appearance]
                # keep appearance comment
                mode = "Dark"
                unknown_key = "preserve"
                """;
            await File.WriteAllTextAsync(temp.Root.SettingsPath, initial, new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
            Assert.AreEqual(WindowBackdrop.MicaAlt, coord.Backdrop);
            Assert.IsFalse(coord.SetBackdrop(WindowBackdrop.MicaAlt));

            coord.SetTintApp(true);
            await store.FlushAsync();

            var afterUnrelated = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(afterUnrelated.Contains("backdrop", StringComparison.Ordinal));
            StringAssert.Contains(afterUnrelated, "# keep appearance comment");
            StringAssert.Contains(afterUnrelated, "unknown_key = \"preserve\"");

            Assert.IsTrue(coord.SetBackdrop(WindowBackdrop.Acrylic));
            Assert.AreEqual(WindowBackdrop.Acrylic, coord.Backdrop);
            Assert.IsFalse(coord.SetBackdrop(WindowBackdrop.Acrylic));
            await store.FlushAsync();

            var afterAcrylic = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(afterAcrylic, "backdrop = \"Acrylic\"");
            StringAssert.Contains(afterAcrylic, "# keep appearance comment");
            StringAssert.Contains(afterAcrylic, "unknown_key = \"preserve\"");

            var reopenedStore = await SettingsStore.OpenAsync(temp.Root);
            var reopenedCoord = new SettingsCoordinator(reopenedStore, LaunchAppearanceOverrides.None);
            Assert.AreEqual(WindowBackdrop.Acrylic, reopenedCoord.Backdrop);
            Assert.IsFalse(reopenedCoord.SetBackdrop(WindowBackdrop.Acrylic));

            Assert.IsTrue(reopenedCoord.SetBackdrop(WindowBackdrop.None));
            Assert.AreEqual(WindowBackdrop.None, reopenedCoord.Backdrop);
            await reopenedStore.FlushAsync();

            var afterNone = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(afterNone, "backdrop = \"None\"");
            StringAssert.Contains(afterNone, "# keep appearance comment");
            StringAssert.Contains(afterNone, "unknown_key = \"preserve\"");

            var finalStore = await SettingsStore.OpenAsync(temp.Root);
            var finalCoord = new SettingsCoordinator(finalStore, LaunchAppearanceOverrides.None);
            Assert.AreEqual(WindowBackdrop.None, finalCoord.Backdrop);
        }

        // 2. Invalid appearance.backdrop isolates [appearance], warns clearly, preserves raw bytes, and leaves [terminal] working.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            byte[] originalBytes = new UTF8Encoding(false).GetBytes("""
                [appearance]
                mode = "Dark"
                backdrop = "Mica Alt" # space-separated UI label

                [terminal]
                font_size = 18
                """);
            await File.WriteAllBytesAsync(temp.Root.SettingsPath, originalBytes);

            var warnings = new WarningCollector();
            var store = await SettingsStore.OpenAsync(temp.Root, warnings);
            Assert.AreEqual(18m, store.Read(TerminalSettings.Section).FontSize);
            Assert.AreEqual(AppearanceSettings.Section.Defaults, store.Read(AppearanceSettings.Section));
            Assert.HasCount(1, warnings.Snapshot());
            StringAssert.Contains(warnings.Snapshot()[0], "appearance.backdrop");

            // Unchanged coordinator selection returns false and flush preserves exact raw bytes on disk.
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
            Assert.AreEqual(WindowBackdrop.MicaAlt, coord.Backdrop);
            Assert.IsFalse(coord.SetBackdrop(WindowBackdrop.MicaAlt));
            await store.FlushAsync();
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(temp.Root.SettingsPath));

            // Editing [terminal] succeeds and keeps the broken [appearance] raw TOML intact.
            store.Edit(TerminalSettings.Section, s => s with { FontSize = 19m });
            await store.FlushAsync();
            var afterTerminalEdit = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(afterTerminalEdit, "font_size = 19");
            StringAssert.Contains(afterTerminalEdit, "backdrop = \"Mica Alt\" # space-separated UI label");
            StringAssert.Contains(afterTerminalEdit, "mode = \"Dark\"");
        }
    }

    [TestMethod]
    public async Task IntenseTextStylePatchesFlatLeafPreservesOmissionAndIsolatesInvalidSection()
    {
        // 1. Omitted default stays absent on unrelated edits; editing patches flat leaf while preserving comments and unknown keys.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            const string initial = """
                [terminal]
                # keep comment
                font_size = 14
                unknown_key = "preserve"
                """;
            await File.WriteAllTextAsync(temp.Root.SettingsPath, initial, new UTF8Encoding(false));

            var store = await SettingsStore.OpenAsync(temp.Root);
            Assert.AreEqual(IntenseTextStyle.Bright, store.Read(TerminalSettings.Section).IntenseTextStyle);

            store.Edit(TerminalSettings.Section, s => s with { FontSize = 15m });
            await store.FlushAsync();

            var afterUnrelated = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            Assert.IsFalse(afterUnrelated.Contains("intense_text_style", StringComparison.Ordinal));
            StringAssert.Contains(afterUnrelated, "# keep comment");
            StringAssert.Contains(afterUnrelated, "unknown_key = \"preserve\"");

            store.Edit(TerminalSettings.Section, s => s with { IntenseTextStyle = IntenseTextStyle.All });
            await store.FlushAsync();

            var afterAll = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(afterAll, "intense_text_style = \"all\"");
            StringAssert.Contains(afterAll, "# keep comment");
            StringAssert.Contains(afterAll, "unknown_key = \"preserve\"");

            var reopened = await SettingsStore.OpenAsync(temp.Root);
            Assert.AreEqual(IntenseTextStyle.All, reopened.Read(TerminalSettings.Section).IntenseTextStyle);

            reopened.Edit(TerminalSettings.Section, s => s with { IntenseTextStyle = IntenseTextStyle.None });
            await reopened.FlushAsync();

            var reopenedAgain = await SettingsStore.OpenAsync(temp.Root);
            Assert.AreEqual(IntenseTextStyle.None, reopenedAgain.Read(TerminalSettings.Section).IntenseTextStyle);
        }

        // 2. Invalid terminal.intense_text_style isolates [terminal], warns clearly, preserves raw bytes, and leaves [appearance] working.
        using (var temp = new TempSettingsDirectory())
        {
            Directory.CreateDirectory(temp.Path);
            byte[] originalBytes = new UTF8Encoding(false).GetBytes("""
                [appearance]
                mode = "Dark"

                [terminal]
                intense_text_style = "Bright" # wrong casing
                font_size = 18
                """);
            await File.WriteAllBytesAsync(temp.Root.SettingsPath, originalBytes);

            var warnings = new WarningCollector();
            var store = await SettingsStore.OpenAsync(temp.Root, warnings);
            Assert.AreEqual(ColorMode.Dark, store.Read(AppearanceSettings.Section).Mode);
            Assert.AreEqual(TerminalSettings.Section.Defaults, store.Read(TerminalSettings.Section));
            Assert.HasCount(1, warnings.Snapshot());
            StringAssert.Contains(warnings.Snapshot()[0], "terminal.intense_text_style");

            // Unchanged coordinator selection returns false and flush preserves exact raw bytes on disk.
            var coord = new SettingsCoordinator(store, LaunchAppearanceOverrides.None);
            Assert.AreEqual(IntenseTextStyle.Bright, coord.IntenseTextStyle);
            Assert.IsFalse(coord.SetIntenseTextStyle(IntenseTextStyle.Bright));
            await store.FlushAsync();
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(temp.Root.SettingsPath));

            // Editing [appearance] succeeds and keeps the broken [terminal] raw TOML intact.
            store.Edit(AppearanceSettings.Section, s => s with { TintApp = true });
            await store.FlushAsync();
            var afterAppearanceEdit = await File.ReadAllTextAsync(temp.Root.SettingsPath, Encoding.UTF8);
            StringAssert.Contains(afterAppearanceEdit, "tint_app = true");
            StringAssert.Contains(afterAppearanceEdit, "intense_text_style = \"Bright\" # wrong casing");
            StringAssert.Contains(afterAppearanceEdit, "font_size = 18");
        }
    }
}
