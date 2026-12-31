using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;
using MoonCleaners;
using UnityEngine;
using UnityEngine.Profiling;
using Object = UnityEngine.Object;

namespace MoonDedicated;

/// <summary>Befehl "debug": schreibt alle zehn Sekunden nach "logs", was Prozessor und Speicher belegt, und dazu jede Aenderung an den Bauten. Ausgeschaltet kostet es nichts.</summary>
internal static class Debug
{
    private const float Every = 10f, Details = 60f, Objects = 300f;
    private const long Largest = 10 << 20;

    private sealed class Stage { public string Name; public long Ticks, Longest; public int Calls; }

    private static readonly Dictionary<MethodBase, Stage> stages = new();
    private static bool measuring, patched;
    private static string file;
    private static float last, nextDetails, nextObjects;
    private static int frames, slow;
    private static double longest;
    private static long lastBytesIn, lastBytesOut;
    private static (long Used, long Waits, long Waited, double Cores) cpu;
    private static TimeSpan own;
    private static Dictionary<string, (string Name, long Ticks)> threads = new();
    private static Task<string> threadLine;

    public static bool On => file != null;

    public static void Start()
    {
        var folder = Path.Combine(Settings.Root, "logs");
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.GetFiles(folder, "debug-*.log").OrderByDescending(f => f, StringComparer.Ordinal).Skip(4)) try { File.Delete(old); } catch (IOException) { }
        file = Path.Combine(folder, $"debug-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        if (!patched) { patched = true; Patch(); }
        measuring = true;
        nextDetails = nextObjects = 0;
        Reset(Time.unscaledTime, Room.Server);
        Write($"Moon Dedicated {Plugin.Version}, Moon Sweepers {Application.version}, {SystemInfo.operatingSystem}\n" +
              $"{SystemInfo.processorType.Trim()}, {SystemInfo.processorCount} threads, limit {(cpu.Cores > 0 ? $"{cpu.Cores:0.##} cores" : "none")}, memory {(Load.Now() is { Known: true } m ? m : $"{SystemInfo.systemMemorySize} MB")}, job workers {Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount}\n" +
              $"world \"{Settings.World}\", fps {Settings.Fps}/{Settings.IdleFps}, max_players {Settings.MaxPlayers}, save_minutes {Settings.SaveMinutes}\n" +
              "cpu: 100 % = one core. graphics: memory of the software renderer. wait: time the container was held back by its cpu limit.");
        Plugin.L.LogInfo(Text.S("Debug-Protokoll an: ", "Debug log on: ") + file.Replace(@"Z:\home\container\", "").Replace('\\', '/') + Text.S("  (\"debug\" schaltet es wieder aus)", "  (type \"debug\" again to turn it off)"));
    }

    public static void Stop()
    {
        if (!On) return;
        Write("end");
        measuring = false; file = null;
        Plugin.L.LogInfo(Text.S("Debug-Protokoll aus", "Debug log off"));
    }

    private static void Patch()
    {
        // Die Stufen, in die das Spiel seine Arbeit selbst aufteilt, und die Teile des Mods
        var h = new Harmony("moondedicated.debug");
        var world = new[] { "Update", "EnsureObserverBedrock", "RefreshDetails", "StreamGround", "RefreshGroundLods", "ProcessToolStrokes", "UpdateCleaningCollisions", "ShowCleaning", "UploadCleaning",
            "LoadCleaning", "UnloadCleaning", "UpdateProgress", "SaveProgress", "StepConveyors", "StepPresses", "StepOwnedVehicles", "StepFarRobots", "FlushCrewRuns", "WriteCrewDustPage" };
        foreach (var (type, names) in new[] { (typeof(MoonWorld), world), (typeof(MoonCrewSession), new[] { "Update", "TickDust", "ServeDust" }), (typeof(MoonConveyorNetwork), new[] { "LateUpdate" }), (typeof(Room), new[] { "Pump" }) })
            foreach (var name in names)
                try
                {
                    if (AccessTools.Method(type, name) is not { } m) continue;
                    h.Patch(m, new HarmonyMethod(typeof(Debug), nameof(Enter)), new HarmonyMethod(typeof(Debug), nameof(Leave)));
                    stages[m] = new Stage { Name = type.Name.Replace("Moon", "") + "." + name };
                }
                catch (Exception e) { Plugin.L.LogDebug($"{type.Name}.{name}: {e.Message}"); }
    }

    private static void Enter(out long __state) => __state = measuring ? Stopwatch.GetTimestamp() : 0;

    private static void Leave(MethodBase __originalMethod, long __state)
    {
        if (__state == 0 || !stages.TryGetValue(__originalMethod, out var s)) return;
        var t = Stopwatch.GetTimestamp() - __state;
        s.Ticks += t; s.Calls++; if (t > s.Longest) s.Longest = t;
    }

    /// <summary>Einzelnes Ereignis, zum Beispiel aus dem Bauen.</summary>
    public static void Note(string topic, string text)
    {
        if (!On) return;
        try { Write($"{topic,-9} {text}"); } catch (IOException) { }
    }

    /// <summary>In jedem Bild.</summary>
    public static void Frame(MoonWorld w, ServerNet net)
    {
        if (!On) return;
        double ms = Time.unscaledDeltaTime * 1000;
        frames++; if (ms > longest) longest = ms; if (ms > 100) slow++;
        var now = Time.unscaledTime;
        if (now - last < Every) return;
        try { Report(now, w, net); }
        catch (IOException e) { Plugin.L.LogWarning("debug: " + e.Message); measuring = false; file = null; return; }
        catch (Exception e) { Write("error " + e.Message); }
        Reset(now, net);
        if (On && new FileInfo(file).Length > Largest) Start();
    }

    private static void Reset(float now, ServerNet net)
    {
        last = now; frames = slow = 0; longest = 0;
        if (net != null) { lastBytesIn = net.BytesIn; lastBytesOut = net.BytesOut; }
        cpu = Load.Processor();
        own = Process.GetCurrentProcess().TotalProcessorTime;
        foreach (var s in stages.Values) { s.Ticks = s.Longest = 0; s.Calls = 0; }
    }

    private static void Report(float now, MoonWorld w, ServerNet net)
    {
        double seconds = now - last;
        var b = new StringBuilder();
        var p = Load.Processor(); var m = Load.Now();
        using var process = Process.GetCurrentProcess();
        b.Append($"fps {frames / seconds:0.0}, longest frame {longest:0} ms, {slow} over 100 ms, game time x{Time.timeScale:0.##}, players {Math.Max(0, Room.Members.Count - 1)}\n");
        b.Append($"  cpu       server {(process.TotalProcessorTime - own).TotalSeconds / seconds * 100:0} %");
        if (p.Used > 0) b.Append($", container {(p.Used - cpu.Used) / seconds / 1e4:0} %, wait {(p.Waited - cpu.Waited) / 1000} ms in {p.Waits - cpu.Waits} periods");
        b.Append($"\n  memory    ");
        b.Append(m.Known ? $"container {m}: own {m.Own >> 20}, graphics {m.Shared >> 20}, files {m.Files >> 20}" : $"process {process.WorkingSet64 >> 20} MB");
        b.Append($"; game data {Profiler.GetMonoUsedSizeLong() >> 20}/{Profiler.GetMonoHeapSizeLong() >> 20}, engine {Profiler.GetTotalAllocatedMemoryLong() >> 20}/{Profiler.GetTotalReservedMemoryLong() >> 20}, mod {GC.GetTotalMemory(false) >> 20} MB\n");
        if (net != null) b.Append($"  network   in {(net.BytesIn - lastBytesIn) / seconds / 1024:0.0} KB/s, out {(net.BytesOut - lastBytesOut) / seconds / 1024:0.0} KB/s\n");
        if (w != null) b.Append(Fields(w));
        var per = 1000.0 / Stopwatch.Frequency;
        b.Append("  ms/s      " + string.Join(", ", stages.Values.Where(s => s.Ticks * per / seconds >= 0.05).OrderByDescending(s => s.Ticks).Take(14)
            .Select(s => $"{s.Name} {s.Ticks * per / seconds:0.0} (x{s.Calls / seconds:0.#}, max {s.Longest * per:0})")) + "\n");
        if (threadLine is { IsCompletedSuccessfully: true }) { b.Append(threadLine.Result); threadLine = null; }
        if (now >= nextDetails)
        {
            nextDetails = now + Details;
            if (w != null) b.Append(Observers(w));
            if (threadLine == null) threadLine = Task.Run(Busiest); // viele kleine Dateien, das haelt sonst das Spiel auf
        }
        if (now >= nextObjects) { nextObjects = now + Objects; b.Append(Assets()); }
        Write(b.ToString().TrimEnd('\n'));
    }

    private static string Fields(MoonWorld w)
    {
        int near = 0, loaded = 0, pages = 0, dirty = 0, loading = 0;
        var chunks = w.chunks;
        for (int i = 0, n = chunks.Count; i < n; i++)
        {
            var c = chunks[i];
            if (c.near) near++;
            if (c.loading != null) loading++;
            if (c.cleaning is not { } mask) continue;
            loaded++; pages += mask.PageCount; if (c.progressDirty) dirty++;
        }
        return $"  dust      {loaded} fields loaded ({pages} pages, {pages * 2L * 66049 >> 20} MB), {near} near a player, {loading} loading, {dirty} unsaved, {w.ChunkUnloads} dropped so far; strokes waiting {w.strokeCount} (oldest {Lean.Behind(w):0.0} s), region checks waiting {w.regionChecks.Count} + {w.laterRegionChecks.Count}; {Lean.Collections} cleanups, last one freed {Lean.Freed >> 20} MB\n";
    }

    private static string Observers(MoonWorld w)
    {
        var list = new List<string>();
        foreach (var o in w.observers) if (o != null) { var p = o.position; list.Add($"{(w.IsCrewObserver(o) ? "player" : "server")} {p.x:0} {p.y:0} {p.z:0}"); }
        return "  places    " + string.Join(" | ", list) + "\n";
    }

    private static string Busiest()
    {
        var now = Load.Threads(); var before = threads; threads = now;
        if (before.Count == 0 || now.Count == 0) return "";
        var top = now.Select(t => (t.Value.Name, Ticks: t.Value.Ticks - (before.TryGetValue(t.Key, out var old) ? old.Ticks : 0))).Where(t => t.Ticks > 0)
            .GroupBy(t => t.Name).Select(g => (g.Key, Count: g.Count(), Ticks: g.Sum(t => t.Ticks))).OrderByDescending(t => t.Ticks).ToArray();
        double all = Math.Max(1, top.Sum(t => t.Ticks));
        return $"  threads   {now.Count}, share of the last minute: " + string.Join(", ", top.Take(12).Select(t => $"{t.Key}{(t.Count > 1 ? " x" + t.Count : "")} {t.Ticks / all * 100:0} %")) + "\n";
    }

    private static string Assets()
    {
        string Sum<T>(string name) where T : Object
        {
            long bytes = 0; var groups = new Dictionary<string, (long, int)>(); var all = Resources.FindObjectsOfTypeAll<T>();
            foreach (var o in all)
            {
                var n = Profiler.GetRuntimeMemorySizeLong(o); bytes += n;
                var title = string.IsNullOrEmpty(o.name) ? "?" : o.name; groups.TryGetValue(title, out var g); groups[title] = (g.Item1 + n, g.Item2 + 1);
            }
            return $"  {name,-9} {all.Length}, {bytes >> 20} MB: " + string.Join(", ", groups.OrderByDescending(g => g.Value.Item1).Take(6).Select(g => $"{g.Key} x{g.Value.Item2} {g.Value.Item1 >> 20}")) + "\n";
        }
        return Sum<Texture>("textures") + Sum<Mesh>("meshes") + $"  objects   {Resources.FindObjectsOfTypeAll<GameObject>().Length}\n";
    }

    /// <summary>Jede Zeile sofort auf die Platte, damit nach einem Absturz auch die letzte da ist.</summary>
    private static void Write(string text) => File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss}  {text}\n");
}
