using System.Collections.Immutable;

namespace Porchlight.Core.Configuration;

public sealed record ShortcutSettings
{
    public static ShortcutSettings Defaults { get; } = new(ShortcutActions.All);

    internal ShortcutSettings(ImmutableArray<ShortcutAction> actions) => Actions = actions;
    internal ImmutableArray<ShortcutAction> Actions { get; }
}
