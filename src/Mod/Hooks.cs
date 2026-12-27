using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MoonCleaners;
using Steamworks;

namespace MoonDedicated;

/// <summary>
/// Verbindungsstellen zum Spiel. Fragt das Spiel Steam nach einer unserer Lobbys oder will es einem unserer Mitspieler
/// etwas schicken, antwortet <see cref="Room"/>. In allen anderen Faellen laeuft der urspruengliche Weg ueber Steam unveraendert.
/// </summary>
internal static unsafe class Hooks
{
    private static Harmony harmony;
    public static readonly List<string> Missing = new();

    private static void Pre(Type type, string name, string mine, params Type[] args) => Add(type, name, mine, true, args);
    private static void Post(Type type, string name, string mine, params Type[] args) => Add(type, name, mine, false, args);

    private static void Add(Type type, string name, string mine, bool before, Type[] args)
    {
        try
        {
            var target = AccessTools.Method(type, name, args.Length > 0 ? args : null) ?? throw new MissingMethodException(type.Name, name);
            var own = new HarmonyMethod(AccessTools.Method(typeof(Hooks), mine) ?? throw new MissingMethodException(mine));
            harmony.Patch(target, before ? own : null, before ? null : own);
        }
        catch (Exception e)
        {
            Missing.Add(type.Name + "." + name);
            Plugin.L.LogError($"{type.Name}.{name}: {e.Message}");
        }
    }

    /// <summary>Fuer Server und Spieler.</summary>
    public static void Common(Harmony h)
    {
        harmony = h;
        var mm = typeof(SteamMatchmaking);
        Pre(mm, nameof(SteamMatchmaking.GetLobbyData), nameof(GetLobbyData));
        Pre(mm, nameof(SteamMatchmaking.SetLobbyData), nameof(SetLobbyData));
        Pre(mm, nameof(SteamMatchmaking.GetLobbyMemberData), nameof(GetLobbyMemberData));
        Pre(mm, nameof(SteamMatchmaking.SetLobbyMemberData), nameof(SetLobbyMemberData));
        Pre(mm, nameof(SteamMatchmaking.GetNumLobbyMembers), nameof(GetNumLobbyMembers));
        Pre(mm, nameof(SteamMatchmaking.GetLobbyMemberByIndex), nameof(GetLobbyMemberByIndex));
        Pre(mm, nameof(SteamMatchmaking.GetLobbyOwner), nameof(GetLobbyOwner));
        Pre(mm, nameof(SteamMatchmaking.GetLobbyMemberLimit), nameof(GetLobbyMemberLimit));
        Pre(mm, nameof(SteamMatchmaking.LeaveLobby), nameof(LeaveLobby));
        Pre(mm, nameof(SteamMatchmaking.RequestLobbyData), nameof(AlwaysYes));
        Pre(mm, nameof(SteamMatchmaking.SetLobbyType), nameof(AlwaysYes));
        Pre(typeof(SteamFriends), nameof(SteamFriends.GetFriendPersonaName), nameof(PersonaName));
        Pre(typeof(SteamNetworkingMessages), nameof(SteamNetworkingMessages.ReceiveMessagesOnChannel), nameof(Receive));
        Pre(typeof(SteamNetworkingMessage_t), nameof(SteamNetworkingMessage_t.Release), nameof(Release), typeof(IntPtr));
        Pre(typeof(MoonCrewSession), nameof(MoonCrewSession.SendBytes), nameof(SendBytes));
        Pre(typeof(MoonCrewSession), nameof(MoonCrewSession.PingOf), nameof(PingOf));
        Pre(typeof(MoonCrewSession), nameof(MoonCrewSession.PendingReliable), nameof(PendingReliable));
        Pre(typeof(MoonSteamLobby), nameof(MoonSteamLobby.CloseSession), nameof(CloseSession));
    }

