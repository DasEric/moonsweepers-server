using System;
using System.Linq;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MoonCleaners;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Listing = MoonCleaners.MoonSteamLobby.Listing;
using Chip = MoonCleaners.MoonSimpleKit.Chip;

namespace MoonDedicated;

/// <summary>
/// Dritter Reiter "Eigene Server" unter "Spiel beitreten": gespeicherte und im eigenen Netz gefundene Server, dazu Direktverbindung,
/// Hinzufuegen und Entfernen. Liste, Auswahl, Passwortabfrage und Ladebildschirm sind die des Spiels.
/// </summary>
internal static class Menu
{
    private const MoonMainMenu.ServerView Own = (MoonMainMenu.ServerView)2;
    private const MoonMainMenu.ServerFocus OwnTab = (MoonMainMenu.ServerFocus)8; // hinter den acht Bedienelementen des Spiels
    private const int Options = (int)MoonMainMenu.ServerFocus.Options;

    private static readonly Color White = new(0.96f, 0.95f, 0.91f), Grey = new(0.70f, 0.70f, 0.74f), Red = new(1f, 0.45f, 0.38f), Amber = new(1f, 0.72f, 0.30f);

    private static MoonMainMenu menu;
    private static Chip tab, direct, add, remove;
    private static Image indicator;
    private static GameObject searchBox;
    private static bool preferOwn, choseOther;
    private static Dialog dialog;

    // Hinweis auf eine neue Version des Mods: schmale Leiste zwischen Liste und Fusszeile, nur im eigenen Reiter.
    private static RectTransform notice;
    private static TMP_Text noticeText;
    private static Chip update;
    private static ScrollRect list;
    private static float listHeight;

    public static void Install(Harmony h)
    {
        void Pre(Type t, string n, string own) => h.Patch(Find(t, n), prefix: new HarmonyMethod(typeof(Menu), own));
        void Post(Type t, string n, string own) => h.Patch(Find(t, n), postfix: new HarmonyMethod(typeof(Menu), own));
        Post(typeof(MoonMainMenu), nameof(MoonMainMenu.BuildJoin), nameof(AfterBuild));
        Post(typeof(MoonMainMenu), nameof(MoonMainMenu.JoinGame), nameof(AfterOpen));
        Pre(typeof(MoonMainMenu), nameof(MoonMainMenu.SwitchServerView), nameof(BeforeSwitch));
        Post(typeof(MoonMainMenu), nameof(MoonMainMenu.OpenServerView), nameof(AfterView));
        Post(typeof(MoonMainMenu), nameof(MoonMainMenu.FitServerToolbar), nameof(AfterToolbar));
        Post(typeof(MoonMainMenu), nameof(MoonMainMenu.RefreshJoin), nameof(AfterRefresh));
        Post(typeof(MoonMainMenu), nameof(MoonMainMenu.PaintServerRow), nameof(AfterRow));
        Post(typeof(MoonMainMenu), nameof(MoonMainMenu.UpdateServerJoinButton), nameof(AfterJoinButton));
        Post(typeof(MoonMainMenu), nameof(MoonMainMenu.MarkServerBrowser), nameof(AfterMark));
        Pre(typeof(MoonMainMenu), nameof(MoonMainMenu.FocusServerSearch), nameof(BeforeSearchFocus));
        Pre(typeof(MoonMainMenu), nameof(MoonMainMenu.ToggleServerOptions), nameof(BeforeOptions));
        Pre(typeof(MoonMainMenu), nameof(MoonMainMenu.Update), nameof(BeforeUpdate));
        Pre(typeof(MoonMenuLobby), "get_Listings", nameof(BeforeListings));
        Pre(typeof(MoonMenuLobby), nameof(MoonMenuLobby.Search), nameof(BeforeSearch));
        Pre(typeof(MoonMenuLobby), nameof(MoonMenuLobby.JoinListing), nameof(BeforeJoinListing));
        ServerList.Changed += Changed;
        Updates.Changed += Notice;
        Join.PasswordWanted = AskPassword;
    }

    private static System.Reflection.MethodInfo Find(Type t, string n) => AccessTools.Method(t, n) ?? throw new MissingMethodException(t.Name, n);

