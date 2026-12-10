using System.Text;
using System.Text.Json;
using CounterStrikeSharp.API.Modules.Entities.Constants;

namespace RetakesAllocatorCore.Config;

/// <summary>
/// Replaces the value of one top-level property inside a config.json text and leaves every other
/// byte alone, so the // comments, ordering and custom values an admin has in the file survive an
/// in-game or console change. System.Text.Json cannot write comments, which is why the config is
/// never re-serialized as a whole (see Configs.Load).
/// </summary>
public static class ConfigPropertyWriter
{
    /// <param name="buildValue">
    /// Builds the new JSON value text from the property line's indent and the file's newline.
    /// </param>
    public static string Replace(string json, string propertyName, Func<string, string, string> buildValue)
    {
        var hasBom = json.Length > 0 && json[0] == '﻿';
        if (hasBom)
        {
            json = json[1..];
        }

        var newline = json.Contains("\r\n") ? "\r\n" : "\n";
        var bytes = Encoding.UTF8.GetBytes(json);

        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Allow,
            AllowTrailingCommas = true,
        });

        long objectContentStart = -1;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 0)
            {
                objectContentStart = reader.BytesConsumed;
                continue;
            }

            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1 ||
                !reader.ValueTextEquals(propertyName))
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray &&
                    reader.CurrentDepth > 0)
                {
                    reader.Skip();
                }

                continue;
            }

            var indent = LineIndent(bytes, (int)reader.TokenStartIndex);

            // The value may be preceded by comments: "Name": /* x */ [ ... ]
            do
            {
                if (!reader.Read())
                {
                    throw new FormatException($"'{propertyName}' has no value.");
                }
            } while (reader.TokenType == JsonTokenType.Comment);

            var valueStart = (int)reader.TokenStartIndex;
            if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
            {
                reader.Skip();
            }

            var valueEnd = (int)reader.BytesConsumed;

            return Splice(bytes, valueStart, valueEnd, buildValue(indent, newline), hasBom);
        }

        if (objectContentStart < 0)
        {
            throw new FormatException("config.json does not contain a JSON object.");
        }

        // Property not in the file: add it as the first entry of the root object.
        var insertion = $"{newline}  \"{propertyName}\": {buildValue("  ", newline)},";
        return Splice(bytes, (int)objectContentStart, (int)objectContentStart, insertion, hasBom);
    }

    private static string Splice(byte[] bytes, int start, int end, string replacement, bool bom)
    {
        // Offsets from Utf8JsonReader are byte offsets; convert back via the byte array so
        // non-ASCII text (the box-drawing comments in the template) does not shift them.
        var before = Encoding.UTF8.GetString(bytes, 0, start);
        var after = Encoding.UTF8.GetString(bytes, end, bytes.Length - end);
        var result = before + replacement + after;
        return bom ? '﻿' + result : result;
    }

    private static string LineIndent(byte[] bytes, int position)
    {
        var lineStart = position;
        while (lineStart > 0 && bytes[lineStart - 1] != (byte)'\n')
        {
            lineStart--;
        }

        var sb = new StringBuilder();
        for (var i = lineStart; i < position && (bytes[i] == (byte)' ' || bytes[i] == (byte)'\t'); i++)
        {
            sb.Append((char)bytes[i]);
        }

        return sb.ToString();
    }
}

/// <summary>Writes the "UsableWeapons" array, grouped by category like the shipped template.</summary>
public static class UsableWeaponsWriter
{
    public static string Rewrite(string json, IEnumerable<CsItem> usableWeapons)
    {
        var weapons = WeaponCatalog.SortForConfig(usableWeapons);
        return ConfigPropertyWriter.Replace(json, "UsableWeapons",
            (indent, newline) => BuildArray(weapons, indent, newline));
    }

    private static string BuildArray(IReadOnlyList<CsItem> weapons, string indent, string newline)
    {
        if (weapons.Count == 0)
        {
            return "[]";
        }

        var groups = new List<(string Label, List<CsItem> Items)>();
        foreach (var category in WeaponCatalog.Categories)
        {
            var items = weapons.Where(category.Weapons.Contains).ToList();
            if (items.Count > 0)
            {
                groups.Add((category.DisplayName, items));
            }
        }

        var other = weapons.Where(w => !WeaponCatalog.AllCatalogWeapons.Contains(w)).ToList();
        if (other.Count > 0)
        {
            groups.Add(("Other", other));
        }

        var inner = indent + "  ";
        var sb = new StringBuilder("[");
        for (var g = 0; g < groups.Count; g++)
        {
            var (label, items) = groups[g];
            sb.Append(newline).Append(inner).Append("// ").Append(label);
            sb.Append(newline).Append(inner);
            sb.Append(string.Join(", ", items.Select(w => $"\"{WeaponCatalog.GetConfigName(w)}\"")));
            if (g < groups.Count - 1)
            {
                sb.Append(',');
            }
        }

        sb.Append(newline).Append(indent).Append(']');
        return sb.ToString();
    }
}

/// <summary>
/// Writes the round type mix: "RoundTypePercentages" plus "RoundTypeSelection": "Random", since the
/// percentages are only read in Random mode.
/// </summary>
public static class RoundMixWriter
{
    public static string Rewrite(string json, IReadOnlyDictionary<RoundType, int> percentages)
    {
        json = ConfigPropertyWriter.Replace(json, "RoundTypePercentages", (indent, newline) =>
        {
            var inner = indent + "  ";
            var lines = new[] {RoundType.Pistol, RoundType.HalfBuy, RoundType.FullBuy}
                .Select(t => $"{inner}\"{t}\": {(percentages.TryGetValue(t, out var v) ? v : 0)}");
            return "{" + newline + string.Join("," + newline, lines) + newline + indent + "}";
        });

        return ConfigPropertyWriter.Replace(json, "RoundTypeSelection",
            (_, _) => $"\"{RoundTypeSelectionOption.Random}\"");
    }
}
