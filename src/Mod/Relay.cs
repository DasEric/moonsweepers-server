using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;

namespace MoonDedicated;

/// <summary>
/// Nachrichten anderer Mods. Viele Mods gleichen sich ueber Steam ab (ISteamNetworkingMessages mit eigenem Kanal, dazu Eintraege in
/// der Lobby) und rufen dafuer steam_api64.dll direkt auf, an <see cref="Hooks"/> vorbei. Auf einem eigenstaendigen Server gibt es
/// kein Steam; deshalb fuehren diese beiden Schnittstellen hier in die Verbindung zum Server. Ausserhalb eines solchen Servers geht
/// jeder Aufruf unveraendert an Steam. Geaendert wird nur der Speicher des laufenden Spiels, nie eine Datei.
/// </summary>
internal static unsafe class Relay
{
    /// <summary>Mehr nimmt auch Steam nicht an (k_cbMaxSteamNetworkingSocketsMessageSizeSend).</summary>
    public const int MaxMessage = 512 * 1024;
    private const int Ok = 1, Fail = 2, NoConnection = 3, InvalidParam = 8, LimitExceeded = 25; // EResult
    private const int Reliable = 8, Connected = 3;

    /// <summary>
    /// Eine Schnittstelle von Steam. Ihr Aufbau liegt mit der Versionsnummer im Namen fuer immer fest; "Calls" nennt den Platz in der
    /// Funktionstabelle und was hier an seine Stelle tritt. Die Funktionen in steam_api64.dll selbst eignen sich nicht dafuer: Der
    /// Linker hat gleich aussehende zusammengelegt, ein Eingriff dort traefe auch ganz andere Schnittstellen.
    /// </summary>
    private sealed class Face
    {
        public const int Size = 64;
        public string Getter, Version;
        public (int at, IntPtr mine)[] Calls;
        /// <summary>Steams eigene Funktionen; leer, solange es kein Steam gibt.</summary>
        public readonly IntPtr[] Was = new IntPtr[Size];
        /// <summary>Ohne Steam: steht an der Stelle der Schnittstelle.</summary>
        public void** Stand;
    }

    private static readonly Face messages = new()
    {
        Getter = "SteamAPI_SteamNetworkingMessages_SteamAPI_v002", Version = "SteamNetworkingMessages002",
        Calls = new[]
        {
            (0, (IntPtr)(delegate* unmanaged<void*, byte*, byte*, uint, int, int, int>)&Send),
            (1, (IntPtr)(delegate* unmanaged<void*, int, IntPtr*, int, int>)&Receive),
            (2, (IntPtr)(delegate* unmanaged<void*, byte*, byte>)&Accept),
            (3, (IntPtr)(delegate* unmanaged<void*, byte*, byte>)&Close),
            (4, (IntPtr)(delegate* unmanaged<void*, byte*, int, byte>)&CloseChannel),
            (5, (IntPtr)(delegate* unmanaged<void*, byte*, byte*, byte*, int>)&Describe),
        },
    };

    private static readonly Face lobby = new()
    {
        Getter = "SteamAPI_SteamMatchmaking_v009", Version = "SteamMatchMaking009",
        Calls = new[]
        {
            (17, (IntPtr)(delegate* unmanaged<void*, ulong, int>)&MemberCount),
            (18, (IntPtr)(delegate* unmanaged<void*, ulong*, ulong, int, ulong*>)&MemberAt),
            (19, (IntPtr)(delegate* unmanaged<void*, ulong, IntPtr, IntPtr>)&LobbyData),
            (20, (IntPtr)(delegate* unmanaged<void*, ulong, IntPtr, IntPtr, byte>)&SetLobbyData),
            (24, (IntPtr)(delegate* unmanaged<void*, ulong, ulong, IntPtr, IntPtr>)&MemberData),
            (25, (IntPtr)(delegate* unmanaged<void*, ulong, IntPtr, IntPtr, void>)&SetMemberData),
            (32, (IntPtr)(delegate* unmanaged<void*, ulong, int>)&MemberLimit),
            (35, (IntPtr)(delegate* unmanaged<void*, ulong*, ulong, ulong*>)&Owner),
        },
    };

    private static int mainThread;