    /// <summary>Der Server laeuft ohne Steam; was dort noch nach Steam fragt, bekommt eine leere Antwort.</summary>
    public static void WithoutSteam(Harmony h)
    {
        harmony = h;
        foreach (var n in new[] { nameof(MoonSteam.StartSteam), nameof(MoonSteam.Update), nameof(MoonSteam.OnDestroy) }) Pre(typeof(MoonSteam), n, nameof(Skip));
        foreach (var n in new[] { nameof(MoonAchievements.Flush), nameof(MoonAchievements.SyncWithSteam), nameof(MoonAchievements.ResetSteam) }) Pre(typeof(MoonAchievements), n, nameof(Skip));
        Pre(typeof(SteamApps), nameof(SteamApps.GetCurrentGameLanguage), nameof(English));
        foreach (var n in new[] { nameof(SteamFriends.SetRichPresence), nameof(SteamFriends.RequestUserInformation), nameof(SteamFriends.GetFriendRelationship), nameof(SteamFriends.GetMediumFriendAvatar) })
            Pre(typeof(SteamFriends), n, nameof(Skip));
        Pre(typeof(SteamUtils), nameof(SteamUtils.IsSteamRunningOnSteamDeck), nameof(Skip));
    }

    public static bool Skip() => false;
    public static bool English(ref string __result) { __result = "english"; return false; }

    // ---- Lobby ----

