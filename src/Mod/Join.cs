using System;
using HarmonyLib;
using MoonCleaners;
using Steamworks;
using UnityEngine;

namespace MoonDedicated;

/// <summary>Beitritt eines Spielers: laeuft durch dieselben Schritte des Spiels wie bei einer Steam-Lobby.</summary>
internal static class Join
{
    private static string password = "";
    private static ulong attempt;
    /// <summary>Warum die Verbindung abgerissen ist; ersetzt die Meldung "Der Host ist gegangen".</summary>
    private static string lostText;
    private static float lostAt;

    /// <summary>Letzter Versuch, damit das Menue bei falschem Passwort gleich noch einmal fragen kann.</summary>
    public static ServerEntry Target { get; private set; }
    public static Action<ServerEntry> PasswordWanted;

    public static void Install(Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(MoonSteamLobby), nameof(MoonSteamLobby.Join)), prefix: new HarmonyMethod(typeof(Join), nameof(BeforeJoin)));
        h.Patch(AccessTools.Method(typeof(MoonSteamLobby), nameof(MoonSteamLobby.BeginNativeJoin)), prefix: new HarmonyMethod(typeof(Join), nameof(BeforeNativeJoin)));
        h.Patch(AccessTools.Method(typeof(MoonSteamLobby), nameof(MoonSteamLobby.EstimatePing)), prefix: new HarmonyMethod(typeof(Join), nameof(BeforePing)));
        h.Patch(AccessTools.Method(typeof(MoonSteamLobby), nameof(MoonSteamLobby.ReportError)), prefix: new HarmonyMethod(typeof(Join), nameof(BeforeReport)));
        h.Patch(AccessTools.Method(typeof(MoonCrewSession), nameof(MoonCrewSession.Notify)), prefix: new HarmonyMethod(typeof(Join), nameof(BeforeReport)));
        h.Patch(AccessTools.Method(typeof(MoonSteamLobby), nameof(MoonSteamLobby.InviteFriends)), prefix: new HarmonyMethod(typeof(Join), nameof(BeforeInvite)));
        h.Patch(AccessTools.Method(typeof(SteamFriends), nameof(SteamFriends.SetRichPresence)), prefix: new HarmonyMethod(typeof(Join), nameof(BeforePresence)));
    }

    public static void To(ServerEntry e, string pass) => MoonSteamLobby.Join(e.Id, pass ?? "");

    // Das Passwort gilt unserem Server, nicht der Passwortabfrage zwischen zwei Spielern.
    private static void BeforeJoin(ulong id, ref string password)
    {
        if (!Room.Ours(id)) return;
        // Ein Passwort, das in dieser Sitzung schon einmal gepasst hat, muss niemand noch einmal tippen.
        Join.password = string.IsNullOrEmpty(password) ? ServerList.ById(id)?.Password ?? "" : password;
        password = "";
    }

    private static bool BeforeNativeJoin(ulong room)
    {
        if (!Room.Ours(room)) { attempt = 0; return true; }
        Room.Client?.Dispose();
        Room.Client = null;
        attempt = room;
        lostText = null;
        MoonSteamLobby.nativeJoin = room;
        Target = ServerList.ById(room);
        if (Target == null) { Failed(room, Fault.Address, Refusal.Text, ""); return false; }
        Plugin.L.LogInfo($"Joining {Target.Address}");
        var net = new ClientNet(new ClientNet.Ticket
        {
            Host = Target.Host, Port = Target.Port, Password = password, Version = Application.version, Mod = Plugin.Version,
            Id = MoonSteam.SteamId, Name = MoonSteam.PersonaName, Secret = Settings.Secret(),
        });
        net.OnWelcome = r => { if (Room.Client == net) Welcome(room, r); };
        net.OnFail = (f, why, text) => { if (Room.Client == net) { Room.Client = null; Failed(room, f, why, text); } };
        net.OnLost = text => { if (Room.Client == net) Lost(text); };
        net.OnNews = (op, r) => { if (Room.Client == net) Room.News(op, r); };
        Room.Client = net;
        net.Start();
        return false;
    }

    private static void Welcome(ulong room, System.IO.BinaryReader r)
    {
        if (MoonSteamLobby.requestedRoom != room) { MoonSteamLobby.nativeJoin = 0; Room.Client.Dispose(); Room.Client = null; Next(); return; }
        Relay.Install(false);
        Room.Enter(r);
        if (Target != null) { Target.Password = password; ServerList.Joined(Target); }
        // Bis hierher galt die Nummer aus der Serverliste, ab jetzt die, die der Server selbst fuehrt.
        MoonSteamLobby.requestedRoom = MoonSteamLobby.nativeJoin = Room.Id;
        MoonSteamLobby.OnEntered(new LobbyEnter_t { m_ulSteamIDLobby = Room.Id, m_EChatRoomEnterResponse = 1 }, false);
        Plugin.L.LogInfo($"Welcomed by {Target?.Name}" + (MoonSteamLobby.lobby == Room.Id ? "" : ", but: " + MoonSteamLobby.Status));
    }

    private static void Failed(ulong room, Fault f, Refusal why, string text)
    {
        MoonSteamLobby.nativeJoin = 0;
        if (MoonSteamLobby.requestedRoom != room) { Next(); return; }
        var message = Explain(f, why, text);
        Plugin.L.LogInfo($"Joining failed: {f} {why} {text}");
        MoonSteamLobby.requestedRoom = 0;
        MoonSteamLobby.ResetLogin();
        MoonSteamLobby._Busy_k__BackingField = false;
        MoonSteamLobby.SetStatus(message, true);
        if (f == Fault.Refused && why == Refusal.Password && Target != null) { Target.NeedsPassword = true; Target.Password = ""; PasswordWanted?.Invoke(Target); }
    }

    /// <summary>Waehrend des Versuchs wurde schon etwas anderes angeklickt.</summary>
    private static void Next()
    {
        if (MoonSteamLobby.requestedRoom != 0) MoonSteamLobby.BeginNativeJoin(MoonSteamLobby.requestedRoom);
    }

    private static void Lost(string reason)
    {
        Plugin.L.LogWarning("Connection to the server ended: " + reason);
        lostText = reason switch
        {
            "!" + Leaving.Stopped => Text.T("The server was shut down."),
            "!" + Leaving.Kicked => Text.T("You were removed from the server."),
            "!" + Leaving.Banned => Text.T("You are banned from this server."),
            "!" + Leaving.Again => Text.T("You joined the server a second time from somewhere else."),
            _ => Text.T("The connection to the server was lost."),
        };
        lostAt = Time.realtimeSinceStartup;
        var inside = MoonSteamLobby.lobby == Room.Id && Room.Active;
        if (inside) MoonSteamLobby.Leave(); // ruft Left(); das Spiel kehrt daraufhin von selbst ins Menue zurueck
        else Left();
        MoonSteamLobby.SetStatus(lostText, true);
    }

    /// <summary>Lobby verlassen, freiwillig oder nicht.</summary>
    public static void Left()
    {
        if (Room.IsServer) return; // der Server schliesst seine Lobby nur beim Beenden
        Room.Client?.Dispose();
        Room.Client = null;
        Room.Clear();
    }

    private static bool BeforePing(CSteamID room, ref int __result)
    {
        if (!Room.Ours(room.m_SteamID)) return true;
        __result = ServerList.ById(room.m_SteamID)?.Ping ?? -1;
        return false;
    }

    private static void BeforeReport(ref string message)
    {
        if (lostText != null && Time.realtimeSinceStartup - lostAt < 30f && message == MoonLoc.T("The host left: their Moon goes with them.")) message = lostText;
    }

    private static bool BeforeInvite()
    {
        if (!Room.Active) return true;
        MoonSteamLobby.SetStatus(Text.T("You can't invite to a dedicated server through Steam. Share the server address instead."), false);
        return false;
    }

    /// <summary>Freunde sollen keinen "Beitreten"-Knopf sehen, der ohne diesen Mod ins Leere fuehrt; die Serveradresse bleibt privat.</summary>
    private static void BeforePresence(string pchKey, ref string pchValue)
    {
        if (Room.Active && pchKey is "connect" or "steam_player_group" or "steam_player_group_size") pchValue = "";
    }

    public static string Explain(Fault f, Refusal why, string text) => f switch
    {
        Fault.Address => Text.T("That server address doesn't exist."),
        Fault.Unreachable => Text.T("The server isn't responding. Is it running, and is its port open?"),
        Fault.NotAServer => Text.T("There is no Moon Sweepers server at that address."),
        Fault.Lost => Text.T("The connection to the server was lost."),
        _ => why switch
        {
            Refusal.Version => Text.T("The server runs game version {0}, you have {1}.", text, Application.version),
            Refusal.Mod => Text.T("The server uses version {0} of the mod, you have {1}. Both need the same one.", text == "" ? "?" : text, Plugin.Version),
            Refusal.Password => string.IsNullOrEmpty(password) ? Text.T("This server needs a password.") : Text.T("Wrong password."),
            Refusal.Full => Text.T("The server is full."),
            Refusal.Banned => Text.T("You are banned from this server."),
            Refusal.Identity => Text.T("The server knows you from another PC. Ask its owner to type \"forget {0}\" in the server console.", text),
            Refusal.Starting => Text.T("The server is still starting. Try again in a moment."),
            Refusal.TooMany => Text.T("Too many wrong passwords. Wait a minute."),
            _ => text,
        },
    };
}
