using System;
using HarmonyLib;
using Il2CppInterop.Runtime;
using MoonCleaners;
using UnityEngine;
using UnityEngine.Profiling;

namespace MoonDedicated;

/// <summary>
/// Entlastung des Servers. Er zeigt niemandem etwas, das Spiel haelt aber alles bereit, was ein Bildschirm braeuchte. Ohne Grafikkarte liegt auch
/// das im Arbeitsspeicher und wird vom Prozessor gerechnet. Abgeschaltet wird nur Anzeige; der Staub selbst, Kollision, Speichern und Abgleich
/// bleiben unangetastet. Fehlt nach einem Spielupdate eine Stelle, laeuft der Server weiter, nur mit mehr Last.
/// </summary>
internal static class Lean
{
    /// <summary>So lange bleibt ein verlassenes Staubfeld (bis zu 50 MB) geladen. Im Spiel ist es eine Minute.</summary>
    private const float Keep = 20f;

    /// <summary>So oft darf blosses Nachladen dasselbe Gebiet erneut auf "sauber" pruefen lassen, in Sekunden.</summary>
    private const float Recheck = 600f;

    /// <summary>So viel darf seit dem letzten Aufraeumen dazukommen. Das Spiel raeumt sonst erst auf, wenn sich der belegte Speicher verdoppelt hat.</summary>
    private const long Litter = 384L << 20;

    /// <summary>Eine Staubseite: zweimal 257 x 257 Punkte.</summary>
    private const long PageBytes = 2 * 257 * 257;

    private static float nextSearch, nextTidy;
    private static float[] seen = Array.Empty<float>(), queued = Array.Empty<float>();
    private static bool fetching, stroking, crowded;
    private static long floor;
    public static int Collections { get; private set; }
    public static long Freed { get; private set; }

    public static void Install(Harmony h)
    {
        void Pre(Type t, string n, string own, params Type[] args) => Patch(h, t, n, args, new HarmonyMethod(typeof(Lean), own), null);
        // Kopie des Staubs fuer die Grafikkarte: der groesste Posten, und er waechst mit jedem befahrenen Feld.
        Pre(typeof(MoonCleanMask), nameof(MoonCleanMask.Upload), nameof(NoUpload), typeof(int));
        Pre(typeof(MoonCleanMask), nameof(MoonCleanMask.Bind), nameof(Never), typeof(MaterialPropertyBlock));
        // Weiches Verblassen beim Kehren: ein halbes Megabyte je beruehrter Staubseite. "Quiet" ist der Weg des Spiels fuer Staub, den gerade keiner sieht.
        Pre(typeof(MoonCleanMask), nameof(MoonCleanMask.PaintCore), nameof(Quietly));
        // Schraege Kanten zwischen Staub und Boden, reine Anzeige ohne Kollision.
        Pre(typeof(MoonWorld), nameof(MoonWorld.UpdateDustBanks), nameof(Never));
        // Anzeigen am Bildschirmrand samt Minikarte.
        Pre(typeof(MoonPlayerHud), nameof(MoonPlayerHud.LateUpdate), nameof(Never));
        // Sucht die eigene Figur in jedem Bild unter allen Objekten. Die des Servers ist abgeschaltet und wird nie gefunden.
        Pre(typeof(MoonCrewSession), nameof(MoonCrewSession.FindLocalPlayer), nameof(Seldom));
        // Ein geladenes Staubfeld meldet alle seine Gebiete zur Pruefung an, die Pruefung laedt die Nachbarfelder, und die melden wieder ihre an. In einer weit
        // gekehrten Welt sind die ersten Felder laengst entladen, wenn die letzten dran sind: der Kreis endet nie. Kehren meldet Gebiete auf anderem Weg an.
        Pre(typeof(MoonWorld), nameof(MoonWorld.QueueLaterRegionCheck), nameof(NotAgain));
        Patch(h, typeof(MoonWorld), nameof(MoonWorld.LoadCleaning), Type.EmptyTypes, new HarmonyMethod(typeof(Lean), nameof(Fetching)), new HarmonyMethod(typeof(Lean), nameof(Fetched)));
        // Kehrstriche der Mitspieler rechnet das Spiel nur zusammengefasst (bis 3 m), wenn sie weit weg von der eigenen Figur liegen. Die des Servers steht an der
        // Basis und sieht nichts, dort kostete sonst jeder Strich einzeln. Bei Robotern bestimmt dieselbe Entfernung, wie fein sie kehren: das bleibt.
        Pre(typeof(MoonWorld), nameof(MoonWorld.DistanceFromLocalView), nameof(FarAway));
        Patch(h, typeof(MoonWorld), nameof(MoonWorld.CleanToolStroke), Type.EmptyTypes, new HarmonyMethod(typeof(Lean), nameof(Stroke)), new HarmonyMethod(typeof(Lean), nameof(Stroked)));
        // Staub an Mitspieler verschickt das Spiel eine Millisekunde je Bild. Bei halb so vielen Bildern braucht es zwei, sonst kaeme er halb so schnell an.
        Patch(h, typeof(MoonCrewSession), nameof(MoonCrewSession.TickDust), Type.EmptyTypes, null, new HarmonyMethod(typeof(Lean), nameof(ServeMore)));
    }

