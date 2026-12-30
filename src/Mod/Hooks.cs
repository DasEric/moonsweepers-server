using System;
using System.Collections.Generic;
using System.Linq;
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
        Pre(typeof(SteamUser), nameof(SteamUser.GetSteamID), nameof(MyId));
        var nm = typeof(SteamNetworkingMessages);
        Pre(nm, nameof(SteamNetworkingMessages.SendMessageToUser), nameof(SendMessageToUser));
        foreach (var n in new[] { nameof(SteamNetworkingMessages.AcceptSessionWithUser), nameof(SteamNetworkingMessages.CloseSessionWithUser), nameof(SteamNetworkingMessages.CloseChannelWithUser) }) Pre(nm, n, nameof(SessionYes));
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
        __result = Relay.Send(to, channel, bytes, reliable) == 1;
        return false;
    }

    public static bool PingOf(ulong to, ref int __result)
    {
        if (!Room.Active) return !Room.IsServer;
        __result = Relay.PingOf(to, out _);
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

    public static bool Receive(int nLocalChannel, Il2CppStructArray<IntPtr> ppOutMessages, int nMaxMessages, ref int __result)
    {
        __result = 0;
        if (!Room.Active) return !Room.IsServer;
        __result = Relay.Take(nLocalChannel, (IntPtr*)((byte*)ppOutMessages.Pointer + 4 * IntPtr.Size), Math.Min(nMaxMessages, ppOutMessages.Length));
        return false;
    }

    public static bool Release(IntPtr pointer) => !Relay.Release(pointer) && !Room.IsServer;

    // Auf dem Server lehnt Steamworks.NET diese Aufrufe ohne Steam schon selbst ab. Beim Spieler laufen sie durch bis zu Relay.

    public static bool SendMessageToUser(ref SteamNetworkingIdentity identityRemote, IntPtr pubData, uint cubData, int nSendFlags, int nRemoteChannel, ref EResult __result)
    {
        fixed (SteamNetworkingIdentity* who = &identityRemote)
            __result = (EResult)Relay.Send(*(ulong*)((byte*)who + 8), nRemoteChannel, new ReadOnlySpan<byte>((void*)pubData, (int)Math.Min(cubData, Relay.MaxMessage + 1)), (nSendFlags & 8) != 0);
        return false;
    }

    public static bool MyId(ref CSteamID __result) { __result = new CSteamID { m_SteamID = MoonSteam.SteamId }; return false; }

    public static bool SessionYes(ref bool __result) { __result = true; return false; }
}
