using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MoonCleaners;
using UnityEngine;

namespace MoonDedicated;

/// <summary>
/// Neue Versionen auf GitHub. Der Server meldet sie in der Konsole, und unter Windows holt MoonServer.exe sie selbst; im Spiel laedt ein Klick den neuen Installer, der nach dem
/// Beenden des Spiels aktualisiert und es wieder startet. Uebertragen wird nichts ausser der Abfrage selbst.
/// </summary>
internal static class Updates
{
    public const string Repo = "DasEric/moonsweepers-server", Setup = "MoonSweepers-Mod-Setup.exe";

    internal enum State { Idle, Checking, Available, Loading, Ready, Failed }

    public static volatile State Now = State.Idle;
    public static volatile int Percent;
    public static string Latest { get; private set; } = "";
    public static event Action Changed;

    private static string url, digest, file;
    private static long size;
    private static float checkedAt = -10000f;
    private static State shown;
    private static int shownPercent;

    // Beides nur fuer Tests: eine andere Auskunft und ein Neustart ohne Steam.
    private static readonly string testUrl = Environment.GetEnvironmentVariable("MOON_UPDATE_URL"), testRestart = Environment.GetEnvironmentVariable("MOON_UPDATE_RESTART");
    private static string Source => testUrl ?? $"https://api.github.com/repos/{Repo}/releases/latest";

    private static HttpClient Web(int seconds)
    {
        var w = new HttpClient { Timeout = TimeSpan.FromSeconds(seconds) };
        w.DefaultRequestHeaders.UserAgent.ParseAdd("MoonDedicated/" + Plugin.Version);
        return w;
    }

    /// <returns>wahr, wenn es etwas Neueres gibt</returns>
    private static async Task<bool> Ask()
    {
        using var web = Web(15);
        using var json = JsonDocument.Parse(await web.GetStringAsync(Source).ConfigureAwait(false));
        var tag = json.RootElement.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || latest <= Version.Parse(Plugin.Version)) return false;
        url = null;
        foreach (var a in json.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != Setup) continue;
            var link = a.GetProperty("browser_download_url").GetString() ?? "";
            if (testUrl == null && !link.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase)) continue;
            url = link;
            size = a.GetProperty("size").GetInt64();
            digest = a.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
        }
        Latest = latest.ToString();
        return true;
    }

    // ---- Server ----

    /// <summary>So oft fragt der Server nach, in Sekunden.</summary>
    public static float Interval => testUrl == null ? 1800f : 10f;
    public static volatile bool Newer;

    public static void Announce() => Task.Run(async () =>
    {
        try { if (!await Ask() || Newer) return; Newer = true; Plugin.L.LogInfo(Text.S($"Neue Version {Latest} verfügbar: ", $"New version {Latest} available: ") + $"https://github.com/{Repo}/releases/latest"); }
        catch { } // ohne Internet eben nicht
    });

    // ---- Spieler ----

    /// <summary>Hoechstens alle halbe Stunde, und nur wenn jemand die Serverliste ansieht.</summary>
    public static void Check()
    {
        if (Now is not (State.Idle or State.Failed) || Time.realtimeSinceStartup - checkedAt < 1800f) return;
        checkedAt = Time.realtimeSinceStartup;
        Now = State.Checking;
        Task.Run(async () =>
        {
            Tidy();
            try { Now = await Ask() && url != null ? State.Available : State.Idle; }
            catch (Exception e) { Plugin.L.LogInfo("Update check: " + e.Message); Now = State.Idle; }
        });
    }

    // Installer frueherer Updates; einer, der noch laeuft, laesst sich nicht loeschen und bleibt.
    private static void Tidy()
    {
        try
        {
            foreach (var d in Directory.GetDirectories(Path.GetTempPath(), "moondedicated-*"))
                try { File.Delete(Path.Combine(d, Setup)); Directory.Delete(d); } catch { }
        }
        catch { }
    }

    public static void Install()
    {
        if (Now is not (State.Available or State.Failed) || url == null) return;
        Percent = 0;
        Now = State.Loading;
        Task.Run(async () =>
        {
            try { file = await Download(); Now = State.Ready; }
            catch (Exception e) { Plugin.L.LogWarning("Update: " + e.Message); Now = State.Failed; }
        });
    }

    private static async Task<string> Download()
    {
        var folder = Path.Combine(Path.GetTempPath(), "moondedicated-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var to = Path.Combine(folder, Setup);
        using var web = Web(900);
        using var answer = await web.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        answer.EnsureSuccessStatusCode();
        using var hash = SHA256.Create();
        long got = 0;
        using (var from = await answer.Content.ReadAsStreamAsync())
        using (var f = File.Create(to))
        {
            var b = new byte[1 << 16];
            for (int n; (n = await from.ReadAsync(b)) > 0;)
            {
                await f.WriteAsync(b.AsMemory(0, n));
                hash.TransformBlock(b, 0, n, null, 0);
                got += n;
                Percent = (int)Math.Min(100, got * 100 / Math.Max(1, size));
            }
        }
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        var sum = "sha256:" + Convert.ToHexString(hash.Hash).ToLowerInvariant();
        if (got != size || digest != "" && !string.Equals(sum, digest, StringComparison.OrdinalIgnoreCase)) { Directory.Delete(folder, true); throw new InvalidDataException("download is damaged"); }
        return to;
    }

    /// <summary>Jedes Bild im Spielfaden.</summary>
    public static void Pump()
    {
        if (Now == State.Ready) Restart();
        if (Now == shown && Percent == shownPercent) return;
        shown = Now; shownPercent = Percent;
        Changed?.Invoke();
    }

    private static void Restart()
    {
        try
        {
            var game = BepInEx.Paths.GameRootPath;
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, Arguments = $"/update \"{game}\" {Environment.ProcessId} {testRestart ?? "steam"}" });
        }
        catch (Exception e) { Plugin.L.LogWarning("Update: " + e.Message); Now = State.Failed; return; } // zum Beispiel die Nachfrage von Windows verneint
        Now = State.Idle;
        MoonSession.quitting = true;
        Application.Quit();
    }
}