    private static bool Showing => menu != null && menu.current == MoonMainMenu.Panel.Join && menu.serverView == Own;

    // ---- Aufbau ----

    private static void AfterBuild(MoonMainMenu __instance)
    {
        try { Build(__instance); }
        catch (Exception e) { menu = null; Plugin.L.LogError("Server list: " + e); }
    }

    private static void Build(MoonMainMenu m)
    {
        dialog = null;
        var old = m.serverControls;
        if (old.Length != 8) throw new InvalidOperationException("the join screen has changed");
        var more = new Il2CppReferenceArray<Chip>(9);
        for (var i = 0; i < 8; i++) more[i] = old[i];
        m.serverControls = more;

        tab = m.ServerControl(m.joinScreen, OwnTab, "Dedicated servers", Text.T("Dedicated servers"), 520f, 132f, 170f, 50f, 21f, (Action)(() => m.SwitchServerView(Own)), false);
        indicator = m.TabIndicator(tab);
        direct = m.kit.NewChip(m.joinScreen, Text.T("Direct connect"), 700f, 132f, 50f, 21f, (Action)(() => Open(true)), null, null, false);
        add = m.kit.NewChip(m.joinScreen, Text.T("Add server"), 930f, 132f, 50f, 21f, (Action)(() => Open(false)), null, null, false);
        remove = m.kit.NewChip(m.serverFooter, Text.T("Remove"), 790f, 0f, 54f, 21f, (Action)RemoveChosen, null, null, false);
        searchBox = m.joinScreen.Find("Search crews").gameObject;
        list = m.joinScreen.Find("Crew list").GetComponent<ScrollRect>();
        listHeight = list.GetComponent<RectTransform>().rect.height;
        notice = m.kit.Rect(m.joinScreen, "Mod update", 64f, 888f, 1086f, 70f);
        Fill(notice, MoonSimpleKit.Rounded(false), new Color(0.13f, 0.14f, 0.19f, 1f));
        Fill(notice, MoonSimpleKit.Rounded(true), new Color(1f, 0.48f, 0.18f, 0.9f));
        noticeText = m.kit.Text(notice, "", 22f, 0f, 740f, 70f, 23f, White, true, TextAlignmentOptions.MidlineLeft);
        update = m.kit.NewChip(notice, Text.T("Update & restart"), 800f, 11f, 48f, 21f, (Action)Updates.Install, null, null, true);
        notice.gameObject.SetActive(false);
        menu = m;
        Arrange();
        Notice();
    }

    private static void Notice()
    {
        if (menu == null || notice == null) return;
        var show = menu.serverView == Own && Updates.Now is (Updates.State.Available or Updates.State.Loading or Updates.State.Ready or Updates.State.Failed);
        if (notice.gameObject.activeSelf != show)
        {
            notice.gameObject.SetActive(show);
            var r = list.GetComponent<RectTransform>();
            r.sizeDelta = new Vector2(r.sizeDelta.x, show ? 888f - 14f - 197f : listHeight);
        }
        if (!show) return;
        var ready = Updates.Now is Updates.State.Available or Updates.State.Failed;
        noticeText.text = Updates.Now switch
        {
            Updates.State.Available => Text.T("Mod update {0} is available", Updates.Latest),
            Updates.State.Failed => Text.T("The update couldn't be downloaded. Check your internet connection."),
            _ => Text.T("Downloading update … {0} %", Updates.Percent),
        };
        noticeText.color = Updates.Now == Updates.State.Failed ? Red : White;
        noticeText.enableAutoSizing = true; noticeText.fontSizeMin = 14f; noticeText.fontSizeMax = 23f;
        Fit(update, 796f, 11f, 276f, 48f);
        update.enabled = update.button.interactable = ready;
        update.rect.gameObject.SetActive(ready);
    }

    private static float Right(Chip c) => c.rect.anchoredPosition.x + c.rect.rect.width;

    /// <summary>Feste Groesse: Solange der Bildschirm noch nicht sichtbar ist, kennt das Spiel die Breite der Beschriftung nicht.</summary>
    private static float Wish(Chip c)
    {
        c.text.enableAutoSizing = false;
        c.text.fontSize = c.size;
        return c.text.GetPreferredValues(c.text.text).x + 44f;
    }