    /// <summary>Server: beim Start. Spieler: beim Betreten eines eigenstaendigen Servers, vorher bleibt alles, wie Steam es geladen hat.</summary>
    public static void Install(bool server)
    {
        mainThread = Environment.CurrentManagedThreadId;
        try
        {
            var lib = NativeLibrary.Load(Path.Combine(Paths.GameDataPath, "Plugins", "x86_64", "steam_api64.dll"));
            foreach (var f in new[] { messages, lobby })
            {
                if (f.Stand != null) continue;
                var getter = NativeLibrary.GetExport(lib, f.Getter);
                var steams = server ? null : ((delegate* unmanaged<IntPtr**>)getter)();
                if (steams != null) { Swap(f, *steams); continue; }
                Build(f);
                Redirect(getter, f == messages ? (IntPtr)(delegate* unmanaged<void**>)&Messages : (IntPtr)(delegate* unmanaged<void**>)&Lobby);
                if (f == messages) Redirect(NativeLibrary.GetExport(lib, "SteamInternal_FindOrCreateUserInterface"), (IntPtr)(delegate* unmanaged<int, IntPtr, void**>)&ByName);
            }
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning(Text.S("Andere Mods können über diesen Server keine eigenen Daten austauschen: ", "Other mods can't exchange their own data over this server: ") + e.Message);
        }
    }

    /// <summary>Setzt die Funktionen hier in Steams Tabelle ein. Die urspruenglichen sind vorher gemerkt, ein gleichzeitiger Aufruf landet also immer richtig.</summary>
    private static void Swap(Face f, IntPtr* table)
    {
        foreach (var (at, mine) in f.Calls)
        {
            if (table[at] == mine) continue;
            f.Was[at] = table[at];
            if (!VirtualProtect((IntPtr)(table + at), sizeof(IntPtr), 0x04, out var before)) throw new Win32Exception();
            System.Threading.Volatile.Write(ref table[at], mine);
            VirtualProtect((IntPtr)(table + at), sizeof(IntPtr), before, out _);
        }
    }

    private static void Build(Face f)
    {
        var p = (IntPtr*)Marshal.AllocHGlobal((Face.Size + 1) * sizeof(IntPtr));
        p[0] = (IntPtr)(p + 1);
        for (var i = 0; i < Face.Size; i++) p[i + 1] = (IntPtr)(delegate* unmanaged<IntPtr>)&Nothing;
        foreach (var (at, mine) in f.Calls) p[at + 1] = mine;
        f.Stand = (void**)p;
    }

    /// <summary>Nur ohne Steam: Wer nach der Schnittstelle fragt, bekommt sonst gar nichts. Diese Funktionen gibt es je nur einmal.</summary>
    private static void Redirect(IntPtr at, IntPtr mine)
    {
        const int size = 14;
        var p = (byte*)at;
        if (p[0] != 0x48 || p[1] is not (0x81 or 0x83) || p[2] != 0xEC) throw new NotSupportedException("steam_api64.dll was changed by something else");
        if (!VirtualProtect(at, size, 0x40, out var before)) throw new Win32Exception();
        p[0] = 0xFF; p[1] = 0x25; *(int*)(p + 2) = 0; *(IntPtr*)(p + 6) = mine; // jmp [rip+0], dahinter das Ziel
        VirtualProtect(at, size, before, out _);
        FlushInstructionCache((IntPtr)(-1), at, size);
    }

    [DllImport("kernel32", SetLastError = true)] private static extern bool VirtualProtect(IntPtr at, nint size, uint now, out uint before);
    [DllImport("kernel32")] private static extern bool FlushInstructionCache(IntPtr process, IntPtr at, nint size);

    [UnmanagedCallersOnly] private static IntPtr Nothing() => IntPtr.Zero;
    [UnmanagedCallersOnly] private static void** Messages() => messages.Stand;
    [UnmanagedCallersOnly] private static void** Lobby() => lobby.Stand;

    [UnmanagedCallersOnly]
    private static void** ByName(int user, IntPtr version)
    {
        try { var v = Marshal.PtrToStringAnsi(version); return v == messages.Version ? messages.Stand : v == lobby.Version ? lobby.Stand : null; } catch { return null; }
    }

    // ---- Nachrichten. Aufrufe duerfen aus jedem Faden kommen; eine Ausnahme darf hier nie hinaus. ----

