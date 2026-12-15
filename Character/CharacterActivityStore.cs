using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using ServerManager.Configuration;
using YamlDotNet.RepresentationModel;

namespace ServerManager;

// Server-owned metadata, serialized by CharacterSnapshotService's checkpoint gate.
// No file timestamps, player-supplied dates, log retention or background timers.
internal sealed class CharacterActivityStore
{
    private const int MaximumBytes = 32 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _path;
    private readonly Dictionary<string, Entry> _entries = new(CharacterStorageLayout.StorageKeyComparer);
    internal int Days { get; set; }

    internal sealed class Entry
    {
        internal readonly long PlayerId;
        internal readonly DateTime? LastSeen;
        internal readonly DateTime Since;
        internal readonly bool Archived;

        internal Entry(long id, DateTime? seen, DateTime since, bool archived)
        {
            PlayerId = id;
            LastSeen = seen;
            Since = since;
            Archived = archived;
        }
    }

    internal static string FilePath(string characterRoot) =>
        Path.Combine(Path.GetDirectoryName(characterRoot)!, "character_activity.yml");

    internal CharacterActivityStore(string characterRoot, int days,
        IEnumerable<KeyValuePair<long, string>> profiles)
    {
        _path = FilePath(characterRoot);
        Days = days;
        bool paused = Read();
        if (days == 0)
        {
            // Mark a gap in observation, including across process restarts. Do
            // not let old manual flags or dates lock out recently used profiles.
            if (!paused) Save();
            return;
        }
        if (paused) _entries.Clear();
        // A previously unknown or replaced profile gets the full grace period.
        // Do not report its discovery date as a successful login.
        DateTime now = DateTime.UtcNow;
        bool changed = paused;
        var present = new HashSet<string>(CharacterStorageLayout.StorageKeyComparer);
        foreach (var profile in profiles)
        {
            present.Add(profile.Value);
            if (Find(profile.Value, profile.Key) != null) continue;
            _entries[profile.Value] = new Entry(profile.Key, null, now, false);
            changed = true;
        }
        foreach (string key in new List<string>(_entries.Keys))
            if (!present.Contains(key)) changed |= _entries.Remove(key);
        if (changed) Save();
    }

    internal Entry? Find(string key, long id) =>
        _entries.TryGetValue(key, out var entry) && entry.PlayerId == id ? entry : null;

    internal bool IsArchived(string key, long id) =>
        Find(key, id) is Entry entry && (entry.Archived || DateTime.UtcNow - entry.Since >= TimeSpan.FromDays(Days));

    internal void Update(string key, long id, bool seen, bool archived)
    {
        var previous = Find(key, id);
        DateTime now = DateTime.UtcNow;
        _entries[key] = new Entry(id, seen ? now : previous?.LastSeen, now, archived);
        try { Save(); }
        catch
        {
            if (previous == null) _entries.Remove(key);
            else _entries[key] = previous;
            throw;
        }
    }

    private bool Read()
    {
        try
        {
            if ((File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Activity data cannot be a symbolic link.");
        }
        catch (FileNotFoundException) { return false; }
        using var file = File.OpenRead(_path);
        if (file.Length > MaximumBytes) throw new InvalidDataException("Activity file too large.");
        using var reader = new StreamReader(file, Utf8, false);
        var yaml = new YamlStream();
        yaml.Load(new BoundedYamlParser(reader, 800010, 3, reason => new InvalidDataException(reason)));
        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode map)
            throw new InvalidDataException("Invalid activity mapping.");
        bool paused = false;
        foreach (var pair in map.Children)
        {
            if (pair.Key is YamlScalarNode { Value: "paused" } && pair.Value is YamlScalarNode { Value: "true" })
            {
                paused = true;
                continue;
            }
            if (pair.Key is not YamlScalarNode { Value: string key } ||
                pair.Value is not YamlSequenceNode fields || fields.Children.Count != 4)
                throw new InvalidDataException("Invalid activity entry.");
            CharacterStorageLayout.ValidateStorageKey(key);
            string Field(int i) => (fields.Children[i] as YamlScalarNode)?.Value ??
                throw new InvalidDataException("Invalid activity field.");
            long id = long.Parse(Field(0), CultureInfo.InvariantCulture);
            DateTime? seen = Field(1) == "-" ? null : ParseUtc(Field(1));
            DateTime since = ParseUtc(Field(2));
            bool archived = bool.Parse(Field(3));
            if (id == 0 || seen > since) throw new InvalidDataException("Invalid activity ID or time.");
            _entries.Add(key, new Entry(id, seen, since, archived));
        }
        return paused;
    }

    private static DateTime ParseUtc(string value)
    {
        var time = DateTime.ParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        if (time.Kind != DateTimeKind.Utc) throw new InvalidDataException("Expected UTC timestamp.");
        return time;
    }

    private void Save()
    {
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Utf8))
            {
                writer.WriteLine("# Managed by ServerManager. [PlayerID, last seen UTC or -, active since UTC, manually archived]");
                if (Days == 0) writer.WriteLine("paused: true");
                else if (_entries.Count == 0) writer.WriteLine("{}");
                foreach (var pair in _entries)
                {
                    Entry entry = pair.Value;
                    string seen = entry.LastSeen?.ToString("O", CultureInfo.InvariantCulture) ?? "-";
                    // Validated storage keys cannot contain double quotes or backslashes.
                    writer.WriteLine(FormattableString.Invariant(
                        $"\"{pair.Key}\": [{entry.PlayerId}, \"{seen}\", \"{entry.Since:O}\", {(entry.Archived ? "true" : "false")}]"));
                }
                writer.Flush();
                if (stream.Length > MaximumBytes) throw new InvalidDataException("Activity file too large.");
                stream.Flush(true);
            }
            if (File.Exists(_path))
            {
                if ((File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Activity data cannot be a symbolic link.");
                File.Replace(temp, _path, null);
            }
            else File.Move(temp, _path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
