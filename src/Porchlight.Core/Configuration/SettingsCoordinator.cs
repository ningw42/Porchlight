using System.Collections.Immutable;
using Porchlight.Multiplexer;

namespace Porchlight.Core.Configuration;

/// Explicit CLI appearance overrides captured at launch, separate from built-in defaults.
public sealed record LaunchAppearanceOverrides
{
    public static LaunchAppearanceOverrides None { get; } = new();

    readonly ImmutableArray<string>? families;

    public TerminalFont? ImportedFont { get; init; }
    public TerminalScheme? ImportedScheme { get; init; }
    public ImmutableArray<string>? Families
    {
        get => families;
        init => families = value is { IsDefault: false, Length: > 0 } names ? names : null;
    }
    public uint? Ss01 { get; init; }
    public uint? Calt { get; init; }

    public bool Equals(LaunchAppearanceOverrides? other) =>
        other is not null &&
        ImportedFont == other.ImportedFont &&
        ImportedScheme == other.ImportedScheme &&
        FontFamilyList.SequenceEqual(families, other.families) &&
        Ss01 == other.Ss01 &&
        Calt == other.Calt;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ImportedFont);
        hash.Add(ImportedScheme);
        if (families is { } names) hash.Add(FontFamilyList.SequenceHashCode(names));
        hash.Add(Ss01);
        hash.Add(Calt);
        return hash.ToHashCode();
    }
}

/// Resolves effective settings in strict per-field precedence:
/// built-in defaults -> persisted SettingsStore -> explicit CLI launch overrides -> deliberate in-window edits.
public sealed class SettingsCoordinator
{
    static readonly TerminalFont DefaultFont = new();

    readonly SettingsStore store;
    readonly LaunchAppearanceOverrides launch;
    readonly TerminalFont baseFont;
    readonly TerminalFont launchBaselineFont;
    readonly TerminalScheme[] lightSchemes;
    readonly TerminalScheme[] darkSchemes;
    readonly Dictionary<string, uint> knownAlternateSelectors = new(StringComparer.Ordinal);
    readonly HashSet<string> editedFeatureTags = new(StringComparer.Ordinal);

    bool useImportedLight;
    bool useImportedDark;
    bool fontFamiliesEditedInWindow;
    bool fontSizeEditedInWindow;

    public SettingsCoordinator(SettingsStore store, LaunchAppearanceOverrides launch)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.launch = launch ?? throw new ArgumentNullException(nameof(launch));

        // Eagerly touch all known sections so startup validation warnings surface immediately.
        _ = store.Read(AppearanceSettings.Section);
        var initialTerminal = store.Read(TerminalSettings.Section);
        _ = store.Read(NotificationSettings.Section);
        _ = store.Read(ShortcutSettings.Section);

        baseFont = launch.ImportedFont ?? DefaultFont;
        var launchFeatures = new Dictionary<string, uint>(baseFont.Features, StringComparer.Ordinal);
        ApplyLaunchFeatureFlags(launchFeatures);
        launchBaselineFont = baseFont with {
            Families = launch.Families ?? baseFont.Families,
            Features = launchFeatures
        };

        lightSchemes = BuildSchemes(BuiltInTerminalSchemes.Light, launch.ImportedScheme, out var lightNames);
        darkSchemes = BuildSchemes(BuiltInTerminalSchemes.Dark, launch.ImportedScheme, out var darkNames);
        LightSchemeNames = lightNames;
        DarkSchemeNames = darkNames;

        useImportedLight = launch.ImportedScheme != null;
        useImportedDark = launch.ImportedScheme != null;