    private static bool Mine => Room.Active || Room.IsServer;
    private static ulong Player(byte* identity) => identity != null && *(int*)identity == 16 ? *(ulong*)(identity + 8) : 0; // 16 = SteamID

    [UnmanagedCallersOnly]
    private static int Send(void* self, byte* to, byte* data, uint length, int flags, int channel)
    {
        if (!Mine) return messages.Was[0] is var f && f == default ? NoConnection : ((delegate* unmanaged<void*, byte*, byte*, uint, int, int, int>)f)(self, to, data, length, flags, channel);
        try { return length > MaxMessage ? LimitExceeded : data == null ? InvalidParam : Send(Player(to), channel, new ReadOnlySpan<byte>(data, (int)length), (flags & Reliable) != 0); }
        catch { return Fail; }
    }

    [UnmanagedCallersOnly]
    private static int Receive(void* self, int channel, IntPtr* to, int most)
    {
        if (!Mine) return messages.Was[1] is var f && f == default ? 0 : ((delegate* unmanaged<void*, int, IntPtr*, int, int>)f)(self, channel, to, most);
        try { return to == null ? 0 : Take(channel, to, most); } catch { return 0; }
    }

    [UnmanagedCallersOnly]
    private static byte Accept(void* self, byte* who) =>
        Mine ? (byte)1 : messages.Was[2] is var f && f == default ? (byte)0 : ((delegate* unmanaged<void*, byte*, byte>)f)(self, who);

    [UnmanagedCallersOnly]
    private static byte Close(void* self, byte* who) =>
        Mine ? (byte)1 : messages.Was[3] is var f && f == default ? (byte)0 : ((delegate* unmanaged<void*, byte*, byte>)f)(self, who);

    [UnmanagedCallersOnly]
    private static byte CloseChannel(void* self, byte* who, int channel) =>
        Mine ? (byte)1 : messages.Was[4] is var f && f == default ? (byte)0 : ((delegate* unmanaged<void*, byte*, int, byte>)f)(self, who, channel);

    /// <summary>Zustand der Verbindung zu einem Spieler (SteamNetConnectionInfo_t, SteamNetConnectionRealTimeStatus_t).</summary>
    [UnmanagedCallersOnly]
    private static int Describe(void* self, byte* who, byte* info, byte* status)
    {
        if (!Mine) return messages.Was[5] is var f && f == default ? 0 : ((delegate* unmanaged<void*, byte*, byte*, byte*, int>)f)(self, who, info, status);
        try
        {
            var id = Player(who);
            var ping = PingOf(id, out var here);
            var state = here ? Connected : 0;
            if (info != null)
            {
                new Span<byte>(info, 696).Clear();
                if (who != null) new ReadOnlySpan<byte>(who, 136).CopyTo(new Span<byte>(info, 136)); // m_identityRemote
                *(int*)(info + 176) = state;                                                          // m_eState
            }
            if (status != null)
            {
                new Span<byte>(status, 56).Clear();
                *(int*)status = state;
                *(int*)(status + 4) = ping;                                              // m_nPing
                *(float*)(status + 8) = *(float*)(status + 12) = here ? 1f : -1f;        // Qualitaet hin und zurueck
                *(int*)(status + 40) = Room.IsServer ? Room.Server.Find(id)?.Link.Pending ?? 0 : Room.Client?.Pending ?? 0; // m_cbPendingReliable
            }
            return state;
        }
        catch { return 0; }
    }

    // ---- Lobby. Fuer jede andere als unsere antwortet Steam. ----

    [ThreadStatic] private static IntPtr answer;

    /// <summary>Der Text gilt bis zur naechsten Frage aus demselben Faden, laenger verspricht Steam es auch nicht.</summary>
    private static IntPtr Say(string text)
    {
        Marshal.FreeCoTaskMem(answer);
        return answer = Marshal.StringToCoTaskMemUTF8(text ?? "");
    }

    private static string Read(IntPtr text) => Marshal.PtrToStringUTF8(text) ?? "";

    [UnmanagedCallersOnly]
    private static int MemberCount(void* self, ulong room) =>
        Room.Ours(room) ? Room.Current(room) ? Room.Members.Count : 0 : lobby.Was[17] is var f && f == default ? 0 : ((delegate* unmanaged<void*, ulong, int>)f)(self, room);

