using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MoonCleaners;

namespace MoonDedicated;

/// <summary>Welten als Dateien: einpacken (Mitnehmen, Sicherungen) und auf dem Server aus dem Ordner "import" uebernehmen.</summary>
internal static class Worlds
{
    /// <summary>In owner.txt steht die Steam-Nummer des bisherigen Besitzers, oder "server", wenn die Welt schon auf einem Server lief.</summary>
    public const string OwnerFile = "owner.txt", Imported = "imported.txt", ByServer = "server";
    private static readonly Regex SlotName = new(@"^slot-(normal|grind|creative|legacy)-(\d+)$", RegexOptions.IgnoreCase);

    private static string Sessions => Path.Combine(Settings.Data, "MoonSessions");
    private static string ImportFolder => Path.Combine(Settings.Root, "import");
    private static string BackupFolder => Path.Combine(Settings.Root, "backups");
    private static string ActiveFile => Path.Combine(Settings.Data, "active_world.txt");
    /// <summary>Ordner der laufenden Welt.</summary>
    public static string Running => Path.Combine(Sessions, FolderOf(MoonSaveSlots.Mode, MoonSaveSlots.Active));

    /// <summary>Grind-Welten liegen beim Spiel in den Ordnern der normalen; den Unterschied macht nur ein Eintrag in world.json.</summary>
    private static string FolderOf(MoonPlayMode mode, int id) => $"slot-{MoonSaveSlots.Storage(mode)}-{id}".ToLowerInvariant();

    // ---- Einpacken ----

