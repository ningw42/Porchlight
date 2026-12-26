using Tomlyn.Model;

namespace Porchlight.Core.Configuration;

/// Typed adapter pairing a top-level TOML table name with pure Decode/Encode functions.
/// Decode should throw a non-fatal data exception (such as FormatException, InvalidDataException,
/// KeyNotFoundException, InvalidOperationException, ArgumentException, InvalidCastException, or
/// OverflowException) on malformed section data so SettingsStore isolates only that section.
public sealed class SettingsSection<T> where T : notnull
{
    readonly Func<TomlTable, T> decode;
    readonly Func<T, TomlTable> encode;

    // Some schemas distinguish source spellings that deserialize to the same model.
    internal Action<Tomlyn.Syntax.DocumentSyntax, TomlTable>? ValidateSyntax { get; init; }
    public string Name { get; }
    public T Defaults { get; }

    public SettingsSection(string name, Func<TomlTable, T> decode, Func<T, TomlTable> encode)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Section name must be non-empty.", nameof(name));
        Name = name;
        this.decode = decode ?? throw new ArgumentNullException(nameof(decode));
        this.encode = encode ?? throw new ArgumentNullException(nameof(encode));
        Defaults = decode(new TomlTable());
    }

    public T Decode(TomlTable table) => decode(table ?? throw new ArgumentNullException(nameof(table)));
    public TomlTable Encode(T value) => encode(value ?? throw new ArgumentNullException(nameof(value)));
}
