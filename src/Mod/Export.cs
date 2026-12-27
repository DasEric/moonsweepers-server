using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using HarmonyLib;
using MoonCleaners;
using UnityEngine;
using Chip = MoonCleaners.MoonSimpleKit.Chip;

namespace MoonDedicated;

/// <summary>Knopf in der Weltenliste: packt die gewaehlte Welt samt Steam-Nummer des Besitzers in eine Zip-Datei fuer den Server.</summary>
internal static class Export
{
    private static MoonMainMenu menu;
    private static Chip chip;
    private static Task<string> packing;

    public static void Install(Harmony h)
    {
        void Post(string n, string own) => h.Patch(AccessTools.Method(typeof(MoonMainMenu), n) ?? throw new MissingMethodException(nameof(MoonMainMenu), n), postfix: new HarmonyMethod(typeof(Export), own));
        Post(nameof(MoonMainMenu.BuildWorldBrowser), nameof(AfterBuild));
        Post(nameof(MoonMainMenu.RefreshWorldActions), nameof(AfterRefresh));
        Post(nameof(MoonMainMenu.FitBrowserButtons), nameof(Place));
        Post(nameof(MoonMainMenu.MarkBrowser), nameof(AfterMark));
    }

    // Beides ersetzt der Testaufbau, damit er nichts in die Dokumente legt und kein Fenster oeffnet.
    internal static string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Moon Sweepers Export");
    internal static Action<string> Show = file => Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true });

    private static void AfterBuild(MoonMainMenu __instance)
    {
        menu = null;
        try
        {
            var next = __instance.deleteWorld;
            chip = __instance.kit.NewChip(next.rect.parent, Text.T("Export for server"), 0f, next.rect.anchoredPosition.y, next.height, next.size, (Action)Start, null, null, false);
            menu = __instance;
            Place();
        }
        catch (Exception e) { Plugin.L.LogError("Export: " + e); }
    }

    private static bool Exportable => menu != null && menu.selectedWorldMode != MoonPlayMode.Legacy && menu.worldIndex >= 0 && menu.worlds != null && menu.worldIndex < menu.worlds.Length;

    private static void AfterRefresh(MoonMainMenu __instance)
    {
        if (__instance != menu || chip == null) return;
        var show = Exportable && menu.deleteWorld.rect.gameObject.activeSelf;
        chip.rect.gameObject.SetActive(show);
        chip.enabled = chip.button.interactable = show && packing == null && !menu.starting;
        if (show) Place();
    }

    private static void AfterMark(MoonMainMenu __instance) { if (__instance == menu && chip?.rect != null && chip.rect.gameObject.activeSelf) MoonSimpleKit.Mark(chip, chip.Over); }

    /// <summary>Hinter den letzten sichtbaren Knopf der Fusszeile, so breit wie der Text; ist es eng, wird der Text kleiner.</summary>
    private static void Place()
    {
        if (menu == null || chip == null || chip.rect == null || !chip.rect.gameObject.activeSelf) return;
        var last = menu.deleteWorld.rect;
        float x = last.anchoredPosition.x + last.rect.width + 15f, room = menu.browserBack.rect.anchoredPosition.x - 15f - x;
        var size = menu.deleteWorld.text.fontSize;
        chip.text.enableAutoSizing = false;
        chip.text.fontSize = size;
        var width = Mathf.Min(room, chip.text.GetPreferredValues(chip.text.text).x + 42f);
        MoonSimpleKit.Place(chip.rect, x, 0f, width, last.rect.height);
        MoonSimpleKit.Place(chip.text.rectTransform, 10f, 0f, width - 20f, last.rect.height);
        chip.text.alignment = TMPro.TextAlignmentOptions.Midline;
        chip.text.enableAutoSizing = true;
        chip.text.fontSizeMin = 13f;
        chip.text.fontSizeMax = size;
    }

    private static void Start()
    {
        if (packing != null || !Exportable) return;
        var w = menu.worlds[menu.worldIndex];
        MoonSaveSlots.Mode = w.mode; // danach richtet sich der Ordner
        string slot = MoonSaveSlots.SlotFolder(w.id), owner = MoonSteam.SteamId.ToString(), zip = Path.Combine(Folder, Worlds.FileName(w.displayName) + ".zip");
        packing = Task.Run(() => { Worlds.Pack(slot, zip, owner); return zip; });
        menu.RefreshWorldActions();
    }

    public static void Pump()
    {
        if (packing is not { IsCompleted: true }) return;
        var t = packing;
        packing = null;
        var ok = !t.IsFaulted;
        if (ok) try { Show(t.Result); } catch { }
        else Plugin.L.LogError("Export: " + t.Exception);
        if (menu == null) return;
        menu.RefreshWorldActions();
        menu.WorldNotice(ok ? Text.T("World exported. Put this file into the server's \"import\" folder: {0}", t.Result) : Text.T("The world couldn't be exported: {0}", t.Exception?.InnerException?.Message), !ok);
    }
}
