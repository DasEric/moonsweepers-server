using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using UnityEngine;

namespace MoonDedicated;

/// <summary>
/// Hinweis auf neue Versionen. Gefragt wird nur nach der Nummer der neuesten Version auf GitHub; heruntergeladen oder installiert wird nichts, und uebertragen
/// wird nichts ausser der Abfrage selbst. Der Server meldet es in der Konsole, das Spiel in der Serverliste mit einem Knopf zur Downloadseite.
/// </summary>
internal static class Updates
{
    private const string Repo = "DasEric/moonsweepers-server";
    public const string Page = $"https://github.com/{Repo}/releases/latest";

    /// <summary>Die neuere Version, oder leer, wenn es keine gibt.</summary>
    public static volatile string Latest = "";
    public static event Action Changed;

    private static string shown = "";
    private static float nextLook;
    private static readonly string testUrl = Environment.GetEnvironmentVariable("MOON_UPDATE_URL"); // nur fuer Tests

    /// <summary>Hoechstens alle halbe Stunde: beim Server laufend, im Spiel nur, wenn jemand die Serverliste ansieht.</summary>
    public static void Check()
    {
        if (Latest != "" || Time.realtimeSinceStartup < nextLook) return;
        nextLook = Time.realtimeSinceStartup + 1800f;
        Task.Run(async () =>
        {
            try
            {
                using var web = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                web.DefaultRequestHeaders.UserAgent.ParseAdd("MoonDedicated/" + Plugin.Version);
                using var json = JsonDocument.Parse(await web.GetStringAsync(testUrl ?? $"https://api.github.com/repos/{Repo}/releases/latest").ConfigureAwait(false));
                var tag = json.RootElement.GetProperty("tag_name").GetString() ?? "";
                if (Version.TryParse(tag.TrimStart('v', 'V'), out var v) && v > Version.Parse(Plugin.Version)) Latest = v.ToString();
            }
            catch { } // ohne Internet eben nicht
        });
    }

    /// <summary>Jedes Bild im Spielfaden.</summary>
    public static void Pump()
    {
        if (Latest == shown) return;
        shown = Latest;
        Changed?.Invoke();
    }

    public static void Open() => Application.OpenURL(Page);
}
