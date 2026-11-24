using System.Text;

namespace FlyPatch.Lang;

/// <summary>
/// Several values in one parameter: the FlyPatch group's scripts are kept in the FlyPatch Script, Script Name and Settings parameters, entry by
/// entry. Entries are joined by a line holding only ASCII's record separator (U+001E), which never shows up in normal text; a record separator
/// or escape (U+001B) inside an entry is written with an escape in front. A single entry is written as it is, so one script looks exactly
/// like a plain value. The same rules are in flypatch_params.js (FlyPatchList).
/// </summary>
public static class ScriptList
{
    /// <summary>The separator character between entries.</summary>
    public const char Separator = '\u001E';

    /// <summary>The escape character: the character after it is part of the entry.</summary>
    public const char Escape = '\u001B';

    /// <summary>What goes between two entries: the separator on its own line.</summary>
    public const string Joiner = "\n\u001E\n";

    /// <summary>Joins entries into one value. One entry comes back unchanged (unless it holds one of the special characters).</summary>
    public static string Join(IEnumerable<string> entries)
    {
        return string.Join(Joiner, entries.Select(e => (e ?? "").Replace($"{Escape}", $"{Escape}{Escape}").Replace($"{Separator}", $"{Escape}{Separator}")));
    }

    /// <summary>Splits a value into its entries (one entry for a plain value, none for null).</summary>
    public static List<string> Split(string value)
    {
        if (value is null)
        {
            return [];
        }
        List<string> entries = [];
        StringBuilder current = new();
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == Escape && i + 1 < value.Length)
            {
                current.Append(value[++i]);
            }
            else if (c == Separator)
            {
                entries.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        entries.Add(current.ToString());
        // The separator's own line breaks belong to the joiner, not the entries.
        for (int i = 0; i < entries.Count; i++)
        {
            string entry = entries[i];
            if (i > 0 && entry.StartsWith('\n'))
            {
                entry = entry[1..];
            }
            if (i < entries.Count - 1 && entry.EndsWith('\n'))
            {
                entry = entry[..^1];
            }
            entries[i] = entry;
        }
        return entries;
    }
}
