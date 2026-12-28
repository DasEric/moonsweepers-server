using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MoonCleaners;
using UnityEngine;

namespace MoonDedicated;

/// <summary>
/// Bauen. Wer in einer fremden Welt baut, sieht das Teil sofort, und der Gastgeber prueft es danach noch einmal. Lehnt er ab, verschwindet es nach ein paar
/// Sekunden wieder, ohne dass das Spiel ein Wort dazu sagt.
/// </summary>
internal static class Construction
{
    /// <summary>Ab diesem Abstand der Grundflaechen gilt ein Platz beim Bauenden als frei. Im Spiel sind es 4 cm; der eine gibt fuer Rundungen nach.</summary>
    private const float Free = 0.03f;

    /// <summary>Bauteile und Foerderbaender, Abbau (Nummern des Spiels).</summary>
    private const byte Structures = 11, Removal = 107;

    private static MoonDepotSnapshot blocked;
    private static string failed, told;
    private static float toldAt;
    private static ulong request;

    // ---- Server ----

    public static void Install(Harmony h)
    {
        void Post(string n, string own, params Type[] args)
        {
            try { h.Patch(AccessTools.Method(typeof(MoonWorld), n, args.Length > 0 ? args : null) ?? throw new MissingMethodException(nameof(MoonWorld), n), postfix: new HarmonyMethod(typeof(Construction), own)); }
            catch (Exception e) { Plugin.L.LogWarning(Text.S("Bauprüfung nicht angepasst: ", "Building check not adjusted: ") + e.Message); }
        }
        Post(nameof(MoonWorld.PieceConflict), nameof(Conflict));
        Post(nameof(MoonWorld.ReadConstruction), nameof(Read));
        Post(nameof(MoonWorld.ValidateCrewPieces), nameof(Pieces));
        Post(nameof(MoonWorld.ValidateCrewRoutes), nameof(Routes));
        Post(nameof(MoonWorld.TryCrewStructures), nameof(Done), typeof(Il2CppSystem.IO.BinaryReader), typeof(string), typeof(int), typeof(bool), typeof(Vector3));
    }

    /// <summary>
    /// Der Bauende misst den Abstand zum Nachbarn an den Grundflaechen, der Gastgeber vergleicht nur die ganzen Kaesten. Auf unebenem Boden stehen beide Teile
    /// verschieden schraeg, die Kaesten beruehren sich oben, und der Gastgeber lehnt ab, was beim Bauenden gruen war. Hier gilt deshalb dieselbe Regel wie dort.
    /// </summary>
    private static void Conflict(MoonWorld __instance, MoonDepotBuildDefinition __1, Vector3 __2, Quaternion __3, MoonDepotSnapshot __4, ref bool __result)
    {
        if (!__result) return;
        try
        {
            __instance.StructurePose(__4, out var place, out var turn);
            if (Gap(place - __2, __3, __1.halfFootprint, turn, __instance.PlacedDefinition(__4).halfFootprint) > Free) { __result = false; return; }
        }
        catch (Exception e) { Plugin.L.LogDebug(e.Message); }
        blocked = __4;
    }

    /// <summary>Groesster Abstand zweier Rechtecke entlang ihrer vier Kanten, wie in MoonWorld.DepotObstaclesClear. Unter null ueberlappen sie sich.</summary>
    internal static float Gap(Vector3 between, Quaternion a, Vector2 halfA, Quaternion b, Vector2 halfB)
    {
        Vector3 ax = a * Vector3.right, az = a * Vector3.forward, bx = b * Vector3.right, bz = b * Vector3.forward;
        float Along(Vector3 n) => Mathf.Abs(Vector3.Dot(between, n))
            - halfA.x * Mathf.Abs(Vector3.Dot(n, ax)) - halfA.y * Mathf.Abs(Vector3.Dot(n, az)) - halfB.x * Mathf.Abs(Vector3.Dot(n, bx)) - halfB.y * Mathf.Abs(Vector3.Dot(n, bz));
        return Mathf.Max(Mathf.Max(Along(ax), Along(az)), Mathf.Max(Along(bx), Along(bz)));
    }

    private static void Read(bool __result) { failed = __result ? null : Text.S("Daten passen nicht zum Stand der Welt", "doesn't match the current world"); blocked = null; }

    private static void Pieces(MoonWorld __instance, MoonWorld.ConstructionBatch __0, bool __result)
    {
        if (__result) return;
        failed = List(__instance, __0) + (blocked == null ? Text.S("Platz oder Bauteil nicht erlaubt", "place or piece not allowed") : Text.S("steht im Weg: ", "blocked by ") + Name(__instance, blocked));
    }

    private static void Routes(MoonWorld __instance, MoonWorld.ConstructionBatch __0, bool __result)
    {
        if (!__result) failed = List(__instance, __0) + Text.S($"{__0.Routes?.Count ?? 0} Förderbänder nicht erlaubt", $"{__0.Routes?.Count ?? 0} conveyors not allowed");
    }

    private static void Done(string __1, bool __3, Vector3 __4, bool __result)
    {
        if (__result) return;
        var who = ulong.TryParse(__1?.Split('-').Last(), out var id) ? Room.Find(id)?.Name ?? __1 : __1;
        var text = Text.S($"Bau abgelehnt: {who} ", $"Construction refused: {who} ") + $"({__4.x:0} {__4.y:0} {__4.z:0}){(__3 ? Text.S(", Abbau", ", removal") : "")}: {failed ?? Text.S("Geld, Rechte oder Speicherstand", "money, permission or save state")}";
        if (text == told && Time.unscaledTime - toldAt < 30f) return;
        told = text; toldAt = Time.unscaledTime;
        Plugin.L.LogWarning(text);
    }

    private static string List(MoonWorld w, MoonWorld.ConstructionBatch batch)
    {
        var names = new List<string>();
        if (batch.Pieces is { } pieces) for (var i = 0; i < pieces.Count && i < 4; i++) names.Add(Name(w, pieces[i]));
        return names.Count == 0 ? "" : string.Join(", ", names) + " - ";
    }

    private static string Name(MoonWorld w, MoonDepotSnapshot d)
    {
        string name = null;
        try { name = w.PlacedDefinition(d)?.displayName; } catch { }
        return $"{(string.IsNullOrEmpty(name) ? "#" + d.kind : name)} ({d.x:0.0} {d.y:0.0} {d.z:0.0})";
    }

    // ---- Spieler ----

    /// <summary>Sagt dem Spieler, dass der Server sein Bauteil nicht angenommen hat. Fehlende Rechte meldet das Spiel selbst.</summary>
    public static void Pump()
    {
        if (!Room.Active || MoonCrewSession.Instance is not { } session) { request = 0; return; }
        var last = session.LatestDecision;
        if (last.Request == request) return;
        request = last.Request;
        if (last.Action is Structures or Removal && last.Decision is not (CrewDecision.Accepted or CrewDecision.Permission))
            session.Notify(last.Action == Structures ? Text.T("The server refused this piece. Try right next to it.") : Text.T("The server refused to remove this piece."));
    }
}
