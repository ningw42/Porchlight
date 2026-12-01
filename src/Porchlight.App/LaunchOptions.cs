using Porchlight.Core.Configuration;

namespace Porchlight.App;

internal sealed class LaunchOptions
{
    public string? Pipe, Machine, Select;
    public bool Browse { get; private set; }
    public bool NoSidebarAnimation { get; private set; }
    public SettingsStorageOptions Storage { get; } = new();
    public string LaunchDirectory { get; private set; } = Environment.CurrentDirectory;
    public TerminalFont? ImportedFont { get; private set; }
    public TerminalScheme? ImportedScheme { get; private set; }
    public string? Face { get; private set; }
    public uint? Ss01 { get; private set; }
    public uint? Calt { get; private set; }

    public LaunchAppearanceOverrides AppearanceOverrides => new() {
        ImportedFont = ImportedFont,
        ImportedScheme = ImportedScheme,
        Face = Face,
        Ss01 = Ss01,
        Calt = Calt
    };

    public static LaunchOptions Parse(IEnumerable<string> args)
    {
        var options = new LaunchOptions { LaunchDirectory = Environment.CurrentDirectory };
        string? fontPath = null, schemeName = null;
        foreach (var arg in args)
        {
            if (arg == "--browse") { options.Browse = true; continue; }
            if (arg == "--no-sidebar-animation") { options.NoSidebarAnimation = true; continue; }
            if (arg == "--no-settings") { options.Storage.Disable(); continue; }
            var pair = arg.Split('=', 2);
            if (pair.Length != 2 || string.IsNullOrWhiteSpace(pair[1])) throw new FormatException("Expected --option=value. See README.");
            switch (pair[0])
            {
                case "--pipe": options.Pipe = pair[1]; break;
                case "--machine": options.Machine = pair[1]; break;
                case "--select": options.Select = pair[1]; break;
                case "--settings": options.Storage.SetPath(pair[1]); break;
                case "--wt-font": fontPath = pair[1]; break;
                case "--wt-scheme": schemeName = pair[1]; break;
                case "--face": options.Face = pair[1]; break;
                case "--ss01": options.Ss01 = Bit(pair[1]); break;
                case "--calt": options.Calt = Bit(pair[1]); break;
                default: throw new FormatException("Unknown launch option. See README.");
            }
        }
        if (fontPath != null)
        {
            using var input = File.OpenRead(fontPath);
            options.ImportedFont = TerminalFont.ReadWindowsTerminalDefaults(input);
        }
        if (schemeName != null)
        {
            var path = fontPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json");
            using var input = File.OpenRead(path);
            options.ImportedScheme = TerminalScheme.Read(input, schemeName);
        }
        return options;
    }

    static uint Bit(string value) => value switch { "0" => 0u, "1" => 1u, _ => throw new FormatException("Font features accept 0 or 1.") };
}
