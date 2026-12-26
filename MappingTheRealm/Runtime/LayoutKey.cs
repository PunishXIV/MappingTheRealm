using System;

namespace MappingTheRealm.Navigation;

internal sealed class LayoutKey
{
    private (string Background, uint Filter, uint A, uint B, uint C, uint D) previous;
    private uint[] selections = [];
    private string text = "";

    internal static bool DeferUpdate(bool watching, bool deferred, bool loggedIn, bool transitioning, string next) =>
        loggedIn && (watching || deferred && (transitioning || next.Length == 0));

    internal static bool NeedsReload(string current, string next, string? loadedFile, string housingSuffix) =>
        current != next || housingSuffix.Length != 0 && loadedFile != null &&
        !loadedFile.EndsWith(housingSuffix + ".navmesh", StringComparison.Ordinal);

    public string Get(string background, uint filter, uint a, uint b, uint c, uint d, ReadOnlySpan<uint> choices)
    {
        var identity = (background, filter, a, b, c, d);
        if (previous == identity && choices.SequenceEqual(selections))
            return text;

        previous = identity;
        selections = choices.ToArray();
        text = $"{background}//{filter:X}//{a:X}.{b:X}.{c:X}.{d:X}//{string.Join('.', selections)}";
        return text;
    }
}
