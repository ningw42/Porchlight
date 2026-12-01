using System.Collections.Immutable;

namespace Porchlight.Core.Configuration;

/// Explicit CLI appearance overrides captured at launch, separate from built-in defaults.
public sealed record LaunchAppearanceOverrides
{
    public static LaunchAppearanceOverrides None { get; } = new();

    public TerminalFont? ImportedFont { get; init; }
    public TerminalScheme? ImportedScheme { get; init; }
    public string? Face { get; init; }
    public uint? Ss01 { get; init; }
    public uint? Calt { get; init; }
}

/// Resolves effective appearance and terminal settings in strict per-field precedence:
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

        // Eagerly touch both known sections so startup validation warnings surface immediately.
        _ = store.Read(AppearanceSettings.Section);
        var initialTerminal = store.Read(TerminalSettings.Section);

        baseFont = launch.ImportedFont ?? DefaultFont;
        var launchFeatures = new Dictionary<string, uint>(baseFont.Features, StringComparer.Ordinal);
        if (launch.Ss01 is uint ss01) launchFeatures["ss01"] = ss01;
        if (launch.Calt is uint calt) launchFeatures["calt"] = calt;
        launchBaselineFont = baseFont with {
            Face = launch.Face ?? baseFont.Face,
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

    public ColorMode Mode => store.Read(AppearanceSettings.Section).Mode;
    public bool TintApp => store.Read(AppearanceSettings.Section).TintApp;

    public int SelectedLightIndex => SelectedIndexFor(lightSchemes, useImportedLight, store.Read(AppearanceSettings.Section).Light);
    public int SelectedDarkIndex => SelectedIndexFor(darkSchemes, useImportedDark, store.Read(AppearanceSettings.Section).Dark);

    public TerminalScheme ResolveScheme(bool isSystemLight) => Mode switch {
        ColorMode.Light => lightSchemes[SelectedLightIndex],
        ColorMode.Dark => darkSchemes[SelectedDarkIndex],
        _ => isSystemLight ? lightSchemes[SelectedLightIndex] : darkSchemes[SelectedDarkIndex]
    };

    bool HasLaunchFaceOverride => launch.Face != null || launch.ImportedFont != null;
    public string LaunchBaselineFace => launchBaselineFont.Face;

    public ImmutableArray<string>? FontFamilies =>
        HasLaunchFaceOverride && !fontFamiliesEditedInWindow
            ? null
            : store.Read(TerminalSettings.Section).FontFamilies;

    public bool CanResetFonts => FontFamilies is { Length: > 0 };

    public string EffectiveFontFace =>
        FontFamilies is { Length: > 0 } families ? FontFamilyList.Format(families) : LaunchBaselineFace;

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

    public TerminalFont EffectiveFont => baseFont with {
        Face = LaunchBaselineFace,
        Size = FontSize,
        Features = ResolveFeatures(store.Read(TerminalSettings.Section))
    };

    public bool LigaturesEnabled => CodingLigatures.IsEnabled(ResolveFeatures(store.Read(TerminalSettings.Section)));

    public IEnumerable<string> EnabledIndividualFeatureTags =>
        ResolveFeatures(store.Read(TerminalSettings.Section))
            .Where(p => p.Value != 0 && !CodingLigatures.IsExcludedFromPicker(p.Key))
            .Select(p => p.Key);

    public bool CanResetFeatures
    {
        get
        {
            var persisted = store.Read(TerminalSettings.Section);
            return !MapsEqual(ResolveFeatures(persisted), launchBaselineFont.Features) ||
                (editedFeatureTags.Count > 0 && persisted.FontFeatures.Count > 0);
        }
    }

    public CursorShape CursorShape => store.Read(TerminalSettings.Section).CursorShape;
    public bool? CursorBlink => store.Read(TerminalSettings.Section).CursorBlink;
    public bool CursorBlinkEnabled => CursorBlink ?? true;

    public void SetColorMode(ColorMode mode) =>
        store.Edit(AppearanceSettings.Section, s => s with { Mode = mode });

    public void SelectLightScheme(int index)
    {
        if (index < 0 || index >= lightSchemes.Length || index == SelectedLightIndex) return;
        if (launch.ImportedScheme != null && index == lightSchemes.Length - 1)
        {
            useImportedLight = true;
            return;
        }
        useImportedLight = false;
        store.Edit(AppearanceSettings.Section, s => s with { Light = lightSchemes[index].Name });
    }

    public void SelectDarkScheme(int index)
    {
        if (index < 0 || index >= darkSchemes.Length || index == SelectedDarkIndex) return;
        if (launch.ImportedScheme != null && index == darkSchemes.Length - 1)
        {
            useImportedDark = true;
            return;
        }
        useImportedDark = false;
        store.Edit(AppearanceSettings.Section, s => s with { Dark = darkSchemes[index].Name });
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
        if (launch.Ss01 is uint ss01) result["ss01"] = ss01;
        if (launch.Calt is uint calt) result["calt"] = calt;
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

    static bool MapsEqual(IReadOnlyDictionary<string, uint> left, IReadOnlyDictionary<string, uint> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var (key, value) in left)
            if (!right.TryGetValue(key, out var other) || value != other) return false;
        return true;
    }
}
