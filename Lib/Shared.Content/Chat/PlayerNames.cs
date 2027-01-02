using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Shared.Content.Chat;

/// <summary>Finds characters by a name the client sent.</summary>
public static class PlayerNames
{
    // ChatLib.StripArmyTag
    private static readonly Regex ArmyTag = new(@"\s*\[.+\]\s*", RegexOptions.Compiled);

    /// <summary>Names the UI took from chat or a player menu can carry the army tag, which the client strips the same way.</summary>
    public static string StripArmyTag(string? name) => ArmyTag.Replace(name ?? string.Empty, string.Empty).Trim();

    /// <summary>
    ///     The one the name means: whoever is spelled that way, capitals aside. Failing that, whoever alone matches without
    ///     spaces, which is how a name with spaces fits in the one word of a whisper. Null when nobody or several do.
    /// </summary>
    public static T? Find<T>(IEnumerable<T> players, Func<T, string?> nameOf, string? name)
        where T : class
    {
        var wanted = StripArmyTag(name);
        if (wanted.Length == 0)
        {
            return null;
        }

        var all = players.ToList();
        var exact = all.FirstOrDefault(p => string.Equals(nameOf(p), wanted, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact;
        }

        var joined = WithoutSpaces(wanted);
        var alike = all.Where(p => string.Equals(WithoutSpaces(nameOf(p)), joined, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return alike.Count == 1 ? alike[0] : null;
    }

    public static string WithoutSpaces(string? name) => (name ?? string.Empty).Replace(" ", string.Empty);
}
