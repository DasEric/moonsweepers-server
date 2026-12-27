using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MoonDedicated;

/// <summary>
/// Wer schon einmal da war. Ohne Steam kann der Server eine Steam-Nummer nicht nachpruefen; deshalb merkt er sich beim ersten
/// Beitritt ein Kennzeichen des Spielers und laesst dieselbe Nummer danach nur noch mit demselben Kennzeichen herein.
/// </summary>
internal static class Players
{
    internal sealed class Entry { public ulong Id; public string Hash = "", Name = "", Seen = ""; }

    private static readonly Dictionary<ulong, Entry> known = new();
    private static string File_ => Path.Combine(Settings.Data, "players.txt");
    public static IEnumerable<Entry> All => known.Values;

    public static string NameOf(ulong id) => known.TryGetValue(id, out var e) ? e.Name : "?";

    public static void Load()
    {
        known.Clear();
        if (!File.Exists(File_)) return;
        foreach (var line in File.ReadAllLines(File_, Encoding.UTF8))
        {
            var p = line.Split('\t');
            if (p.Length >= 4 && ulong.TryParse(p[0], out var id)) known[id] = new Entry { Id = id, Hash = p[1], Seen = p[2], Name = p[3] };
        }
    }

    private static string Hash(byte[] key) { using var s = SHA256.Create(); return Convert.ToHexString(s.ComputeHash(key)); }

    public static bool Check(ulong id, byte[] key, string name, out bool isNew)
    {
        isNew = !known.TryGetValue(id, out var e);
        if (isNew) return true;
        if (!e.Hash.Split(',').Contains(Hash(key))) return false;
        var day = DateTime.Now.ToString("yyyy-MM-dd");
        if (e.Name != name || e.Seen != day) { e.Name = name; e.Seen = day; Save(); }
        return true;
    }

    public static void Remember(ulong id, byte[] key, string name)
    {
        known[id] = new Entry { Id = id, Hash = Hash(key), Name = name, Seen = DateTime.Now.ToString("yyyy-MM-dd") };
        Save();
    }

    /// <summary>Weiterer PC desselben Spielers; die letzten fuenf bleiben gueltig.</summary>
    public static void Add(ulong id, byte[] key)
    {
        if (!known.TryGetValue(id, out var e)) return;
        e.Hash = string.Join(",", e.Hash.Split(',').Append(Hash(key)).TakeLast(5));
        Save();
    }

    public static bool Forget(ulong id) { if (!known.Remove(id)) return false; Save(); return true; }

    private static void Save()
    {
        try
        {
            var tmp = File_ + ".neu";
            File.WriteAllLines(tmp, known.Values.OrderBy(e => e.Name).Select(e => $"{e.Id}\t{e.Hash}\t{e.Seen}\t{e.Name.Replace('\t', ' ')}"), Encoding.UTF8);
            File.Move(tmp, File_, true);
        }
        catch (Exception e) { Plugin.L.LogError("players.txt: " + e.Message); }
    }
}
