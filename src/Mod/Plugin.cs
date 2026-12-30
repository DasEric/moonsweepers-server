using System;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using MoonCleaners;
using UnityEngine;

namespace MoonDedicated;

/// <summary>
/// Ein Mod, zwei Rollen: Mit dem Startparameter "-moondedicated server.cfg" laeuft das Spiel als eigenstaendiger Server ohne
/// Steam und ohne Bild. Ohne den Parameter ist es das normale Spiel, ergaenzt um Serverliste und Direktverbindung.
/// </summary>
[BepInPlugin("moondedicated", "Moon Dedicated", Version)]
public sealed class Plugin : BasePlugin
{
    public const string Version = Build.Version;
    internal static ManualLogSource L;

    public override void Load()
    {
        L = Log;
        var args = Environment.GetCommandLineArgs();
        var at = Array.FindIndex(args, a => a.Equals("-moondedicated", StringComparison.OrdinalIgnoreCase));
        var h = new Harmony("moondedicated");
        if (at >= 0)
        {
            var file = at + 1 < args.Length && !args[at + 1].StartsWith("-") ? args[at + 1] : Path.Combine(Paths.GameRootPath, "server.cfg");
            Console.Open();
            Settings.Read(file);
            // Eigene Spielstaende neben dem Server, nicht im Benutzerordner.
            MoonDataMove.dataFolder = Settings.Data;
            Hooks.Common(h);
            Hooks.WithoutSteam(h);
            Host.Install(h); Takeover.Install(h); Relay.Install(true);
            if (Hooks.Missing.Count > 0)
            {
                L.LogFatal(Text.S("Der Server passt nicht zu dieser Spielversion: ", "This server doesn't match this game version: ") + string.Join(", ", Hooks.Missing));
                Environment.Exit(20);
            }
            // Beim allerersten Start uebersetzt BepInEx das Spiel und behaelt dabei rund 4 GB. Ein Neustart gibt sie her, bevor die Welt geladen wird.
            var made = new FileInfo(Path.Combine(Paths.BepInExRootPath, "interop", "assembly-hash.txt"));
            if (Host.Restartable && made.Exists && made.LastWriteTime > System.Diagnostics.Process.GetCurrentProcess().StartTime)
            {
                L.LogInfo(Text.S("Vorbereitung abgeschlossen, starte einmal neu, um Speicher freizugeben", "Preparation finished, restarting once to free memory"));
                Environment.Exit(Host.Again);
            }
            AddComponent<Host>();
            return;
        }
        Hooks.Common(h);
        if (Hooks.Missing.Count > 0)
        {
            // Lieber gar nicht als halb: Steam-Koop soll nach einem Spielupdate auf jeden Fall weiter gehen.
            h.UnpatchSelf();
            L.LogError("Moon Dedicated doesn't match this game version and turns itself off.");
            return;
        }
        try { Join.Install(h); Menu.Install(h); Export.Install(h); Sweep.Install(h); }
        catch (Exception e)
        {
            h.UnpatchSelf();
            L.LogError("Moon Dedicated doesn't match this game version and turns itself off: " + e.Message);
            return;
        }
        AddComponent<Client>();
    }
}