    public static bool GetLobbyData(CSteamID steamIDLobby, string pchKey, ref string __result)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        __result = Room.Current(steamIDLobby.m_SteamID) && Room.Data.TryGetValue(pchKey, out var v) ? v : "";
        return false;
    }

    public static bool SetLobbyData(CSteamID steamIDLobby, string pchKey, string pchValue, ref bool __result)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        __result = Room.Current(steamIDLobby.m_SteamID) && Room.SetData(pchKey, pchValue);
        return false;
    }

    public static bool GetLobbyMemberData(CSteamID steamIDLobby, CSteamID steamIDUser, string pchKey, ref string __result)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        __result = Room.Current(steamIDLobby.m_SteamID) && Room.Find(steamIDUser.m_SteamID) is { } m && m.Data.TryGetValue(pchKey, out var v) ? v : "";
        return false;
    }

    public static bool SetLobbyMemberData(CSteamID steamIDLobby, string pchKey, string pchValue)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        if (Room.Current(steamIDLobby.m_SteamID)) Room.SetMyData(pchKey, pchValue);
        return false;
    }

    public static bool GetNumLobbyMembers(CSteamID steamIDLobby, ref int __result)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        __result = Room.Current(steamIDLobby.m_SteamID) ? Room.Members.Count : 0;
        return false;
    }

    public static bool GetLobbyMemberByIndex(CSteamID steamIDLobby, int iMember, ref CSteamID __result)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        __result = new CSteamID { m_SteamID = Room.Current(steamIDLobby.m_SteamID) && iMember >= 0 && iMember < Room.Members.Count ? Room.Members[iMember].Id : 0 };
        return false;
    }

    public static bool GetLobbyOwner(CSteamID steamIDLobby, ref CSteamID __result)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        __result = new CSteamID { m_SteamID = Room.Current(steamIDLobby.m_SteamID) ? Room.Owner : 0 };
        return false;
    }

    public static bool GetLobbyMemberLimit(CSteamID steamIDLobby, ref int __result)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        __result = Room.Current(steamIDLobby.m_SteamID) ? Room.Limit : 0;
        return false;
    }

    public static bool LeaveLobby(CSteamID steamIDLobby)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        if (Room.Current(steamIDLobby.m_SteamID)) Join.Left();
        return false;
    }

    public static bool AlwaysYes(CSteamID steamIDLobby, ref bool __result)
    {
        if (!Room.Ours(steamIDLobby.m_SteamID)) return true;
        __result = true;
        return false;
    }

    public static bool PersonaName(CSteamID steamIDFriend, ref string __result)
    {
        if (Room.Active && Room.Find(steamIDFriend.m_SteamID) is { } m) { __result = m.Name; return false; }
        if (!Room.IsServer) return true;
        __result = "";
        return false;
    }

    // ---- Nachrichten ----

    public static bool SendBytes(ulong to, Il2CppStructArray<byte> data, int length, int channel, bool reliable, ref bool __result)
    {
        if (!Room.Active) return !Room.IsServer;
        __result = false;
        if (data == null || length <= 0 || length > data.Length || !MoonSteamLobby.CanExchangeWith(to)) return false;
        MoonSteamLobby.NoteSession(to);
        var bytes = new ReadOnlySpan<byte>((byte*)data.Pointer + 4 * IntPtr.Size, length);
        __result = Room.IsServer ? Room.Server.Send(to, (byte)channel, bytes, reliable) : Room.Client != null && Room.Client.Send(to, (byte)channel, bytes, reliable);
        return false;
    }

    public static bool PingOf(ulong to, ref int __result)
    {
        if (!Room.Active) return !Room.IsServer;
        __result = Room.IsServer ? Room.Server.Find(to)?.Link.Rtt ?? -1 : Room.Client == null ? -1 : to == Room.Owner ? Room.Client.Rtt : Room.Client.PingOf(to);
        return false;
    }

    public static bool PendingReliable(ulong to, ref int __result)
    {
        if (!Room.Active) return !Room.IsServer;
        __result = Room.IsServer ? Room.Server.Find(to)?.Link.Pending ?? 0 : Room.Client?.Pending ?? 0;
        return false;
    }

    public static bool CloseSession(ulong id)
    {
        if (!Room.Active && !Room.IsServer) return true;
        MoonCrewSession.Invalidate(id, true);
        MoonSteamLobby.sessions.Remove(id);
        return false;
    }

    // Das Spiel liest ankommende Nachrichten aus dem Speicher, den Steam dafuer bereitstellt (SteamNetworkingMessage_t).
    // Unsere sehen genauso aus: vorne der Kopf, dahinter der Inhalt. Freigegeben werden sie in Release.
    private const int HeadSize = 216;
    private static readonly HashSet<IntPtr> lent = new();

    public static bool Receive(int nLocalChannel, Il2CppStructArray<IntPtr> ppOutMessages, int nMaxMessages, ref int __result)
    {
        if (!Room.Active) { __result = 0; return !Room.IsServer; }
        var n = 0;
        for (var most = Math.Min(nMaxMessages, ppOutMessages.Length); n < most; n++)
        {
            if (!Take(nLocalChannel, out var mail)) break;
            var p = (byte*)Marshal.AllocHGlobal(HeadSize + mail.Length);
            new Span<byte>(p, HeadSize).Clear();
            mail.Data.AsSpan(mail.At, mail.Length).CopyTo(new Span<byte>(p + HeadSize, mail.Length));
            *(IntPtr*)p = (IntPtr)(p + HeadSize);   // m_pData
            *(int*)(p + 8) = mail.Length;            // m_cbSize
            *(int*)(p + 16) = 16;                    // m_identityPeer: Art SteamID,
            *(int*)(p + 20) = 8;                     //   8 Byte lang,
            *(ulong*)(p + 24) = mail.From;           //   Absender
            *(int*)(p + 192) = nLocalChannel;        // m_nChannel
            lent.Add((IntPtr)p);
            ppOutMessages[n] = (IntPtr)p;
        }
        __result = n;
        return false;
    }

    private static bool Take(int channel, out Mail mail)
    {
        if (Room.IsServer) return Room.Server.TryTake(channel, out mail);
        if (Room.Client is { } c) return c.TryTake(channel, out mail);
        mail = default;
        return false;
    }

    public static bool Release(IntPtr pointer)
    {
        if (!lent.Remove(pointer)) return !Room.IsServer;
        Marshal.FreeHGlobal(pointer);
        return false;
    }
}
