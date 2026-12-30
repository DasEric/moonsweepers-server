using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MoonCleaners;
using Steamworks;
using UnityEngine;

namespace MoonDedicated;

/// <summary>
/// Die Lobby eines eigenstaendigen Servers. Das Spiel fuehrt seine Mitspielerliste, Berechtigungen und den Beitritt ueber eine
/// Steam-Lobby; hier steht dieselbe Lobby ein zweites Mal ohne Steam, gefuehrt vom Server und an alle Spieler verteilt.
/// Alles in dieser Klasse laeuft im Spielfaden.
/// </summary>
internal static class Room
{
    /// <summary>Kennung unserer Lobbys in den oberen 16 Bit. Steam vergibt solche Nummern nicht (dort 0x0186...).</summary>
    public const ulong Mark = 0x4D53;
    /// <summary>Laenge eines Eintrags. Andere Mods hinterlegen hier Inhaltslisten, Moon Sweepers Expansion zum Beispiel ueber 10000 Zeichen.</summary>
    public const int MaxValue = 32768;

    internal sealed class Member { public ulong Id; public string Name; public readonly Dictionary<string, string> Data = new(); }

    public static bool Active { get; private set; }
    public static bool IsServer => Server != null;
    public static ulong Id { get; private set; }
    public static ulong Owner { get; private set; }
    public static int Limit { get; private set; }
    public static readonly Dictionary<string, string> Data = new();
    public static readonly List<Member> Members = new();
    public static ServerNet Server;
    public static ClientNet Client;

    /// <summary>Server: jemand ist gegangen.</summary>
    public static Action Left;

    private static bool lobbyChanged, membersChanged;

    public static bool Ours(ulong id) => id >> 48 == Mark;
    public static bool Current(ulong id) => Active && id == Id;
    public static ulong MakeId(ulong low) => Mark << 48 | low & 0xFFFFFFFFFFFFul;
    public static Member Find(ulong id) { foreach (var m in Members) if (m.Id == id) return m; return null; }

    // ---- Gemeinsames ----

    public static void Open(ulong id, ulong owner, int limit)
    {
        Clear();
        Active = true; Id = id; Owner = owner; Limit = limit;
    }

    public static void Clear()
    {
        Active = false; Id = Owner = 0; Limit = 0;
        Data.Clear(); Members.Clear();
        lobbyChanged = membersChanged = false;
    }

    public static bool SetData(string key, string value)
    {
        value ??= "";
        if (Data.TryGetValue(key, out var old) && old == value) return true;
        if (!IsServer) return true; // nur der Server fuehrt die Lobby
        Data[key] = value;
        lobbyChanged = true;
        Server.Broadcast(Wire.Pack(Op.LobbyData, w => { w.Write(key); w.Write(value); }));
        return true;
    }

    public static void SetMyData(string key, string value)
    {
        var me = Find(MoonSteam.SteamId);
        value ??= "";
        if (me == null || me.Data.TryGetValue(key, out var old) && old == value) return;
        me.Data[key] = value;
        membersChanged = true;
        if (IsServer) Server.Broadcast(MemberDataFrame(me.Id, key, value)); else Client?.SendMemberData(key, value);
    }

    private static byte[] MemberDataFrame(ulong id, string key, string value) => Wire.Pack(Op.MemberData, w => { w.Write(id); w.Write(key); w.Write(value); });

    /// <summary>Einmal je Bild: Netzwerkereignisse uebernehmen und dem Spiel melden, was sich geaendert hat.</summary>
    public static void Pump()
    {
        var queue = Server?.Main ?? Client?.Main;
        for (var i = 0; i < 500 && queue != null && queue.TryDequeue(out var a); i++)
        {
            try { a(); } catch (Exception e) { Plugin.L.LogError("Netzwerkereignis: " + e); }
            queue = Server?.Main ?? Client?.Main;
        }
        // Aenderungen koennen weitere ausloesen (der Server traegt zum Beispiel neue Mitglieder als zugelassen ein).
        for (var i = 0; i < 4 && Active && (lobbyChanged || membersChanged) && MoonSteamLobby.lobby == Id; i++)
        {
            var all = lobbyChanged;
            lobbyChanged = membersChanged = false;
            if (all) MoonSteamLobby.RefreshLobby(); else MoonSteamLobby.RefreshMembers();
        }
    }

    // ---- Server ----

    public static void Host(ServerNet net, ulong room, ulong owner, string name, int limit)
    {
        Server = net;
        Open(room, owner, limit);
        Members.Add(new Member { Id = owner, Name = name });
        net.OnLogin = Login;
        net.OnGone = Gone;
        net.OnMemberData = (peer, key, value) =>
        {
            var m = Find(peer.Id);
            if (m == null || value.Length > MaxValue || m.Data.Count > 64 && !m.Data.ContainsKey(key)) return;
            m.Data[key] = value;
            membersChanged = true;
            net.Broadcast(MemberDataFrame(peer.Id, key, value), peer.Id);
        };
    }