    private static void Fit(Chip c, float x, float y, float width, float height)
    {
        MoonSimpleKit.Place(c.rect, x, y, width, height);
        MoonSimpleKit.Place(c.text.rectTransform, 10f, 0f, width - 20f, height);
        c.text.alignment = TextAlignmentOptions.Midline;
        c.text.enableAutoSizing = true;
        c.text.fontSizeMin = 14f;
        c.text.fontSizeMax = c.size;
    }

    /// <summary>Reiter immer zeigen; Suche und Filter weichen im eigenen Reiter den Knoepfen fuer die Serverliste.</summary>
    private static void Arrange()
    {
        if (menu == null || tab == null) return;
        var own = menu.serverView == Own;
        var tabs = menu.serverControls[(int)MoonMainMenu.ServerFocus.Public];
        MoonMainMenu.FitDirectoryTab(tab, Right(tabs) + 11f);
        MoonSimpleKit.Place(indicator.rectTransform, 13f, 47f, tab.rect.rect.width - 26f, 3f);
        var from = Right(tab) + 14f;

        searchBox.SetActive(!own);
        menu.optionsChip.rect.gameObject.SetActive(!own);
        direct.rect.gameObject.SetActive(own);
        add.rect.gameObject.SetActive(own);
        remove.rect.gameObject.SetActive(own);
        Notice();
        menu.serverControls[Options] = own ? add : menu.optionsChip;
        if (own)
        {
            // Rechtsbuendig, jeder so breit wie sein Text; wird es eng, schrumpfen beide gleich.
            float wide = Wish(direct), wider = Wish(add), room = 1150f - from - 12f, part = Mathf.Min(1f, room / (wide + wider));
            Fit(add, 1150f - wider * part, 132f, wider * part, 50f);
            Fit(direct, 1150f - (wide + wider) * part - 12f, 132f, wide * part, 50f);
            Fit(remove, 798f, 0f, 148f, 54f);
            var error = menu.serverError.rectTransform;
            var x = Right(menu.joinCrewChip) + 20f;
            MoonSimpleKit.Place(error, x, 0f, remove.rect.anchoredPosition.x - 16f - x, 54f);
            return;
        }
        // Das Suchfeld gibt so viel Platz ab, wie der dritte Reiter braucht.
        var box = searchBox.GetComponent<RectTransform>();
        var right = menu.optionsChip.rect.anchoredPosition.x - 12f;
        if (box.anchoredPosition.x < from) MoonSimpleKit.Place(box, from, 132f, right - from, 50f);
        var width = box.rect.width;
        var outline = box.Find("Search outline").Cast<RectTransform>();
        outline.sizeDelta = new Vector2(width + 40f, outline.sizeDelta.y);
        menu.serverSearch.textViewport.sizeDelta = new Vector2(width - 56f, 50f);
        MoonSimpleKit.Place(menu.serverError.rectTransform, Right(menu.joinCrewChip) + 20f, 0f, 1086f - 168f - Right(menu.joinCrewChip), 54f);
    }

    private static void AfterToolbar(MoonMainMenu __instance) { if (__instance == menu) Arrange(); }

    // ---- Reiter ----

    private static void AfterOpen(MoonMainMenu __instance)
    {
        if (__instance != menu) return;
        ServerList.Load();
        if (preferOwn || !choseOther && ServerList.All.Any(e => e.Saved)) __instance.SwitchServerView(Own);
    }

    private static void BeforeSwitch(MoonMainMenu.ServerView view) { preferOwn = view == Own; choseOther = !preferOwn; }

    private static void AfterView(MoonMainMenu __instance)
    {
        if (__instance == menu && Showing && __instance.serverFocus is MoonMainMenu.ServerFocus.Friends or MoonMainMenu.ServerFocus.Public) __instance.serverFocus = OwnTab;
    }

    private static void AfterMark(MoonMainMenu __instance)
    {
        if (__instance != menu) return;
        __instance.MarkDirectoryTab(OwnTab, Showing, indicator);
        if (!Showing) return;
        MoonSimpleKit.Mark(direct, direct.Over);
        MoonSimpleKit.Mark(remove, remove.Over);
        MoonSimpleKit.Mark(update, update.Over);
    }