        RecordNonzeroSelectors(ResolveFeatures(initialTerminal));
    }

    public string[] LightSchemeNames { get; }
    public string[] DarkSchemeNames { get; }

    public ShortcutMap Shortcuts => ShortcutMap.Resolve(store.Read(ShortcutSettings.Section));

    public void SetShortcut(ShortcutAction action, KeyChord chord) =>
        store.Edit(ShortcutSettings.Section, s =>
        {
            if (chord == default) throw new ArgumentException("Invalid shortcut chord.", nameof(chord));
            if (ShortcutMap.Resolve(s)[chord] is { } owner && owner != action)
                throw new InvalidOperationException($"{chord} is already bound to {owner.Id}.");
            return s with { Overrides = s.Overrides.SetItem(action, chord) };
        });

    public void UnbindShortcut(ShortcutAction action) =>
        store.Edit(ShortcutSettings.Section, s => s with { Overrides = s.Overrides.SetItem(action, null) });

    public void ResetShortcut(ShortcutAction action) =>
        store.Edit(ShortcutSettings.Section, s => s with { Overrides = s.Overrides.Remove(action) });

    public void ResetAllShortcuts() => store.Edit(ShortcutSettings.Section, _ => ShortcutSettings.Defaults);

    public NotificationOptions NotificationOptions => store.Read(NotificationSettings.Section);

    public bool SetNotificationsEnabled(bool enabled) => SetNotifications(NotificationOptions with { Enabled = enabled });

    public bool SetNotificationKindEnabled(AttentionKind kind, bool enabled) =>
        SetNotifications(NotificationOptions.WithRule(kind, rule => rule with { Enabled = enabled }));

    public bool SetNotificationKindSound(AttentionKind kind, NotificationSound sound)
    {
        if (!Enum.IsDefined(sound)) throw new ArgumentOutOfRangeException(nameof(sound));
        return SetNotifications(NotificationOptions.WithRule(kind, rule => rule with { Sound = sound }));
    }

    bool SetNotifications(NotificationOptions next)
    {
        if (next == NotificationOptions) return false;
        store.Edit(NotificationSettings.Section, _ => next);
        return true;
    }

    public ColorMode Mode => store.Read(AppearanceSettings.Section).Mode;
    public WindowBackdrop Backdrop => store.Read(AppearanceSettings.Section).Backdrop;
    public bool TintApp => store.Read(AppearanceSettings.Section).TintApp;

    public int SelectedLightIndex => SelectedIndexFor(lightSchemes, useImportedLight, store.Read(AppearanceSettings.Section).Light);
    public int SelectedDarkIndex => SelectedIndexFor(darkSchemes, useImportedDark, store.Read(AppearanceSettings.Section).Dark);

    public TerminalScheme ResolveScheme(bool isSystemLight) => Mode switch {
        ColorMode.Light => lightSchemes[SelectedLightIndex],
        ColorMode.Dark => darkSchemes[SelectedDarkIndex],
        _ => isSystemLight ? lightSchemes[SelectedLightIndex] : darkSchemes[SelectedDarkIndex]
    };

    bool HasLaunchFaceOverride => launch.Families != null || launch.ImportedFont != null;
    public ImmutableArray<string> LaunchBaselineFamilies => launchBaselineFont.Families;

    /// Active explicit family list for the picker UI, or null while inheriting launch/default families.
    public ImmutableArray<string>? FontFamilies =>
        HasLaunchFaceOverride && !fontFamiliesEditedInWindow
            ? null
            : store.Read(TerminalSettings.Section).FontFamilies;

    /// Reset is available whenever an explicit in-window or persisted font-family override exists.
    public bool CanResetFonts =>
        fontFamiliesEditedInWindow || store.Read(TerminalSettings.Section).FontFamilies is { Length: > 0 };

    public decimal FontSize
    {
        get
        {
            if (fontSizeEditedInWindow)
                return store.Read(TerminalSettings.Section).FontSize ?? DefaultFont.Size;
            if (launch.ImportedFont != null)
                return launch.ImportedFont.Size;
            return store.Read(TerminalSettings.Section).FontSize ?? DefaultFont.Size;
        }
    }

    /// Fully resolved font for rendering: ordered effective families, size, metrics, and features.
    public TerminalFont ResolvedFont
    {
        get
        {
            var persisted = store.Read(TerminalSettings.Section);
            var effectiveFamilies = FontFamilies ?? LaunchBaselineFamilies;
            return baseFont with {
                Families = effectiveFamilies,
                Size = FontSize,
                Features = ResolveFeatures(persisted)
            };
        }
    }

    public bool LigaturesEnabled => CodingLigatures.IsEnabled(ResolveFeatures(store.Read(TerminalSettings.Section)));

    public IEnumerable<string> EnabledIndividualFeatureTags =>
        ResolveFeatures(store.Read(TerminalSettings.Section))
            .Where(p => p.Value != 0 && !CodingLigatures.IsExcludedFromPicker(p.Key))
            .Select(p => p.Key);

    /// Reset is available whenever any persisted feature override exists or effective features differ from launch baseline.
    public bool CanResetFeatures
    {
        get
        {
            var persisted = store.Read(TerminalSettings.Section);
            return persisted.FontFeatures.Count > 0 ||
                !TerminalFont.MapsEqual(ResolveFeatures(persisted), launchBaselineFont.Features);
        }
    }

    public CursorShape CursorShape => store.Read(TerminalSettings.Section).CursorShape;
    public bool? CursorBlink => store.Read(TerminalSettings.Section).CursorBlink;
    public bool CursorBlinkEnabled => CursorBlink ?? true;
    public ScrollbarVisibility ScrollbarVisibility => store.Read(TerminalSettings.Section).ScrollbarVisibility;
    public IntenseTextStyle IntenseTextStyle => store.Read(TerminalSettings.Section).IntenseTextStyle;
    public bool CopyOnSelection => store.Read(TerminalSettings.Section).CopyOnSelection;
    public bool AllowOsc52ClipboardWrite => store.Read(TerminalSettings.Section).AllowOsc52ClipboardWrite;

    public void SetColorMode(ColorMode mode) =>
        store.Edit(AppearanceSettings.Section, s => s with { Mode = mode });

    public bool SetBackdrop(WindowBackdrop value)
    {
        if (!Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported window backdrop.");
        if (value == Backdrop) return false;
        store.Edit(AppearanceSettings.Section, s => s with { Backdrop = value });
        return true;
    }

    public void SelectLightScheme(int index) =>
        SelectScheme(lightSchemes, ref useImportedLight, SelectedLightIndex, index,
            name => store.Edit(AppearanceSettings.Section, s => s with { Light = name }));

    public void SelectDarkScheme(int index) =>
        SelectScheme(darkSchemes, ref useImportedDark, SelectedDarkIndex, index,
            name => store.Edit(AppearanceSettings.Section, s => s with { Dark = name }));

    void SelectScheme(TerminalScheme[] schemes, ref bool useImported, int currentIndex, int index, Action<string> persistName)
    {
        if (index < 0 || index >= schemes.Length || index == currentIndex) return;
        if (launch.ImportedScheme != null && index == schemes.Length - 1)
        {
            useImported = true;
            return;
        }
        useImported = false;
        persistName(schemes[index].Name);
    }

    public void SetTintApp(bool tint) =>
        store.Edit(AppearanceSettings.Section, s => s with { TintApp = tint });

    public void SetFontFamilies(IEnumerable<string> families)
    {
        ArgumentNullException.ThrowIfNull(families);
        var next = families.ToImmutableArray();
        if (next.Length == 0)
        {
            ResetFontFamilies();
            return;
        }
        store.Edit(TerminalSettings.Section, s => s with { FontFamilies = next });
        fontFamiliesEditedInWindow = true;
    }

    public void ResetFontFamilies()
    {
        store.Edit(TerminalSettings.Section, s => s with { FontFamilies = null });
        fontFamiliesEditedInWindow = false;
    }

    public void SetFontSize(decimal size)
    {
        if (size == FontSize) return;
        store.Edit(TerminalSettings.Section, s => s with { FontSize = size });
        fontSizeEditedInWindow = true;
    }

    public void SetLigaturesEnabled(bool enabled)
    {
        if (enabled == LigaturesEnabled) return;
        uint param = enabled ? 1u : 0u;
        store.Edit(TerminalSettings.Section, s =>
        {
            var builder = s.FontFeatures.ToBuilder();
            foreach (var tag in CodingLigatures.Tags) builder[tag] = param;
            return s with { FontFeatures = builder.ToImmutable() };
        });
        foreach (var tag in CodingLigatures.Tags) editedFeatureTags.Add(tag);
    }

    public void SetFeatureEnabled(string tag, bool enabled)
    {
        if (CodingLigatures.IsExcludedFromPicker(tag))
            throw new ArgumentException("Not an individual feature.", nameof(tag));
        uint param = enabled
            ? (knownAlternateSelectors.TryGetValue(tag, out var original) && original != 0 ? original : 1u)
            : 0u;
        store.Edit(TerminalSettings.Section, s => s with { FontFeatures = s.FontFeatures.SetItem(tag, param) });
        editedFeatureTags.Add(tag);
    }

    public void ResetFeatures()
    {
        store.Edit(TerminalSettings.Section, s => s with { FontFeatures = TerminalSettings.EmptyFeatures });
        editedFeatureTags.Clear();
        knownAlternateSelectors.Clear();
        RecordNonzeroSelectors(launchBaselineFont.Features);
    }

    public void SetCursorShape(CursorShape shape) =>
        store.Edit(TerminalSettings.Section, s => s with { CursorShape = shape });

    public void SetCursorBlink(bool enabled) =>
        store.Edit(TerminalSettings.Section, s => s with { CursorBlink = enabled });

    public bool SetScrollbarVisibility(ScrollbarVisibility value)
    {
        if (!Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported scrollbar visibility.");
        if (value == ScrollbarVisibility) return false;
        store.Edit(TerminalSettings.Section, s => s with { ScrollbarVisibility = value });
        return true;
    }

    public bool SetIntenseTextStyle(IntenseTextStyle value)
    {
        if (!Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported intense text style.");
        if (value == IntenseTextStyle) return false;
        store.Edit(TerminalSettings.Section, s => s with { IntenseTextStyle = value });
        return true;
    }

    public bool SetCopyOnSelection(bool enabled)
    {
        if (enabled == CopyOnSelection) return false;
        store.Edit(TerminalSettings.Section, s => s with { CopyOnSelection = enabled });
        return true;
    }

    public bool SetAllowOsc52ClipboardWrite(bool enabled)
    {
        if (enabled == AllowOsc52ClipboardWrite) return false;
        store.Edit(TerminalSettings.Section, s => s with { AllowOsc52ClipboardWrite = enabled });
        return true;
    }

    void ApplyLaunchFeatureFlags(Dictionary<string, uint> target)
    {
        if (launch.Ss01 is uint ss01) target["ss01"] = ss01;
        if (launch.Calt is uint calt) target["calt"] = calt;
    }

    Dictionary<string, uint> ResolveFeatures(TerminalSettings persisted)
    {
        Dictionary<string, uint> result;
        if (launch.ImportedFont != null)
        {
            result = new(launch.ImportedFont.Features, StringComparer.Ordinal);
        }
        else
        {
            result = new(DefaultFont.Features, StringComparer.Ordinal);
            foreach (var (tag, value) in persisted.FontFeatures)
                result[tag] = value;
        }
        ApplyLaunchFeatureFlags(result);
        foreach (var tag in editedFeatureTags)
        {
            if (persisted.FontFeatures.TryGetValue(tag, out var value))
                result[tag] = value;
        }
        return result;
    }

    void RecordNonzeroSelectors(IReadOnlyDictionary<string, uint> source)
    {
        foreach (var (tag, value) in source)
            if (value != 0) knownAlternateSelectors[tag] = value;
    }

    static TerminalScheme[] BuildSchemes(IReadOnlyList<TerminalScheme> builtIns, TerminalScheme? imported, out string[] names)
    {
        TerminalScheme[] schemes = imported == null ? [.. builtIns] : [.. builtIns, imported];
        names = schemes.Select(s => ReferenceEquals(s, imported) ? $"{s.Name} (imported)" : s.Name).ToArray();
        return schemes;
    }

    static int SelectedIndexFor(TerminalScheme[] schemes, bool useImported, string persistedName)
    {
        if (useImported) return schemes.Length - 1;
        for (int i = 0; i < schemes.Length; i++)
            if (string.Equals(schemes[i].Name, persistedName, StringComparison.Ordinal))
                return i;
        return schemes.Length - 1;
    }
}
