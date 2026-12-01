using Tomlyn.Model;

namespace Porchlight.Core.Configuration;

/// Typed adapter pairing a top-level TOML table name with pure Decode/Encode functions.
public sealed class SettingsSection<T> where T : notnull
{
    readonly Func<TomlTable, T> decode;
    readonly Func<T, TomlTable> encode;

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
