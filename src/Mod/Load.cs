using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace MoonDedicated;

/// <summary>Speicher und Rechenzeit, wie der Container sie sieht (Linux, ueber das Laufwerk Z: von Wine). Unter Windows bleibt alles leer.</summary>
internal static class Load
{
    private const string Group = @"Z:\sys\fs\cgroup\";

    public readonly struct Memory
    {
        /// <summary>Alles in Bytes. Shared: vor allem Grafikdaten, die ohne Grafikkarte im Arbeitsspeicher liegen. Files: Zwischenspeicher fuer Dateien, den Linux bei Bedarf hergibt.</summary>
        public readonly long Limit, Own, Shared, Files;
        public Memory(long limit, long own, long shared, long files) { Limit = limit; Own = own; Shared = shared; Files = files; }
        public long Used => Own + Shared;
        public bool Known => Used > 0;
        public double Part => Limit > 0 ? (double)Used / Limit : 0;
        public override string ToString() => Limit > 0 ? $"{Used >> 20}/{Limit >> 20} MB" : $"{Used >> 20} MB";
    }

    private static string Text(string file) { try { return File.ReadAllText(file); } catch { return null; } }
    private static long Number(string text) => long.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static Dictionary<string, long> Table(string file)
    {
        var all = new Dictionary<string, long>();
        foreach (var line in (Text(file) ?? "").Split('\n')) { var at = line.IndexOf(' '); if (at > 0) all[line[..at]] = Number(line[(at + 1)..]); }
        return all;
    }

    public static Memory Now()
    {
        var v2 = Table(Group + "memory.stat");
        if (v2.TryGetValue("anon", out var anon)) return new Memory(Number(Text(Group + "memory.max")), anon + v2.GetValueOrDefault("kernel"), v2.GetValueOrDefault("shmem"), v2.GetValueOrDefault("file") - v2.GetValueOrDefault("shmem"));
        var v1 = Table(Group + @"memory\memory.stat");
        if (!v1.TryGetValue("total_rss", out var rss)) return default;
        var limit = Number(Text(Group + @"memory\memory.limit_in_bytes"));
        return new Memory(limit > 1L << 50 ? 0 : limit, rss, v1.GetValueOrDefault("total_shmem"), v1.GetValueOrDefault("total_cache") - v1.GetValueOrDefault("total_shmem"));
    }

    /// <summary>Verbrauchte Rechenzeit in Mikrosekunden, wie oft und wie lange der Container wegen seiner CPU-Grenze warten musste, und die Grenze in Kernen (0 = keine).</summary>
    public static (long Used, long Waits, long Waited, double Cores) Processor()
    {
        var s = Table(Group + "cpu.stat");
        var max = (Text(Group + "cpu.max") ?? "").Split(' ');
        var cores = max.Length == 2 && Number(max[0]) > 0 && Number(max[1]) > 0 ? (double)Number(max[0]) / Number(max[1]) : 0;
        return (s.GetValueOrDefault("usage_usec"), s.GetValueOrDefault("nr_throttled"), s.GetValueOrDefault("throttled_usec"), cores);
    }

    /// <summary>Rechenzeit je Faden aller Prozesse im Container, in Hundertstelsekunden.</summary>
    public static Dictionary<string, (string Name, long Ticks)> Threads()
    {
        var all = new Dictionary<string, (string, long)>();
        try
        {
            foreach (var process in Directory.GetDirectories(@"Z:\proc").Where(d => char.IsDigit(Path.GetFileName(d)[0])))
                foreach (var thread in Directory.GetDirectories(process + @"\task"))
                {
                    // "123 (Name mit Leerzeichen) S ...", danach sind die Felder 12 und 13 Rechenzeit im Programm und im System
                    var stat = Text(thread + @"\stat");
                    int from = stat?.IndexOf('(') ?? -1, to = stat?.LastIndexOf(')') ?? -1;
                    if (from < 0 || to < from) continue;
                    var f = stat[(to + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length > 12) all[Path.GetFileName(thread)] = (stat[(from + 1)..to], Number(f[11]) + Number(f[12]));
                }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return all;
    }
}