    private static void Login(Peer peer, byte[] key)
    {
        var known = Players.Check(peer.Id, key, peer.Name, out var isNew);
        if (!known && Server.HasPassword)
        {
            // Neuer PC oder neu installiert: Wer das Passwort kennt, gehoert dazu.
            Players.Add(peer.Id, key);
            known = true;
            Plugin.L.LogInfo(Text.S($"{peer.Name} ({peer.Id}) kommt von einem anderen PC", $"{peer.Name} ({peer.Id}) is joining from another PC"));
        }
        if (!known)
        {
            Plugin.L.LogWarning(Text.S($"{peer.Name} ({peer.Id}) abgewiesen: anderer PC oder neu installiert. Freigeben mit: vergessen {peer.Id}", $"{peer.Name} ({peer.Id}) refused: different PC or reinstalled. Allow with: forget {peer.Id}"));
            Server.Refuse(peer, Refusal.Identity, peer.Id.ToString());
            return;
        }
        if (MoonCrewBans.IsBanned(peer.Id)) { Plugin.L.LogInfo(Text.S($"{peer.Name} ({peer.Id}) abgewiesen: gesperrt", $"{peer.Name} ({peer.Id}) refused: banned")); Server.Refuse(peer, Refusal.Banned, ""); return; }
        var old = Find(peer.Id);
        if (old == null && Members.Count - 1 >= Limit) { Server.Refuse(peer, Refusal.Full, ""); return; }
        if (old != null) Remove(old); // neu verbunden, bevor die alte Verbindung aufgefallen ist
        MoonSteamLobby.kicked?.Remove(peer.Id);
        MoonCrewBans.kicked?.Remove(peer.Id);
        var m = new Member { Id = peer.Id, Name = peer.Name };
        Members.Add(m);
        if (isNew) Players.Remember(peer.Id, key, peer.Name);
        Server.Admit(peer, Snapshot);
        Server.Broadcast(Wire.Pack(Op.MemberJoin, w => { w.Write(m.Id); w.Write(m.Name); }), m.Id);
        membersChanged = true;
        Plugin.L.LogInfo($"+ {m.Name} ({m.Id})  {Members.Count - 1}/{Limit}");
    }

    private static void Snapshot(BinaryWriter w)
    {
        w.Write(Id); w.Write(Owner); w.Write((byte)Limit);
        w.Write((ushort)Data.Count);
        foreach (var d in Data) { w.Write(d.Key); w.Write(d.Value); }
        w.Write((byte)Members.Count);
        foreach (var m in Members)
        {
            w.Write(m.Id); w.Write(m.Name); w.Write((byte)m.Data.Count);
            foreach (var d in m.Data) { w.Write(d.Key); w.Write(d.Value); }
        }
    }

    private static void Gone(Peer peer)
    {
        var m = Find(peer.Id);
        if (m == null) return;
        Remove(m);
        Plugin.L.LogInfo($"- {m.Name} ({m.Id})  {Members.Count - 1}/{Limit}  ({peer.Link.Reason})");
        Left?.Invoke();
    }

    private static void Remove(Member m)
    {
        Members.Remove(m);
        membersChanged = true;
        Server.Broadcast(Wire.Pack(Op.MemberLeave, w => w.Write(m.Id)));
        // Das Spiel raeumt Sitzung und Figur dieses Spielers erst beim Abgleich auf; das muss vor einem erneuten Beitritt geschehen.
        lobbyChanged = membersChanged = false;
        MoonSteamLobby.RefreshMembers();
    }

    // ---- Spieler ----

    public static void Enter(BinaryReader r)
    {
        ulong id = r.ReadUInt64(), owner = r.ReadUInt64();
        Open(id, owner, r.ReadByte());
        for (int i = 0, n = r.ReadUInt16(); i < n; i++) { var k = r.ReadString(); Data[k] = r.ReadString(); }
        for (int i = 0, n = r.ReadByte(); i < n; i++)
        {
            var m = new Member { Id = r.ReadUInt64(), Name = Wire.Clean(r.ReadString(), 48) };
            for (int k = 0, d = r.ReadByte(); k < d; k++) { var key = r.ReadString(); m.Data[key] = r.ReadString(); }
            Members.Add(m);
        }
    }

    public static void News(Op op, BinaryReader r)
    {
        if (!Active) return;
        switch (op)
        {
            case Op.LobbyData: { var k = r.ReadString(); Data[k] = r.ReadString(); lobbyChanged = true; break; }
            case Op.MemberData:
            {
                var m = Find(r.ReadUInt64());
                if (m == null) break;
                var k = r.ReadString(); m.Data[k] = r.ReadString(); membersChanged = true;
                break;
            }
            case Op.MemberJoin:
            {
                var id = r.ReadUInt64(); var name = Wire.Clean(r.ReadString(), 48);
                if (Find(id) == null) Members.Add(new Member { Id = id, Name = name });
                membersChanged = true;
                break;
            }
            case Op.MemberLeave: { var m = Find(r.ReadUInt64()); if (m != null) Members.Remove(m); membersChanged = true; break; }
            case Op.Notice:
            {
                string who = Wire.Clean(r.ReadString(), 48), text = Wire.Clean(r.ReadString(), 300);
                if (MoonSession.InGame) MoonCrewFeed.Post(who, "{0}: " + text.Replace("{", "(").Replace("}", ")"));
                Plugin.L.LogInfo($"[{who}] {text}");
                break;
            }
        }
    }
}
