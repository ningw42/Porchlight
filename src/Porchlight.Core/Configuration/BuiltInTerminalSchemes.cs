using System.Text.Json;

namespace Porchlight.Core.Configuration;

public static class BuiltInTerminalSchemes
{
    public static TerminalScheme Latte { get; } = Load("latte");
    public static TerminalScheme Mocha { get; } = Load("mocha");
    public static IReadOnlyList<TerminalScheme> Light { get; } = [Latte];
    public static IReadOnlyList<TerminalScheme> Dark { get; } = [Load("frappe"), Load("macchiato"), Mocha];

    static TerminalScheme Load(string flavor)
    {
        using var input = typeof(BuiltInTerminalSchemes).Assembly.GetManifestResourceStream(
            $"Porchlight.Core.Configuration.Catppuccin.{flavor}.json")
            ?? throw new InvalidOperationException($"Missing built-in terminal scheme: {flavor}.");
        using var doc = JsonDocument.Parse(input);
        return TerminalScheme.FromJson(doc.RootElement);
    }
}
