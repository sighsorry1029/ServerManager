using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ServerManager;

// Display only. The index refers to the exact sorted manifest the client sent.
// No hashes, GUIDs, paths or server diagnostic text belong in this payload.
internal sealed class ModMismatchDetails
{
    private const int MaxRows = 128;
    private readonly List<string> _install = new(), _remove = new(), _update = new();

    private static bool ValidVersion(string value) =>
        value.Length <= 48 && System.Version.TryParse(value, out var version) && version.ToString() == value;

    internal void Add(char action, int index, string label, IReadOnlyList<string>? versions)
    {
        // Never present a partial list as the complete set of approved versions.
        string expected = versions != null && versions.Count <= 32 && versions.All(ValidVersion)
            ? string.Join(",", versions) : "";
        string row = "\n" + action + "|" + index.ToString(CultureInfo.InvariantCulture) + "|" + label + "|" + expected;
        (action == 'I' ? _install : action == 'R' ? _remove : _update).Add(row);
    }

    // Validation reports missing mods first. Share the budget across actions
    // so a large missing list cannot hide every removal or version mismatch.
    internal string? Encode()
    {
        var groups = new[] { _install, _remove, _update };
        var rows = new StringBuilder();
        int remaining = ProtocolPacketCodec.MaxModDetailsBytes - 10, shown = 0;
        int longest = groups.Max(group => group.Count);
        for (int i = 0; i < longest && shown < MaxRows; ++i)
        {
            foreach (var group in groups)
            {
                if (i >= group.Count || shown >= MaxRows) continue;
                int bytes = Encoding.UTF8.GetByteCount(group[i]);
                if (bytes > remaining) continue;
                rows.Append(group[i]);
                remaining -= bytes;
                ++shown;
            }
        }
        int omitted = groups.Sum(group => group.Count) - shown;
        return shown == 0 ? null : omitted.ToString(CultureInfo.InvariantCulture) + rows;
    }

    internal static string Format(string payload, Func<int, string> installed, Func<string, string[], string> localize)
    {
        string T(string key, params string[] args) => localize(key, args);
        string Invalid() => T("sm_mod_report_invalid");
        string[] lines = payload.Split('\n');
        if (lines.Length < 2 || lines.Length > MaxRows + 1 ||
            !int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out int omitted))
            return Invalid();

        var groups = new SortedDictionary<int, List<string>>();
        void Add(int group, string line)
        {
            if (!groups.TryGetValue(group, out var rows)) groups.Add(group, rows = new List<string>());
            rows.Add(line);
        }

        foreach (string line in lines.Skip(1))
        {
            string[] fields = line.Split('|');
            if (fields.Length != 4 ||
                !int.TryParse(fields[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int index) ||
                index < -1 || index >= 4096) return Invalid();
            string name = fields[2];
            if (name.Length == 0 || name.Length > 64 || name.Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format || c is '<' or '>' or '\u2028' or '\u2029'))
                return Invalid();
            string[] versions = fields[3].Length == 0 ? Array.Empty<string>() : fields[3].Split(',');
            if (versions.Length > 32 || !versions.All(ValidVersion)) return Invalid();
            string expected = string.Join(", ", versions);
            string actual = index < 0 ? "" : installed(index);
            if (!ValidVersion(actual)) actual = "";
            switch (fields[0])
            {
                case "I":
                    Add(0, expected.Length == 0 ? name : name + " (" + expected + ")");
                    break;
                case "R":
                    Add(1, actual.Length == 0 ? name : name + " (" + actual + ")");
                    break;
                case "U":
                    if (actual.Length != 0 && versions.Contains(actual, StringComparer.Ordinal))
                        Add(3, name + " (" + actual + ")");
                    else if (expected.Length != 0 && actual.Length != 0)
                        Add(2, T("sm_mod_versions", name, expected, actual));
                    else
                        Add(4, expected.Length == 0 ? name : name + " (" + expected + ")");
                    break;
                default: return Invalid();
            }
        }

        string[] headings = { "sm_mod_install_title", "sm_mod_remove_title", "sm_mod_version_title",
            "sm_mod_build_title", "sm_mod_update_title" };
        var text = new StringBuilder(T("sm_mod_mismatch"));
        foreach (var group in groups)
        {
            text.Append("\n\n").Append(T(headings[group.Key]));
            foreach (string row in group.Value) text.Append("\n  ").Append(row);
        }
        if (omitted > 0) text.Append("\n\n").Append(T("sm_mod_omitted", omitted.ToString(CultureInfo.InvariantCulture)));
        return text.Append("\n\n").Append(T("sm_mod_restart")).ToString();
    }
}