    // Die Taste fuer die Suche oeffnet hier die Direktverbindung, Filter gibt es nicht.
    private static bool BeforeSearchFocus() { if (!Showing) return true; Open(true); return false; }
    private static bool BeforeOptions() => !Showing;

    // ---- Liste ----

    private static Listing ListingOf(ServerEntry e)
    {
        var i = e.Info;
        return new Listing
        {
            id = e.Id, hostId = 0, name = i?.Name ?? (e.Name != "" ? e.Name : e.Address), version = i?.Version ?? "", friendNames = "",
            mode = new Il2CppSystem.Nullable<MoonPlayMode>(), members = i?.Players ?? 0, capacity = 0, pingMs = i != null ? Math.Max(1, e.Ping) : -1,
            // Immer waehlbar, auch wenn der Server gerade aus ist: sonst liesse er sich nicht entfernen, und der Beitritt nennt den Grund genauer.
            friend = false, publicGame = true, compatible = true, onShift = true, requiresPassword = e.NeedsPassword && e.Password == "",
        };
    }

    private static bool BeforeListings(ref Il2CppSystem.Collections.Generic.IReadOnlyList<Listing> __result)
    {
        if (!Showing) return true;
        var list = new Il2CppSystem.Collections.Generic.List<Listing>();
        foreach (var e in ServerList.All.OrderByDescending(e => e.Saved).ThenByDescending(e => e.Online)) list.Add(ListingOf(e));
        __result = list.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<Listing>>();
        return false;
    }

    private static bool BeforeSearch()
    {
        if (!Showing) return true;
        ServerList.Refresh();
        Updates.Check();
        return false;
    }

    private static bool BeforeJoinListing(Listing listing, string password)
    {
        if (listing == null || !Room.Ours(listing.id)) return true;
        var e = ServerList.ById(listing.id);
        if (e != null) Join.To(e, password);
        return false;
    }

    private static void Changed()
    {
        if (!Showing) return;
        menu.serverResultsDirty = true;
        menu.RefreshJoin();
    }

    private static void AfterRefresh(MoonMainMenu __instance)
    {
        if (__instance != menu) return;
        if (!Showing) return;
        var error = menu.serverError;
        if (MoonMenuLobby.Busy && Join.Target != null)
        {
            error.gameObject.SetActive(true);
            error.text = Text.T("Connecting to {0} …", Join.Target.Name != "" ? Join.Target.Name : Join.Target.Address);
            error.color = Grey;
        }
        else if (error.gameObject.activeSelf) error.color = Red;
        if (menu.serverResults.Count == 0)
        {
            menu.serverEmpty.gameObject.SetActive(true);
            menu.serverEmpty.text = Text.T("No servers in your list yet. \"Add server\" saves an address,\nservers on your own network show up by themselves.");
        }
        var e = Chosen;
        remove.enabled = remove.button.interactable = e != null && e.Saved && !MoonMenuLobby.Busy;
        remove.rect.gameObject.SetActive(remove.enabled);
    }

    private static ServerEntry Chosen => menu == null ? null : ServerList.ById(menu.chosenServerId);

