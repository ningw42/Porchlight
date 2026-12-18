namespace Porchlight.Multiplexer;

public readonly record struct MachineId(string Value)
{
    public string Value { get; } = Identifier.Require(Value);
}

public readonly record struct SpaceId(string Value)
{
    public string Value { get; } = Identifier.Require(Value);
}

public readonly record struct TabId(string Value)
{
    public string Value { get; } = Identifier.Require(Value);
}

public readonly record struct TerminalSessionId(string Value)
{
    public string Value { get; } = Identifier.Require(Value);
}

internal static class Identifier
{
    public static string Require(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        return value;
    }
}
