using System.Collections.Immutable;
using Porchlight.Core.Configuration;

namespace Porchlight.App;

internal sealed class LaunchOptions
{
    public string? Machine, Select;
    public ImmutableArray<string> BackendArguments { get; private set; } = [];
    public bool Browse { get; private set; }
    public bool NoNotifications { get; private set; }
    public string? NotificationLog { get; private set; }
    public bool NoSidebarAnimation { get; private set; }
    public SettingsStorageOptions Storage { get; } = new();
    public string LaunchDirectory { get; } = Environment.CurrentDirectory;
    public LaunchAppearanceOverrides Appearance { get; private set; } = LaunchAppearanceOverrides.None;

    public static LaunchOptions Parse(IEnumerable<string> args)
    {
        var options = new LaunchOptions();
        var backend = ImmutableArray.CreateBuilder<string>();
        string? fontPath = null, schemeName = null;
        ImmutableArray<string>? families = null;
        uint? ss01 = null, calt = null;
        foreach (var arg in args)
        {
            if (arg == "--browse") { options.Browse = true; continue; }
            if (arg == "--no-sidebar-animation") { options.NoSidebarAnimation = true; continue; }
            if (arg == "--no-notifications") { options.NoNotifications = true; continue; }
            if (arg == "--no-settings") { options.Storage.Disable(); continue; }
            var pair = arg.Split('=', 2);
            if (pair.Length != 2 || string.IsNullOrWhiteSpace(pair[1])) throw new FormatException("Expected --option=value. See build-and-run.md.");
            switch (pair[0])
            {
                case "--machine": options.Machine = pair[1]; break;
                case "--select": options.Select = pair[1]; break;
                case "--notification-log": options.NotificationLog = Path.GetFullPath(pair[1], options.LaunchDirectory); break;
                case "--settings": options.Storage.SetPath(pair[1]); break;
                case "--wt-font": fontPath = pair[1]; break;
                case "--wt-scheme": schemeName = pair[1]; break;
                case "--face":
                    var parsed = FontFamilyList.Parse(pair[1]).ToImmutableArray();
                    if (parsed.Length == 0) throw new FormatException("Invalid --face font family list.");
                    families = parsed;
                    break;
                case "--ss01": ss01 = Bit(pair[1]); break;
                case "--calt": calt = Bit(pair[1]); break;
                default: backend.Add(arg); break;
            }
        }
        if (options.NoNotifications && options.NotificationLog != null)
            throw new FormatException("--no-notifications and --notification-log cannot be combined.");
        TerminalFont? importedFont = null;
        if (fontPath != null)
        {
            using var input = File.OpenRead(fontPath);
            importedFont = TerminalFont.ReadWindowsTerminalDefaults(input);
        }
        TerminalScheme? importedScheme = null;
        if (schemeName != null)
        {
            var path = fontPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json");
            using var input = File.OpenRead(path);
            importedScheme = TerminalScheme.Read(input, schemeName);
        }
        options.BackendArguments = backend.ToImmutable();
        options.Appearance = new() {
            ImportedFont = importedFont,
            ImportedScheme = importedScheme,
            Families = families,
            Ss01 = ss01,
            Calt = calt
        };
        return options;
    }

    static uint Bit(string value) => value switch { "0" => 0u, "1" => 1u, _ => throw new FormatException("Font features accept 0 or 1.") };
}