    private static void Patch(Harmony h, Type t, string name, Type[] args, HarmonyMethod before, HarmonyMethod after)
    {
        try { h.Patch((args.Length > 0 ? AccessTools.Method(t, name, args) : AccessTools.Method(t, name)) ?? throw new MissingMethodException(t.Name, name), before, after); }
        catch (Exception e) { Plugin.L.LogWarning(Text.S("Entlastung nicht möglich: ", "Could not reduce load: ") + e.Message); }
    }

    /// <summary>Vor dem Laden der Welt: ferne Landschaft gar nicht erst bauen (Schalter des Spiels).</summary>
    public static void BeforeWorld()
    {
        queued = seen = Array.Empty<float>(); floor = 0;
        try { MoonWorld.FarView = false; } catch (Exception e) { Plugin.L.LogWarning(e.Message); }
    }

    private static bool Never() => false;
    private static bool NoUpload(MoonCleanMask __instance) { __instance._UploadPending_k__BackingField = false; return false; }
    private static void Quietly(MoonCleanMask __instance) => __instance.Quiet = true;
    private static bool Seldom()
    {
        var now = Time.unscaledTime;
        if (now < nextSearch) return false;
        nextSearch = now + 2f;
        return true;
    }

    /// <summary>
    /// Zeit je Bild fuer Kehrstriche. Das Spiel gibt ihnen 2 ms, bei Rueckstand 4, gedacht fuer mindestens 60 Bilder. Reicht das nicht, waechst die Schlange
    /// (breite Fahrzeuge, dichte Stellen der Kugel), der Server hinkt hinterher und weist irgendwann Striche ab. Mehr Zeit kostet nur, solange Striche warten.
    /// </summary>
    public static void Pace(MoonWorld w)
    {
        var n = w.strokeCount;
        if (w.settings != null) w.settings.cleaningWorkBudgetMs = n > 300 ? 16f : 8f;
        // Zusammengefasste Striche sind guenstiger, aber in der Schlange wachsen sie nicht mehr zusammen. Staut es sich, gehen sie deshalb einzeln hinein.
        if (n > 200) crowded = true; else if (n < 50) crowded = false;
        MoonWorld.JoinFarCrewStrokes = !crowded;
    }

    private static void ServeMore(MoonCrewSession __instance)
    {
        if (__instance.dustServe is { Count: > 0 }) __instance.ServeDust();
    }

    private static void Stroke() => stroking = true;
    private static void Stroked() => stroking = false;
    private static bool FarAway(ref float __result)
    {
        if (stroking) return true;
        __result = float.MaxValue;
        return false;
    }

    private static void Fetching() => fetching = true;
    private static void Fetched() => fetching = false;
    private static bool NotAgain(int id)
    {
        if (!fetching || id < 0) return true;
        if (id >= queued.Length) Array.Resize(ref queued, id + 1024);
        var now = Time.realtimeSinceStartup;
        if (queued[id] > 0f && now - queued[id] < Recheck) return false;
        queued[id] = now;
        return true;
    }

    /// <summary>Gibt verlassene, schon gespeicherte Staubfelder zurueck. Das Spiel misst dafuer in Spielzeit, und die steht auf einem leeren Server still.</summary>
    public static void Tidy(MoonWorld w)
    {
        fetching = stroking = false; // falls dort etwas mit einem Fehler abbrach
        var now = Time.unscaledTime;
        if (now < nextTidy || w.progressStore == null) return;
        nextTidy = now + 4f;
        var game = Time.time;
        var chunks = w.chunks;
        var n = chunks.Count;
        if (seen.Length != n) seen = new float[n];
        for (var i = 0; i < n; i++)
        {
            var c = chunks[i];
            if (c.cleaning == null) { seen[i] = 0f; continue; }
            // Geladen oder benutzt: von da an zaehlt die echte Zeit.
            if (seen[i] == 0f || c.near || game - Math.Max(c.cleaningLoadedAt, c.lastDustChange) < 4f && Time.timeScale > 0.5f) { seen[i] = now; continue; }
            if (now - seen[i] < Keep || c.loading != null || c.strokesWaiting != 0 || c.progressDirty) continue;
            if (w.deferredUploads.Contains(c) || w.uploadingChunks.Contains(c)) continue;
            var size = c.cleaning.PageCount * PageBytes;
            w.UnloadCleaning(c);
            if (c.cleaning == null) floor -= size; // ist jetzt Muell und zaehlt damit als Zuwachs
        }
        var used = Profiler.GetMonoUsedSizeLong();
        if (floor == 0 || used < floor) floor = used;
        if (used - floor < Litter) return;
        // Erst die eigene Seite: jedes Objekt des Spiels, das der Mod je angefasst hat, gilt dem Spiel bis dahin als benutzt, auch ein entladenes Staubfeld.
        GC.Collect(); GC.WaitForPendingFinalizers();
        IL2CPP.il2cpp_gc_collect(2);
        floor = Profiler.GetMonoUsedSizeLong();
        Collections++; Freed = used - floor;
    }
}
