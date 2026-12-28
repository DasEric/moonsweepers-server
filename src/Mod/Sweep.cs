using System;
using System.Collections.Generic;
using HarmonyLib;
using MoonCleaners;
using UnityEngine;

namespace MoonDedicated;

/// <summary>
/// Kehren auf der Seite des Spielers. Weicht sein Staub vom Server ab, schickt der eine ganze Staubseite (etwa 6 x 6 m), und das Spiel ersetzt damit die eigene.
/// Was der Spieler gerade erst gekehrt hat, ist aber noch unterwegs und fehlt darin: Hinter dem Fahrzeug liegt wieder ein Streifen Staub, bis zur naechsten
/// Pruefung (rund 40 Sekunden). Solche Seiten bleiben deshalb liegen; stimmt danach wirklich etwas nicht, kommt die Seite in der naechsten Runde noch einmal.
/// </summary>
internal static class Sweep
{
    /// <summary>So lange kann ein Strich brauchen, bis der Server ihn verrechnet hat, in Sekunden. Grosszuegig, denn unter Last stehen sie dort an.</summary>
    private const float Underway = 8f;

    /// <summary>Staubseiten je Feld und Richtung.</summary>
    private const int Pages = 64;

    private readonly struct Stroke
    {
        public readonly Vector3 From, To; public readonly float Half, Time;
        public Stroke(Vector3 from, Vector3 to, float half, float time) { From = from; To = to; Half = half; Time = time; }
    }

    private static readonly Queue<Stroke> mine = new();
    public static int Kept { get; private set; }

    public static void Install(Harmony h)
    {
        void Pre(Type t, string n, string own)
        {
            try { h.Patch(AccessTools.Method(t, n) ?? throw new MissingMethodException(t.Name, n), new HarmonyMethod(typeof(Sweep), own)); }
            catch (Exception e) { Plugin.L.LogWarning("Dust strips may flicker: " + e.Message); }
        }
        Pre(typeof(MoonCrewSession), nameof(MoonCrewSession.FlushStroke), nameof(Sent));
        Pre(typeof(MoonWorld), nameof(MoonWorld.InstallHostDust), nameof(Arrived));
    }

    private static Stroke Current(MoonCrewSession s) { var o = s.outgoing; return new Stroke(o.from, o.to, o.width * 0.5f + o.edge, Time.realtimeSinceStartup); }

    /// <summary>Das Spiel schickt den zuletzt gesammelten Strich ab.</summary>
    private static void Sent(MoonCrewSession __instance)
    {
        if (!Room.Active || !__instance.hasOutgoing) return;
        var s = Current(__instance);
        while (mine.Count > 0 && s.Time - mine.Peek().Time > Underway) mine.Dequeue();
        mine.Enqueue(s);
    }

    private static bool Arrived(MoonWorld __instance, MoonWorld.Chunk __0, int __1)
    {
        if (!Room.Active) return true;
        try
        {
            var session = MoonCrewSession.Instance;
            var now = Time.realtimeSinceStartup;
            while (mine.Count > 0 && now - mine.Peek().Time > Underway) mine.Dequeue();
            var current = session != null && session.hasOutgoing;
            if (mine.Count == 0 && !current) return true;

            var origin = __instance.transform.position; var radius = __instance.settings.radius; float n = __instance.settings.chunksPerFace;
            Vector3 Corner(int x, int y) => MoonTerrain.CubeDirection(__0.face, (__0.x + x / (float)Pages) / n * 2f - 1f, (__0.y + y / (float)Pages) / n * 2f - 1f).normalized * radius;
            int px = __1 & Pages - 1, py = __1 / Pages;
            Vector3 a = Corner(px, py), b = Corner(px + 1, py + 1), c = Corner(px + 1, py), d = Corner(px, py + 1), middle = (a + b) * 0.5f;
            var reach = Mathf.Max((a - b).magnitude, (c - d).magnitude) * 0.5f;
            bool Over(in Stroke s)
            {
                // Auf Kugelhoehe verglichen, Berg und Tal spielen so keine Rolle.
                Vector3 from = (s.From - origin).normalized * radius, way = (s.To - origin).normalized * radius - from;
                var t = way.sqrMagnitude > 1e-6f ? Mathf.Clamp01(Vector3.Dot(middle - from, way) / way.sqrMagnitude) : 0f;
                return (from + way * t - middle).magnitude < reach + s.Half;
            }
            if (current && Over(Current(session))) { Kept++; return false; }
            foreach (var s in mine) if (Over(s)) { Kept++; return false; }
        }
        catch (Exception e) { Plugin.L.LogDebug(e.Message); }
        return true;
    }
}
