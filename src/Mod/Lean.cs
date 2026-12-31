using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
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
        // Reifenspuren und Fussabdruecke, reine Anzeige auf einer Karte mit 4096 x 4096 Punkten. Das Spiel rechnet sie samt ihren Verkleinerungen in jedem Bild
        // neu, sobald irgendwo auf dem Mond ein Rad rollt. Ohne Grafikkarte kostet allein das mehr als die ganze uebrige Welt.
        Pre(typeof(MoonVehicleTracks), nameof(MoonVehicleTracks.LateUpdate), nameof(Never));
        Pre(typeof(MoonPlayerVisual), nameof(MoonPlayerVisual.StepPrints), nameof(Never));
        Pre(typeof(MoonDustPrints), nameof(MoonDustPrints.LateUpdate), nameof(Never));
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
        // Andere Mods stellen dieselbe Zeit ein (Moon Sweepers Expansion in jedem Bild zurueck auf 2 ms, weil am Server niemand faehrt). Deshalb als Letzter, direkt vor dem Rechnen.
        Patch(h, typeof(MoonWorld), nameof(MoonWorld.ProcessToolStrokes), Type.EmptyTypes, new HarmonyMethod(typeof(Lean), nameof(Budget)) { priority = Priority.Last }, null);
        // Staub an Mitspieler verschickt das Spiel eine Millisekunde je Bild. Bei halb so vielen Bildern braucht es zwei, sonst kaeme er halb so schnell an.
        Patch(h, typeof(MoonCrewSession), nameof(MoonCrewSession.TickDust), Type.EmptyTypes, null, new HarmonyMethod(typeof(Lean), nameof(ServeMore)));
        // Jeder Mitspieler schickt reihum Pruefsummen seines Staubs. Fuer den Vergleich laedt das Spiel das ganze Feld, vergleicht aber erst bei der naechsten
        // Runde. In einer grossen Welt ist es bis dahin wieder entladen: staendiges Laden, und verglichen wird nie.
        Patch(h, typeof(MoonCrewSession), nameof(MoonCrewSession.HearDustSumsUp), Type.EmptyTypes, new HarmonyMethod(typeof(Lean), nameof(Asked)), null);
        Patch(h, typeof(MoonWorld), nameof(MoonWorld.HearCrewDustTruth), Type.EmptyTypes, new HarmonyMethod(typeof(Lean), nameof(Compare)), new HarmonyMethod(typeof(Lean), nameof(Compared)));
    }

    private static void Patch(Harmony h, Type t, string name, Type[] args, HarmonyMethod before, HarmonyMethod after)
    {
        try { h.Patch((args.Length > 0 ? AccessTools.Method(t, name, args) : AccessTools.Method(t, name)) ?? throw new MissingMethodException(t.Name, name), before, after); }
        catch (Exception e) { Plugin.L.LogWarning(Text.S("Entlastung nicht möglich: ", "Could not reduce load: ") + e.Message); }
    }

    /// <summary>Vor dem Laden der Welt: ferne Landschaft gar nicht erst bauen (Schalter des Spiels).</summary>
    public static void BeforeWorld()
    {
        queued = seen = Array.Empty<float>(); floor = 0; agreed.Clear(); pending.Clear();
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
    /// Bei grossem Rueckstand lieber kurz weniger Bilder: Bis zum naechsten Speichern liefe er sonst auf, und dort rechnet das Spiel alles auf einmal.
    /// </summary>
    private static void Budget(MoonWorld __instance)
    {
        var n = __instance.strokeCount;
        if (n <= 0 || __instance.settings is not { } s) return;
        var late = Behind(__instance);
        s.cleaningWorkBudgetMs = n > 1000 || late > 2f ? 28f : n > 300 || late > 0.7f ? 16f : 8f;
    }

    /// <summary>
    /// So lange wartet der aelteste Kehrstrich eines Mitspielers schon, in Sekunden: So viel hinkt der Server hinterher. Roboter zaehlen nicht, die laesst das Spiel mit
    /// Absicht warten.
    /// </summary>
    public static unsafe float Behind(MoonWorld w)
    {
        int n = w.strokeCount, head = w.strokeHead;
        if (n <= 0 || w.queuedStrokes is not { } q) return 0f;
        var p = (byte*)IL2CPP.Il2CppObjectBaseToPtrNotNull(q); // Feld: Laenge ab 0x18, Werte ab 0x20
        var length = *(int*)(p + 0x18);
        if (IL2CPP.il2cpp_array_element_size(IL2CPP.il2cpp_object_get_class((IntPtr)p)) != 0xA0 || head < 0 || head >= length || n > length) return 0f;
        for (var i = 0; i < n; i++)
        {
            var stroke = p + 0x20 + (head + i) % length * 0xA0; // Eingang ab 0x98, Roboter 0x9C
            if (stroke[0x9C] == 0) return Math.Max(0f, Time.unscaledTime - *(float*)(stroke + 0x98));
        }
        return 0f;
    }

    public static void Pace(MoonWorld w)
    {
        var n = w.strokeCount;
        // Zusammengefasste Striche sind guenstiger, aber in der Schlange wachsen sie nicht mehr zusammen. Staut es sich, gehen sie deshalb einzeln hinein.
        if (n > 200) crowded = true; else if (n < 50) crowded = false;
        MoonWorld.JoinFarCrewStrokes = !crowded;
        // Auch umgekehrt nicht vergleichen lassen: Der Server verschickt alle zwei Sekunden Pruefsummen der Seiten, an denen sich etwas tat. Sie gehen danach raus.
        if (Behind(w) > TooLate && MoonCrewSession.Instance is { } session) session.nextDustSums = Math.Max(session.nextDustSums, Time.unscaledTime + 0.5f);
        // Das Spiel laedt im Hintergrund und verwirft das Ergebnis, wenn nicht gleich wieder jemand nach dem Feld fragt.
        for (int i = pending.Count - 1, loads = 2; i >= 0 && loads > 0; i--)
        {
            var p = pending[i];
            if (Time.realtimeSinceStartup >= p.Until || Room.Find(p.From) == null) { pending.RemoveAt(i); continue; }
            var c = w.chunks[p.Field];
            if (c.cleaning == null) { w.LoadCleaning(c, false); loads--; }
        }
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

    /// <summary>Eine Pruefsumme, so wie sie in der Liste des Spiels liegt.</summary>
    private struct Sum { public int Field, Page; public ulong Value; }

    /// <summary>Was fuer ein Feld zuletzt uebereinstimmte. Gilt, bis dort wieder gekehrt wird, hoechstens aber <see cref="Recheck"/> lang.</summary>
    private sealed class Agreement { public int Revision; public float Until; public readonly Dictionary<int, ulong> Sums = new(); }

    /// <summary>Pruefsummen eines Mitspielers fuer ein Feld, das erst noch geladen wird.</summary>
    private sealed class Pending { public ulong From; public int Field, Revision; public float Until; public readonly List<Sum> Sums = new(); }

    /// <summary>
    /// Haengt der Server mit den Kehrstrichen mehr als so viele Sekunden zurueck, gleicht er keinen Staub ab: Was die Mitspieler laengst gekehrt haben, kaeme sonst zu
    /// ihnen zurueck. Ihr eigener Schutz (<see cref="Sweep"/>) deckt acht Sekunden ab. Die Pruefsummen kommen reihum wieder, es geht also nichts verloren.
    /// </summary>
    private const float TooLate = 3f;

    private const float Patience = 60f;
    private const int AtOnce = 512;

    private static readonly Dictionary<int, Agreement> agreed = new();
    private static readonly List<Pending> pending = new();
    private static readonly HashSet<int> open = new();
    private static readonly HashSet<long> different = new();
    private static ulong asker;

    private static void Asked(ulong __0) => asker = __0;

    private static Agreement Agreed(int field, int revision)
    {
        var now = Time.realtimeSinceStartup;
        if (!agreed.TryGetValue(field, out var a) || a.Revision != revision || now >= a.Until) agreed[field] = a = new Agreement { Revision = revision, Until = now + Recheck };
        return a;
    }

    private static unsafe Span<Sum> Sums(Il2CppObjectBase list)
    {
        var p = (byte*)IL2CPP.Il2CppObjectBaseToPtrNotNull(list); // List: Feld ab 0x10, Anzahl ab 0x18; Feld: Laenge ab 0x18, Werte ab 0x20
        var items = *(byte**)(p + 0x10); var n = *(int*)(p + 0x18);
        return items == null || n <= 0 || n > *(int*)(items + 0x18) ? default : new Span<Sum>(items + 0x20, n);
    }

    /// <summary>Nimmt aus der Liste, was schon verglichen ist oder auf sein Feld warten muss.</summary>
    private static unsafe void Compare(MoonWorld __instance, Il2CppObjectBase __0, Il2CppSystem.Collections.Generic.List<Il2CppSystem.ValueTuple<int, int>> __1, out int __state)
    {
        __state = __1.Count; open.Clear();
        if (Behind(__instance) > TooLate) { *(int*)((byte*)IL2CPP.Il2CppObjectBaseToPtrNotNull(__0) + 0x18) = 0; return; }
        var sums = Sums(__0); var chunks = __instance.chunks; var now = Time.realtimeSinceStartup;
        int count = chunks.Count, field = -1, revision = 0, kept = 0; var absent = false; Agreement known = null; Pending wait = null;
        for (var i = 0; i < sums.Length; i++)
        {
            var s = sums[i];
            if (s.Field != field)
            {
                field = s.Field; known = null; wait = null; absent = false;
                if (field >= 0 && field < count)
                {
                    var c = chunks[field];
                    revision = c.progressRevision;
                    if (c.cleaning != null) open.Add(field);
                    else
                    {
                        absent = c.archived; // sonst gibt es dort nichts zu laden, und das Spiel vergleicht gleich
                        if (agreed.TryGetValue(field, out var a) && a.Revision == revision && now < a.Until) known = a;
                    }
                }
            }
            if (known != null && known.Sums.TryGetValue(s.Page, out var value) && value == s.Value) continue;
            if (absent)
            {
                if (wait == null)
                {
                    wait = pending.Find(p => p.From == asker && p.Field == field && p.Revision == revision);
                    if (wait == null) pending.Add(wait = new Pending { From = asker, Field = field, Revision = revision });
                    wait.Until = now + Patience;
                }
                wait.Sums.Add(s);
                continue;
            }
            sums[kept++] = s;
        }
        if (kept < sums.Length) *(int*)((byte*)IL2CPP.Il2CppObjectBaseToPtrNotNull(__0) + 0x18) = kept;
    }

    /// <summary>Merkt sich, was uebereinstimmte: alles in geladenen Feldern, was das Spiel danach nicht verschicken will. Dann kommt dran, was inzwischen geladen ist.</summary>
    private static void Compared(MoonWorld __instance, Il2CppObjectBase __0, Il2CppSystem.Collections.Generic.List<Il2CppSystem.ValueTuple<int, int>> __1, int __state)
    {
        var chunks = __instance.chunks;
        if (open.Count > 0)
        {
            different.Clear();
            for (int i = __state, n = __1.Count; i < n; i++) { var w = __1[i]; different.Add((long)w.Item1 << 32 | (uint)w.Item2); }
            var field = -1; Agreement into = null;
            foreach (var s in Sums(__0))
            {
                if (s.Field != field) { field = s.Field; into = open.Contains(field) ? Agreed(field, chunks[field].progressRevision) : null; }
                if (into == null) continue;
                if (different.Contains((long)s.Field << 32 | (uint)s.Page)) into.Sums.Remove(s.Page); else into.Sums[s.Page] = s.Value;
            }
        }
        if (Behind(__instance) > TooLate) return;
        var now = Time.realtimeSinceStartup; var left = AtOnce;
        for (var i = pending.Count - 1; i >= 0; i--)
        {
            var p = pending[i]; var c = chunks[p.Field];
            // Inzwischen gekehrt: die Summen gelten nicht mehr, die naechste Runde bringt neue.
            if (now >= p.Until || c.progressRevision != p.Revision) { pending.RemoveAt(i); continue; }
            if (p.From != asker || c.cleaning == null) continue;
            var into = Agreed(p.Field, p.Revision);
            while (p.Sums.Count > 0 && left > 0)
            {
                var s = p.Sums[^1]; p.Sums.RemoveAt(p.Sums.Count - 1); left--;
                if (!__instance.CompletedPage(c, s.Page) && __instance.OursDiffers(c, s.Page, s.Value)) { into.Sums.Remove(s.Page); __1.Add(new Il2CppSystem.ValueTuple<int, int>(p.Field, s.Page)); }
                else into.Sums[s.Page] = s.Value;
            }
            if (p.Sums.Count == 0) pending.RemoveAt(i);
        }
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