    [UnmanagedCallersOnly]
    private static ulong* MemberAt(void* self, ulong* result, ulong room, int index)
    {
        if (!Room.Ours(room) && lobby.Was[18] is var f && f != default) return ((delegate* unmanaged<void*, ulong*, ulong, int, ulong*>)f)(self, result, room, index);
        try { *result = Room.Current(room) && index >= 0 && index < Room.Members.Count ? Room.Members[index].Id : 0; } catch { *result = 0; }
        return result;
    }

    [UnmanagedCallersOnly]
    private static IntPtr LobbyData(void* self, ulong room, IntPtr key)
    {
        if (!Room.Ours(room) && lobby.Was[19] is var f && f != default) return ((delegate* unmanaged<void*, ulong, IntPtr, IntPtr>)f)(self, room, key);
        try { return Say(Room.Current(room) && Room.Data.TryGetValue(Read(key), out var v) ? v : ""); } catch { return Say(""); }
    }

    [UnmanagedCallersOnly]
    private static byte SetLobbyData(void* self, ulong room, IntPtr key, IntPtr value)
    {
        if (!Room.Ours(room) && lobby.Was[20] is var f && f != default) return ((delegate* unmanaged<void*, ulong, IntPtr, IntPtr, byte>)f)(self, room, key, value);
        try
        {
            if (!Room.Current(room) || !Room.IsServer) return 0;
            string k = Read(key), v = Read(value);
            OnMain(() => Room.SetData(k, v));
            return 1;
        }
        catch { return 0; }
    }

    [UnmanagedCallersOnly]
    private static IntPtr MemberData(void* self, ulong room, ulong player, IntPtr key)
    {
        if (!Room.Ours(room) && lobby.Was[24] is var f && f != default) return ((delegate* unmanaged<void*, ulong, ulong, IntPtr, IntPtr>)f)(self, room, player, key);
        try { return Say(Room.Current(room) && Room.Find(player) is { } m && m.Data.TryGetValue(Read(key), out var v) ? v : ""); } catch { return Say(""); }
    }

    [UnmanagedCallersOnly]
    private static void SetMemberData(void* self, ulong room, IntPtr key, IntPtr value)
    {
        if (!Room.Ours(room) && lobby.Was[25] is var f && f != default) { ((delegate* unmanaged<void*, ulong, IntPtr, IntPtr, void>)f)(self, room, key, value); return; }
        try
        {
            if (!Room.Current(room)) return;
            string k = Read(key), v = Read(value);
            OnMain(() => Room.SetMyData(k, v));
        }
        catch { }
    }

    [UnmanagedCallersOnly]
    private static int MemberLimit(void* self, ulong room) =>
        Room.Ours(room) ? Room.Current(room) ? Room.Limit : 0 : lobby.Was[32] is var f && f == default ? 0 : ((delegate* unmanaged<void*, ulong, int>)f)(self, room);

    [UnmanagedCallersOnly]
    private static ulong* Owner(void* self, ulong* result, ulong room)
    {
        if (!Room.Ours(room) && lobby.Was[35] is var f && f != default) return ((delegate* unmanaged<void*, ulong*, ulong, ulong*>)f)(self, result, room);
        *result = Room.Current(room) ? Room.Owner : 0;
        return result;
    }

    /// <summary>Die Lobby gehoert dem Spielfaden.</summary>
    private static void OnMain(Action a)
    {
        if (Environment.CurrentManagedThreadId == mainThread) a(); else (Room.Server?.Main ?? Room.Client?.Main)?.Enqueue(a);
    }

    // ---- Gemeinsamer Weg fuer Spiel und Mods ----

    /// <summary>Antwort als EResult.</summary>
    public static int Send(ulong to, int channel, ReadOnlySpan<byte> data, bool reliable)
    {
        if (data.Length is 0 or > MaxMessage || to == 0) return InvalidParam;
        return (Room.IsServer ? Room.Server.Send(to, channel, data, reliable) : Room.Client is { } c && c.Send(to, channel, data, reliable)) ? Ok : NoConnection;
    }

    public static int PingOf(ulong id, out bool here)
    {
        here = false;
        if (Room.IsServer) { var p = Room.Server.Find(id); here = p != null; return p?.Link.Rtt ?? -1; }
        if (Room.Client is not { } c) return -1;
        here = id == Room.Owner || c.Knows(id);
        return id == Room.Owner ? c.Rtt : c.PingOf(id);
    }

