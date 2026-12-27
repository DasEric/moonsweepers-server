using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using MoonCleaners;

namespace MoonDedicated;

/// <summary>
/// Besitzer einer mitgebrachten Welt: Im Spiel heisst die eigene Figur "local", so wie hier die des Servers. Beim ersten Laden werden Geld,
/// Werkzeuge, Inventar, Standort und Besitz auf seine Steam-Nummer umgeschrieben. Sie steht in owner.txt neben der Welt oder als world_owner
/// in den Einstellungen.
/// </summary>
internal static class Takeover
{
    private const string Solo = "local";
    private static string pending;

    internal static bool TrySteamId(string text, out ulong id) => ulong.TryParse(text.Trim(), out id) && id >= 76561197960265728;

    internal static void Install(Harmony h)
    {
        // Der eingelesene Stand kommt hier vorbei, bevor irgendetwas daraus in die Welt gesetzt wird.
        var restore = AccessTools.Method(typeof(MoonWorld), nameof(MoonWorld.RestoreInventorySteps));
        if (restore == null) Hooks.Missing.Add("MoonWorld.RestoreInventorySteps");
        else h.Patch(restore, prefix: new HarmonyMethod(typeof(Takeover), nameof(Opened)));
    }

    private static void Opened(MoonLooseDustSnapshot snapshot)
    {
        try
        {
            string file = Path.Combine(Worlds.Running, Worlds.OwnerFile), imported = Path.Combine(Worlds.Running, Worlds.Imported);
            if (pending != null || snapshot == null || !File.Exists(imported)) return;
            ulong id = 0;
            if (File.Exists(file) && !TrySteamId(File.ReadAllText(file), out id)) Plugin.L.LogError(Text.S($"{Worlds.OwnerFile}: keine gültige Steam-Nummer", $"{Worlds.OwnerFile}: not a valid Steam ID"));
            if (id == 0) id = Settings.WorldOwner;
            if (id == 0)
            {
                Plugin.L.LogWarning(Text.S("Wem gehörte diese Welt? Trage seine SteamID64 als world_owner ein und starte neu, dann bekommt er sein Geld und seine Werkzeuge zurück.",
                    "Who owned this world? Set their SteamID64 as world_owner and restart to give them back their money and tools."));
                return;
            }
            var to = MoonCrew.PlayerId(id);
            pending = imported;
            if (Texts(snapshot, to, null, 0) > 0)
            {
                // Er war in dieser Welt schon als Gast. Zwei Eintraege unter einem Namen kann das Spiel nicht laden.
                Plugin.L.LogInfo(Text.S($"{id} hat in dieser Welt schon eine Figur und behält sie", $"{id} already has a character in this world and keeps it"));
                return;
            }
            var n = Texts(snapshot, Solo, to, 0);
            Plugin.L.LogInfo(Text.S($"Der Besitz des bisherigen Hosts gehört jetzt {id} ({n} Einträge)", $"The previous host's belongings now belong to {id} ({n} entries)"));
        }
        catch (Exception e) { pending = null; Plugin.L.LogError("Takeover: " + e); }
    }

    /// <summary>Erst wenn die umgeschriebene Welt auf der Platte liegt, ist die Uebernahme erledigt.</summary>
    public static void Saved()
    {
        if (pending == null) return;
        File.Delete(pending);
        pending = null;
    }

    private sealed class Shape { public PropertyInfo[] Texts, Parts; public (PropertyInfo List, PropertyInfo Count, MethodInfo Item)[] Lists; }
    private static readonly Dictionary<Type, Shape> shapes = new();

    private static Shape Of(Type t)
    {
        if (shapes.TryGetValue(t, out var s)) return s;
        var all = t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0).ToArray();
        static bool Own(Type x) => x.IsClass && x.Namespace == nameof(MoonCleaners) && typeof(Il2CppObjectBase).IsAssignableFrom(x) && !typeof(Il2CppSystem.ValueType).IsAssignableFrom(x) && !typeof(UnityEngine.Object).IsAssignableFrom(x);
        return shapes[t] = new Shape
        {
            Texts = all.Where(p => p.PropertyType == typeof(string)).ToArray(),
            Parts = all.Where(p => Own(p.PropertyType)).ToArray(),
            Lists = all.Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(Il2CppSystem.Collections.Generic.List<>) && Own(p.PropertyType.GetGenericArguments()[0]))
                .Select(p => (p, p.PropertyType.GetProperty("Count"), p.PropertyType.GetMethod("get_Item"))).ToArray(),
        };
    }

    /// <summary>Zaehlt, wie oft ein Name im Spielstand steht, und ersetzt ihn, wenn ein neuer angegeben ist.</summary>
    private static int Texts(object o, string name, string to, int depth)
    {
        if (o == null || depth > 3) return 0;
        var shape = Of(o.GetType());
        var n = 0;
        foreach (var p in shape.Texts) if ((string)p.GetValue(o) == name) { if (to != null) p.SetValue(o, to); n++; }
        foreach (var p in shape.Parts) n += Texts(p.GetValue(o), name, to, depth + 1);
        foreach (var (list, count, item) in shape.Lists)
        {
            if (list.GetValue(o) is not { } l) continue;
            var c = (int)count.GetValue(l);
            for (var i = 0; i < c; i++) n += Texts(item.Invoke(l, new object[] { i }), name, to, depth + 1);
        }
        return n;
    }
}