    /// <summary>Packt den Ordner einer Welt. Das Spiel darf dabei laufen; schreibt es gerade eine Datei, wird kurz gewartet.</summary>
    public static void Pack(string slot, string zip, string owner = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(zip));
        var part = zip + ".tmp";
        using (var z = new ZipArchive(File.Create(part), ZipArchiveMode.Create))
        {
            var top = Path.GetFileName(slot);
            foreach (var file in Directory.GetFiles(slot, "*", SearchOption.AllDirectories))
            {
                var inside = Path.GetRelativePath(slot, file).Replace('\\', '/');
                // Das Spiel legt neben jeder Datei die vorige Fassung und eigene Zwischenstaende ab; beides ist hier nur Ballast.
                if (inside.EndsWith(".bak") || inside.EndsWith(".tmp") || inside.Split('/').SkipLast(1).Contains("backups")) continue;
                if (inside is OwnerFile or Imported && owner != null) continue;
                var data = Read(file);
                if (data == null) continue;
                using var to = z.CreateEntry(top + "/" + inside, CompressionLevel.Fastest).Open();
                to.Write(data);
            }
            if (owner != null) using (var w = new StreamWriter(z.CreateEntry(top + "/" + OwnerFile).Open())) w.Write(owner);
        }
        File.Move(part, zip, true);
    }

    private static byte[] Read(string file)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var m = new MemoryStream();
                f.CopyTo(m);
                return m.ToArray();
            }
            catch (FileNotFoundException) { return null; } // inzwischen ersetzt oder aufgeraeumt
            catch (IOException) when (i < 10) { System.Threading.Thread.Sleep(100); }
        }
    }

    public static string FileName(string world)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(world.Select(c => bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return s == "" ? "world" : s;
    }

    // ---- Uebernehmen ----

    private sealed class Source { public string Mode; public DateTime Played; public Action<string> CopyTo; }

    /// <summary>Nimmt jede Welt aus "import" als neue Welt auf. Vorhandene Welten werden nie ueberschrieben.</summary>
    public static void Import()
    {
        Directory.CreateDirectory(ImportFolder);
        var done = Path.Combine(ImportFolder, "done");
        (string name, string slot, DateTime played) newest = default;
        foreach (var path in Directory.GetFileSystemEntries(ImportFolder).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(path, done, StringComparison.OrdinalIgnoreCase)) continue;
            var isZip = File.Exists(path);
            if (isZip && !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var zip = isZip ? ZipFile.OpenRead(path) : null;
                var worlds = isZip ? InZip(zip, Path.GetFileNameWithoutExtension(path)) : InFolder(path);
                if (worlds.Count == 0) throw new InvalidDataException(Text.S("darin liegt keine Welt (es fehlt die Datei world.json)", "there is no world inside (world.json is missing)"));
                foreach (var w in worlds)
                {
                    var (name, slot) = Take(w);
                    Plugin.L.LogInfo(Text.S($"Welt \"{name}\" übernommen aus {Path.GetFileName(path)}", $"World \"{name}\" imported from {Path.GetFileName(path)}"));
                    if (newest.slot == null || w.Played >= newest.played) newest = (name, slot, w.Played);
                }
            }
            catch (Exception e) { Plugin.L.LogError(Text.S($"{Path.GetFileName(path)} lässt sich nicht übernehmen: ", $"Can't import {Path.GetFileName(path)}: ") + e.Message); continue; }
            try
            {
                Directory.CreateDirectory(done);
                var to = Path.Combine(done, Path.GetFileName(path));
                if (File.Exists(to)) File.Delete(to); else if (Directory.Exists(to)) Directory.Delete(to, true);
                if (isZip) File.Move(path, to); else Directory.Move(path, to);
            }
            catch (Exception e) { Plugin.L.LogWarning($"{Path.GetFileName(path)}: {e.Message}"); }
        }
        // Wer eine Welt mitbringt, will auch darin spielen. Das gilt, bis in den Einstellungen eine andere Welt steht.
        if (newest.slot != null) File.WriteAllLines(ActiveFile, new[] { Settings.World, newest.slot });
    }

    private static List<Source> InZip(ZipArchive zip, string zipName)
    {
        var list = new List<Source>();
        foreach (var e in zip.Entries.Where(e => e.Name == "world.json"))
        {
            var prefix = e.FullName[..^"world.json".Length].Replace('\\', '/');
            var folder = prefix.TrimEnd('/').Split('/')[^1];
            var files = zip.Entries.Where(x => x.Name != "" && x.FullName.Replace('\\', '/').StartsWith(prefix)).ToArray();
            list.Add(new Source
            {
                Mode = ModeOf(folder) ?? ModeOf(zipName),
                Played = files.Max(x => x.LastWriteTime.UtcDateTime),
                CopyTo = to =>
                {
                    var root = Path.GetFullPath(to) + Path.DirectorySeparatorChar;
                    foreach (var x in files)
                    {
                        var target = Path.GetFullPath(Path.Combine(to, x.FullName[prefix.Length..]));
                        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(x.FullName);
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        x.ExtractToFile(target, true);
                    }
                },
            });
        }
        return list;
    }

    private static List<Source> InFolder(string folder) => Directory.GetFiles(folder, "world.json", SearchOption.AllDirectories).Select(f => Path.GetDirectoryName(f)).Select(d => new Source
    {
        Mode = ModeOf(Path.GetFileName(d)),
        Played = Directory.GetFiles(d, "*", SearchOption.AllDirectories).Max(File.GetLastWriteTimeUtc),
        CopyTo = to =>
        {
            foreach (var f in Directory.GetFiles(d, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(to, Path.GetRelativePath(d, f));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(f, target, true);
            }
        },
    }).ToList();

    private static string ModeOf(string folder) => SlotName.Match(folder ?? "") is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;

    private static (string name, string slot) Take(Source w)
    {
        if (w.Mode == "legacy") throw new InvalidDataException(Text.S("Welten aus der Zeit vor 1.1 bitte erst im Spiel auf 1.1 aktualisieren", "please update worlds from before 1.1 in the game first"));
        if (w.Mode == null)
        {
            w.Mode = Settings.Mode.ToString().ToLowerInvariant();
            Plugin.L.LogWarning(Text.S($"Der Spielmodus steht nicht dabei, ich nehme \"{w.Mode}\" aus den Einstellungen", $"The game mode isn't included, using \"{w.Mode}\" from the settings"));
        }
        if (w.Mode == "grind") w.Mode = "normal"; // siehe FolderOf
        Directory.CreateDirectory(Sessions);
        var nr = 1;
        while (Directory.Exists(Path.Combine(Sessions, $"slot-{w.Mode}-{nr}"))) nr++;
        var slot = $"slot-{w.Mode}-{nr}";
        var part = Path.Combine(Sessions, slot + ".import");
        if (Directory.Exists(part)) Directory.Delete(part, true);
        try
        {
            w.CopyTo(part);
            var file = Path.Combine(part, "world.json");
            var json = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new InvalidDataException("world.json");
            var name = Unused(Wire.Clean((string)json["name"] ?? "", 28));
            json["name"] = name;
            File.WriteAllText(file, json.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            var owner = Path.Combine(part, OwnerFile);
            if (File.Exists(owner) && File.ReadAllText(owner).Trim() == ByServer) File.Delete(owner);
            else File.WriteAllText(Path.Combine(part, Imported), DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            Directory.Move(part, Path.Combine(Sessions, slot));
            return (name, slot);
        }
        catch { try { Directory.Delete(part, true); } catch { } throw; }
    }

    private static string Unused(string name)
    {
        if (name == "") name = "World";
        var taken = Directory.GetDirectories(Sessions).Where(d => SlotName.IsMatch(Path.GetFileName(d))).Select(NameOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var free = name;
        for (var i = 2; taken.Contains(free); i++) free = name + " " + i;
        return free;
    }

    private static string NameOf(string slot)
    {
        try { return (string)JsonNode.Parse(File.ReadAllText(Path.Combine(slot, "world.json")))["name"] ?? ""; } catch { return ""; }
    }

    // ---- Auswahl ----

    public static (MoonPlayMode, int) Pick()
    {
        if (!MoonSaveSlots.TryListAll(out var worlds, out var error)) throw new IOException(error);
        var active = File.Exists(ActiveFile) ? File.ReadAllLines(ActiveFile) : Array.Empty<string>();
        var wanted = active.Length > 1 && active[0] == Settings.World ? active[1] : "";
        MoonSaveSlots.WorldEntry best = null;
        foreach (var w in worlds)
        {
            if (FolderOf(w.mode, w.id) == wanted) { best = w; wanted = ""; break; }
            if (string.Equals(w.displayName, Settings.World, StringComparison.OrdinalIgnoreCase) && (best == null || w.lastPlayedTicks > best.lastPlayedTicks)) best = w;
        }
        if (wanted != "") Plugin.L.LogWarning(Text.S($"Die zuletzt übernommene Welt ({wanted}) ist nicht mehr da oder nicht lesbar", $"The world imported last ({wanted}) is gone or can't be read"));
        foreach (var w in worlds) if (best == null || w.id != best.id || w.mode != best.mode) Plugin.L.LogInfo(Text.S("Weitere Welt vorhanden: ", "Other world available: ") + $"\"{w.displayName}\"");
        if (best != null)
        {
            Settings.World = best.displayName;
            Plugin.L.LogInfo(Text.S("Lade Welt ", "Loading world ") + $"\"{best.displayName}\" ({best.mode})");
            return (best.mode, best.id);
        }
        Plugin.L.LogInfo(Text.S("Lege neue Welt an: ", "Creating new world: ") + $"\"{Settings.World}\" ({Settings.Mode}, {Settings.Difficulty})");
        if (!MoonSaveSlots.TryCreate(Settings.Mode, Settings.World, Settings.Size, Settings.Difficulty, out var id, out error)) throw new IOException(error);
        return (Settings.Mode, id);
    }

    /// <summary>Tafeln kann nur der Besitzer einer Welt sperren und freigeben. Den gibt es hier nicht, also sind alle frei.</summary>
    public static void Unlock()
    {
        if (!Directory.Exists(Running)) return;
        foreach (var f in Directory.GetFiles(Running, "board_locks.bin*", SearchOption.AllDirectories)) File.Delete(f);
    }

    // ---- Sicherungen ----

    private static DateTime LastBackup(string prefix) => !Directory.Exists(BackupFolder) ? DateTime.MinValue
        : Directory.GetFiles(BackupFolder, prefix + "_*.zip").Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();

    public static bool BackupDue(string world) => Settings.BackupKeep > 0 && DateTime.UtcNow - LastBackup(FileName(world)) > TimeSpan.FromHours(Settings.BackupHours);

    /// <returns>Dateiname, oder null, wenn sich seit der letzten Sicherung nichts geaendert hat</returns>
    public static string Backup(string slot, string world)
    {
        if (!Directory.Exists(slot)) return null;
        var prefix = FileName(world);
        var files = Directory.GetFiles(slot, "*", SearchOption.AllDirectories);
        if (!files.Any(f => f.EndsWith(".moon")) || files.Max(File.GetLastWriteTimeUtc) <= LastBackup(prefix)) return null;
        var zip = Path.Combine(BackupFolder, $"{prefix}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.zip");
        Pack(slot, zip, File.Exists(Path.Combine(slot, Imported)) ? null : ByServer);
        foreach (var old in Directory.GetFiles(BackupFolder, prefix + "_*.zip").OrderByDescending(File.GetLastWriteTimeUtc).Skip(Math.Max(1, Settings.BackupKeep))) File.Delete(old);
        return Path.GetFileName(zip);
    }
}