    // Das Spiel und die Mods lesen ankommende Nachrichten aus dem Speicher, den Steam dafuer bereitstellt (SteamNetworkingMessage_t).
    // Unsere sehen genauso aus: vorne der Kopf, dahinter der Inhalt. Zum Freigeben ruft Steams Bibliothek die Funktion auf, die im Kopf steht.
    private const int HeadSize = 216, ReleaseAt = 184;
    private static readonly IntPtr free = (IntPtr)(delegate* unmanaged<IntPtr, void>)&Free;

    public static int Take(int channel, IntPtr* to, int most)
    {
        var from = Room.IsServer ? Room.Server.Inbox : Room.Client?.Inbox;
        var n = 0;
        for (; from != null && n < most && from.TryTake(channel, out var mail); n++)
        {
            var p = (byte*)Marshal.AllocHGlobal(HeadSize + mail.Length);
            new Span<byte>(p, HeadSize).Clear();
            mail.Data.AsSpan(mail.At, mail.Length).CopyTo(new Span<byte>(p + HeadSize, mail.Length));
            *(IntPtr*)p = (IntPtr)(p + HeadSize);   // m_pData
            *(int*)(p + 8) = mail.Length;            // m_cbSize
            *(int*)(p + 16) = 16;                    // m_identityPeer: Art SteamID,
            *(int*)(p + 20) = 8;                     //   8 Byte lang,
            *(ulong*)(p + 24) = mail.From;           //   Absender
            *(IntPtr*)(p + ReleaseAt) = free;        // m_pfnRelease
            *(int*)(p + 192) = channel;              // m_nChannel
            to[n] = (IntPtr)p;
        }
        return n;
    }

    /// <summary>false, wenn die Nachricht nicht von hier stammt.</summary>
    public static bool Release(IntPtr message)
    {
        if (message == IntPtr.Zero || *(IntPtr*)((byte*)message + ReleaseAt) != free) return false;
        Marshal.FreeHGlobal(message);
        return true;
    }

    [UnmanagedCallersOnly] private static void Free(IntPtr message) => Marshal.FreeHGlobal(message);
}

/// <summary>
/// Angekommene Nachrichten, je Kanal in ihrer Reihenfolge. 0 bis 2 gehoeren dem Spiel, alle anderen Mods. Fehlt der passende Mod auf
/// dieser Seite, holt niemand etwas ab; dann bleibt nur das Neueste liegen, statt den Speicher zu fuellen.
/// </summary>
internal sealed class Inbox
{
    public const int OfTheGame = 3;
    private const int MaxChannels = 64, Unread = 1 << 20, Waiting = 32 << 20;

    private sealed class Box { public readonly ConcurrentQueue<Mail> Mails = new(); public long Bytes; public volatile bool Read; }

    private readonly ConcurrentQueue<Mail>[] game = { new(), new(), new() };
    private readonly ConcurrentDictionary<int, Box> mods = new();

    private static bool Game(int channel) => channel is >= 0 and < OfTheGame;
    private static int Cost(in Mail m) => m.Length + 64;

    public void Add(int channel, Mail mail)
    {
        if (Game(channel)) { game[channel].Enqueue(mail); return; }
        if (!mods.TryGetValue(channel, out var b))
        {
            if (mods.Count >= MaxChannels) return;
            b = mods.GetOrAdd(channel, _ => new Box());
        }
        b.Mails.Enqueue(mail);
        var bytes = System.Threading.Interlocked.Add(ref b.Bytes, Cost(mail));
        while (bytes > (b.Read ? Waiting : Unread) && b.Mails.TryDequeue(out var old)) bytes = System.Threading.Interlocked.Add(ref b.Bytes, -Cost(old));
    }

    public bool TryTake(int channel, out Mail mail)
    {
        if (Game(channel)) return game[channel].TryDequeue(out mail);
        var b = mods.GetOrAdd(channel, _ => new Box());
        b.Read = true;
        if (!b.Mails.TryDequeue(out mail)) return false;
        System.Threading.Interlocked.Add(ref b.Bytes, -Cost(mail));
        return true;
    }
}