    private static void AfterRow(MoonMainMenu __instance, MoonMainMenu.ServerRow row)
    {
        if (__instance != menu || !Showing || row?.listing == null || ServerList.ById(row.listing.id) is not { } e) return;
        var i = e.Info;
        string state; Color color = Grey;
        if (i == null)
        {
            if (!e.Asked) state = Text.T("Checking …");
            else
            {
                color = Red;
                state = e.Fault switch
                {
                    Fault.Address => Text.T("Address not found"),
                    Fault.NotAServer => Text.T("Not a Moon Sweepers server"),
                    _ => Text.T("Offline"),
                };
            }
        }
        else if (e.Protocol != Wire.Protocol || i.Mod != Plugin.Version) { state = Text.T("Different mod version: {0}", i.Mod == "" ? "?" : i.Mod); color = Amber; }
        else if (i.Version != Application.version) { state = Text.T("Different game version: {0}", i.Version); color = Amber; }
        else if (!i.Running) { state = Text.T("Starting up"); color = Amber; }
        else if (i.Players >= i.Capacity) { state = Text.T("Full"); color = Amber; }
        else state = ModeName(i.Mode);
        var parts = new[] { state, e.Lan && !e.Saved ? Text.T("On your network") : null, e.Address, i?.Text };
        row.details.text = string.Join("  ·  ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        row.details.color = color;
        row.players.text = i == null ? "–" : $"{i.Players} / {i.Capacity}";
    }

    private static string ModeName(string mode) => Enum.TryParse<MoonPlayMode>(mode, true, out var m) ? MoonMainMenu.ModeName(m) : "";

    private static void AfterJoinButton(MoonMainMenu __instance)
    {
        if (__instance != menu || !Showing) return;
        menu.joinCrewChip.text.text = Text.T("Join");
    }

    private static void RemoveChosen()
    {
        var e = Chosen;
        if (e == null || !e.Saved || MoonMenuLobby.Busy) return;
        menu.chosenServerId = 0;
        ServerList.Remove(e);
    }

    private static void AskPassword(ServerEntry e)
    {
        if (!Showing || menu.WorldLaunchOpen) return;
        foreach (var l in menu.serverResults)
        {
            if (l.id != e.Id) continue;
            menu.chosenServerId = e.Id;
            l.requiresPassword = true;
            menu.RequestListingPassword(l);
            menu.secretHint.richText = true;
            menu.secretHint.text = "<color=" + MoonWorkshopKit.RedHex + ">" + MoonSteamLobby.Status + "</color>";
            menu.RefreshWorldLaunch();
            return;
        }
    }

    // ---- Adresse eingeben ----

    private static void Open(bool connect)
    {
        if (!Showing || MoonMenuLobby.Busy || dialog != null) return;
        dialog = new Dialog(menu, connect);
    }

    private static bool BeforeUpdate(MoonMainMenu __instance)
    {
        if (dialog == null || __instance != menu) return true;
        if (!Showing) { dialog.Close(); dialog = null; return true; }
        if (dialog.Tick()) dialog = null;
        return false; // Tasten gehoeren solange dem Eingabefeld
    }

    private sealed class Dialog
    {
        private const float W = 640f, H = 452f, Pad = 30f, Body = W - 2f * Pad;
        private readonly bool connect;
        private readonly Image layer;
        private readonly TMP_InputField address, password;
        private readonly GameObject addressRing, passwordRing;
        private readonly TMP_Text error;
        private readonly Button yes, no;
        private TMP_InputField active;
        private bool accept, cancel;
        private readonly int openedAt = Time.frameCount;

        /// <summary>Gebaut aus denselben Teilen wie die Passwortabfrage des Spiels.</summary>
        public Dialog(MoonMainMenu m, bool connect)
        {
            this.connect = connect;
            layer = m.kit.Wash("Server address", new Color(0f, 0f, 0f, 0.85f));
            layer.raycastTarget = true;
            var shop = new MoonWorkshopKit { play = m.kit.play };
            var card = shop.Plate(layer.rectTransform, "Address card", 0f, 0f, W, H, true, true);
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 0.5f);
            card.anchoredPosition = Vector2.zero;
            Shrink(shop.Head(card, Text.T(connect ? "Direct connect" : "Add server"), Pad, 30f, Body, 48f, 34f, new Il2CppSystem.Nullable<Color>(MoonWorkshopKit.Cream), TextAlignmentOptions.MidlineLeft));
            (address, addressRing) = Field(m, shop, card, 88f, Text.T("Address of the server. Add the port only if it isn't {0}.", Wire.DefaultPort), Text.T("e.g. 192.168.1.20 or my-server.com:27420"));
            address.contentType = TMP_InputField.ContentType.Standard;
            address.characterLimit = 120;
            (password, passwordRing) = Field(m, shop, card, 196f, Text.T("Password (optional)"), "");
            password.characterLimit = 64;
            error = shop.Text(card, "", Pad, 298f, Body, 50f, 19f, MoonWorkshopKit.Red, shop.text, TextAlignmentOptions.MidlineLeft);
            error.textWrappingMode = TextWrappingModes.Normal;
            Shrink(error);
            no = shop.Button(card, MoonLoc.T("CANCEL"), "", Pad, 356f, 210f, 66f, (Action)(() => cancel = true), false);
            yes = shop.Button(card, Text.T(connect ? "Connect" : "Add"), "", Pad + 226f, 356f, Body - 226f, 66f, (Action)(() => accept = true), true);
            layer.rectTransform.SetAsLastSibling();
            address.ActivateInputField();
            active = address;
        }

        private static void Shrink(TMP_Text t) { t.enableAutoSizing = true; t.fontSizeMin = 12f; t.fontSizeMax = t.fontSize; }

        private static (TMP_InputField, GameObject) Field(MoonMainMenu m, MoonWorkshopKit shop, RectTransform card, float y, string title, string hint)
        {
            var box = shop.Rect(card, "Field", Pad, y, Body, 96f);
            Shrink(shop.Head(box, title, 0f, 0f, Body, 30f, 21f, new Il2CppSystem.Nullable<Color>(MoonWorkshopKit.Cream), TextAlignmentOptions.MidlineLeft));
            // Das Spiel merkt sich dabei den Rahmen fuer seine eigene Passworteingabe, deshalb danach wieder den alten einsetzen.
            var own = m.secretRim;
            var input = m.BuildSessionPassword(box, shop);
            var ring = m.secretRim.gameObject;
            m.secretRim = own;
            var place = input.placeholder.Cast<TMP_Text>();
            place.text = hint;
            Shrink(place);
            input.gameObject.SetActive(true);
            return (input, ring);
        }

        internal string Value { get => address.text; set => address.text = value; }
        internal string Secret { get => password.text; set => password.text = value; }

        /// <returns>wahr, wenn das Fenster zu ist</returns>
        public bool Tick()
        {
            if (address.isFocused) active = address; else if (password.isFocused) active = password;
            addressRing.SetActive(active == address);
            passwordRing.SetActive(active == password);
            var keys = Keyboard.current;
            if (keys != null && Time.frameCount > openedAt)
            {
                accept |= keys.enterKey.wasPressedThisFrame || keys.numpadEnterKey.wasPressedThisFrame;
                cancel |= keys.escapeKey.wasPressedThisFrame;
                if (keys.tabKey.wasPressedThisFrame) Focus(active == address ? password : address);
            }
            if (!active.isFocused && !accept && !cancel && Mouse.current?.leftButton.isPressed != true) active.ActivateInputField();
            if (cancel) { Close(); return true; }
            if (!accept) return false;
            accept = false;
            if (!Wire.TryAddress(address.text, out var host, out var port))
            {
                error.text = string.IsNullOrWhiteSpace(address.text) ? Text.T("Please enter an address.") : Text.T("That isn't a valid address. Try 192.168.1.20 or my-server.com:27420");
                Focus(address);
                return false;
            }
            var secret = password.text;
            Close();
            if (connect) Connect(host, port, secret);
            else menu.chosenServerId = ServerList.Add(host, port, secret).Id;
            Changed();
            return true;
        }

        private void Focus(TMP_InputField f)
        {
            if (active != null && active != f) active.DeactivateInputField(false);
            (active = f).ActivateInputField();
        }

        public void Close()
        {
            if (address != null) address.DeactivateInputField(false);
            if (password != null) password.DeactivateInputField(false);
            if (layer != null) UnityEngine.Object.Destroy(layer.gameObject);
        }

        private static void Connect(string host, int port, string secret)
        {
            var e = ServerList.Get(host, port);
            menu.chosenServerId = e.Id;
            Join.To(e, secret);
        }
    }

    private static Image Fill(RectTransform parent, Sprite sprite, Color color)
    {
        var i = MoonSimpleKit.Sprite9(parent, "Plate", sprite, color);
        var r = i.rectTransform;
        r.anchorMin = Vector2.zero; r.anchorMax = Vector2.one;
        r.offsetMin = r.offsetMax = Vector2.zero;
        return i;
    }

    /// <summary>Nur fuer Tests: Fenster von aussen bedienen.</summary>
    internal static string Typed { get => dialog?.Value; set { if (dialog != null) dialog.Value = value; } }
    internal static string TypedSecret { get => dialog?.Secret; set { if (dialog != null) dialog.Secret = value; } }
}
