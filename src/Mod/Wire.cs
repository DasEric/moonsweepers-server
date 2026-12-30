using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MoonDedicated;

/// <summary>
/// Nachrichtenarten auf der TCP-Verbindung. Aufbau jeder Nachricht: Laenge (4 Byte, ohne sich selbst), Art (1 Byte), Inhalt.
/// </summary>
internal enum Op : byte
{
    Hello = 1, Info = 2, Login = 3, Welcome = 4, Reject = 5,
    Game = 10, LobbyData = 11, MemberData = 12, MemberJoin = 13, MemberLeave = 14, Notice = 15, Bye = 16, Ping = 17, Pong = 18, Pings = 19,
}

internal enum Refusal : byte { Text = 0, Version = 1, Mod = 2, Password = 3, Full = 4, Banned = 5, Identity = 6, Starting = 7, TooMany = 8 }

/// <summary>Gruende, aus denen der Server jemanden verabschiedet; das Spiel des Betroffenen uebersetzt sie.</summary>
internal static class Leaving { public const string Stopped = "stopped", Kicked = "kicked", Banned = "banned", Again = "again"; }

/// <summary>Was der Server ueber sich verraet, ohne dass man beitritt. Mehr als das sieht niemand von aussen.</summary>
internal sealed class ServerInfo
{
    public ulong Room, Owner;
    public string Name = "", Version = "", Mode = "", Text = "", Mod = "";
    public int Players, Capacity;
    public bool Password, Running;
    public byte[] Nonce = Array.Empty<byte>();

    public void Write(BinaryWriter w)
    {
        w.Write(Wire.Magic); w.Write(Wire.Protocol); w.Write(Room); w.Write(Owner); w.Write(Name); w.Write(Version); w.Write(Mode); w.Write(Text);
        w.Write((byte)Players); w.Write((byte)Capacity); w.Write(Password); w.Write(Running); w.Write((byte)Nonce.Length); w.Write(Nonce); w.Write(Mod);
    }

    /// <summary>null, wenn auf der anderen Seite etwas ganz anderes antwortet. Diese Felder behalten ihren Platz in jeder Version, Neues kommt ans Ende.</summary>
    public static ServerInfo Read(BinaryReader r, out ushort protocol)
    {
        protocol = 0;
        if (r.ReadUInt32() != Wire.Magic) return null;
        protocol = r.ReadUInt16();
        var i = new ServerInfo { Room = r.ReadUInt64(), Owner = r.ReadUInt64(), Name = Wire.Clean(r.ReadString(), 64), Version = Wire.Clean(r.ReadString(), 32),
            Mode = Wire.Clean(r.ReadString(), 16), Text = Wire.Clean(r.ReadString(), 200), Players = r.ReadByte(), Capacity = r.ReadByte(), Password = r.ReadBoolean(), Running = r.ReadBoolean() };
        i.Nonce = r.ReadBytes(r.ReadByte());
        if (r.BaseStream.Position < r.BaseStream.Length) i.Mod = Wire.Clean(r.ReadString(), 16);
        return i;
    }
}

internal static class Wire
{
    public const uint Magic = 0x5344534D; // "MSDS"
    /// <summary>Ab 3 nennt der Spieler in der Anmeldung seine Mod-Version. Zusammen spielen nur genau gleiche Versionen, darauf achten beide Seiten.</summary>
    public const ushort Protocol = 3;
    public const int DefaultPort = 27420;
    /// <summary>Groesse, die auch ueber IPv6 und Tunnel ohne Zerteilung durchkommt.</summary>
    public const int MaxDatagram = 1200;
    public const int MaxFrame = 8 << 20, MaxFrameBeforeLogin = 4096;

    public static byte[] Pack(Op op, Action<BinaryWriter> body = null)
    {
        using var m = new MemoryStream(64);
        using var w = new BinaryWriter(m, Encoding.UTF8);
        w.Write(0); w.Write((byte)op);
        body?.Invoke(w);
        w.Flush();
        var b = m.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(b, b.Length - 4);
        return b;
    }

    /// <summary>Spielnachricht: Kanal, Gegenueber (Empfaenger auf dem Weg zum Server, Absender auf dem Weg zum Spieler), Inhalt.</summary>
    public static byte[] PackGame(int channel, ulong peer, ReadOnlySpan<byte> data)
    {
        var b = new byte[5 + GameHead + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(b, b.Length - 4);
        b[4] = (byte)Op.Game;
        PutGame(b.AsSpan(5), channel, peer, data);
        return b;
    }

    /// <summary>Kanal und Gegenueber vor jeder Spielnachricht, ueber TCP wie ueber UDP.</summary>
    public const int GameHead = 12;

    public static void PutGame(Span<byte> b, int channel, ulong peer, ReadOnlySpan<byte> data)
    {
        BinaryPrimitives.WriteInt32LittleEndian(b, channel);
        BinaryPrimitives.WriteUInt64LittleEndian(b[4..], peer);
        data.CopyTo(b[GameHead..]);
    }

    public static (int channel, ulong peer) ReadGame(ReadOnlySpan<byte> b) => (BinaryPrimitives.ReadInt32LittleEndian(b), BinaryPrimitives.ReadUInt64LittleEndian(b[4..]));

    public static BinaryReader Reader(byte[] payload) => new(new MemoryStream(payload, false), Encoding.UTF8);

    /// <summary>Fremde Texte landen in Menues und Protokollen: ohne Steuerzeichen, ohne Formatbefehle, begrenzt lang.</summary>
    public static string Clean(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var b = new StringBuilder(Math.Min(s.Length, max));
        foreach (var c in s)
        {
            if (b.Length >= max) break;
            if (char.IsControl(c) || c is '<' or '>' or '\u2028' or '\u2029' or '\u202A' or '\u202B' or '\u202D' or '\u202E') continue;
            b.Append(c);
        }
        return b.ToString().Trim();
    }

    // ---- Anmeldung ----

    public static byte[] PasswordKey(string password, ulong owner)
    {
        var salt = Encoding.UTF8.GetBytes("MoonDedicated/" + owner);
        using var k = new Rfc2898DeriveBytes(password ?? "", salt, 20000, HashAlgorithmName.SHA256);
        return k.GetBytes(32);
    }

    /// <summary>Beweist die Kenntnis des Passworts, ohne es zu uebertragen. Gilt nur fuer diese eine Anmeldung.</summary>
    public static byte[] PasswordProof(byte[] key, byte[] nonce, ulong player)
    {
        using var h = new HMACSHA256(key);
        var b = new byte[nonce.Length + 8];
        nonce.CopyTo(b, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(nonce.Length), player);
        return h.ComputeHash(b);
    }

    /// <summary>Kennzeichen eines Spielers fuer genau diesen Server; ein anderer Server kann damit nichts anfangen.</summary>
    public static byte[] PlayerKey(byte[] secret, ulong owner)
    {
        using var h = new HMACSHA256(secret);
        return h.ComputeHash(Encoding.UTF8.GetBytes("player/" + owner));
    }

    public static byte[] Random(int n) { var b = new byte[n]; RandomNumberGenerator.Fill(b); return b; }

    // ---- Adressen ----

    /// <summary>"name", "name:port", "1.2.3.4:port", "[::1]:port" oder eine blanke IPv6-Adresse.</summary>
    public static bool TryAddress(string text, out string host, out int port)
    {
        host = ""; port = DefaultPort;
        text = (text ?? "").Trim();
        foreach (var p in new[] { "moon://", "tcp://", "udp://", "http://", "https://" }) if (text.StartsWith(p, StringComparison.OrdinalIgnoreCase)) text = text[p.Length..];
        text = text.TrimEnd('/');
        if (text.Length is 0 or > 260) return false;
        if (text[0] == '[')
        {
            var e = text.IndexOf(']');
            if (e < 2) return false;
            host = text[1..e];
            if (!IPAddress.TryParse(host, out var six) || six.AddressFamily != AddressFamily.InterNetworkV6) return false;
            var rest = text[(e + 1)..];
            return rest == "" || rest[0] == ':' && Port(rest[1..], out port);
        }
        var first = text.IndexOf(':');
        if (first >= 0 && text.IndexOf(':', first + 1) >= 0) { host = text; return IPAddress.TryParse(text, out _); }
        host = first < 0 ? text : text[..first];
        if (first >= 0 && !Port(text[(first + 1)..], out port)) return false;
        host = host.Trim();
        return host.Length > 0 && Uri.CheckHostName(host) != UriHostNameType.Unknown;
        static bool Port(string s, out int p) => int.TryParse(s.Trim(), out p) && p is > 0 and < 65536;
    }

    public static string Show(string host, int port)
    {
        var h = host.Contains(':') ? "[" + host + "]" : host;
        return port == DefaultPort ? h : h + ":" + port;
    }

    /// <summary>Eigener Rechner oder eigenes Netz? Nur dort meldet sich der Server auf Rundfragen.</summary>
    public static bool IsLocal(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a) || a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal) return true;
        if (a.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = a.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] is >= 64 and < 128;
    }

    public static Socket Udp(AddressFamily family)
    {
        var s = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        if (family == AddressFamily.InterNetworkV6) s.DualMode = true;
        // Windows meldet sonst ein "Verbindung zurueckgesetzt" am Empfang, sobald irgendein Gegenueber weg ist.
        try { s.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch { }
        try { s.ReceiveBufferSize = 1 << 20; s.SendBufferSize = 1 << 20; } catch { }
        return s;
    }
}

/// <summary>Eine TCP-Verbindung mit eigenem Lese- und Schreibfaden. Das Spiel haengt dadurch nie an einer langsamen Leitung.</summary>
internal sealed class Link : IDisposable
{
    public const int SilenceMs = 25000, PingEveryMs = 3000;

    private readonly Socket socket;
    private readonly NetworkStream stream;
    private readonly object gate = new();
    private readonly Queue<byte[]> normal = new(), urgent = new();
    private long pending, lastHeard = Environment.TickCount64;
    private int closed, rtt = -1;
    private bool finishing;

    public volatile int MaxFrame = Wire.MaxFrameBeforeLogin;
    public Action<Link, Op, byte[]> Frame;
    public Action<Link> Lost;
    public object Tag;
    public string Reason = "";
    public readonly EndPoint Remote;
    public readonly long Since = Environment.TickCount64;

    public Link(Socket s)
    {
        socket = s;
        s.NoDelay = true;
        s.SendTimeout = SilenceMs;
        Remote = s.RemoteEndPoint;
        stream = new NetworkStream(s, true);
    }

    public bool Closed => Volatile.Read(ref closed) != 0;
    public int Pending => (int)Math.Min(int.MaxValue, Interlocked.Read(ref pending));
    public int Rtt => Volatile.Read(ref rtt);
    public long Silence => Environment.TickCount64 - Interlocked.Read(ref lastHeard);
    public string Ip => Remote is IPEndPoint e ? (e.Address.IsIPv4MappedToIPv6 ? e.Address.MapToIPv4() : e.Address).ToString() : "?";

    public void Start(string name)
    {
        new Thread(Read) { IsBackground = true, Name = name + " read" }.Start();
        new Thread(Write) { IsBackground = true, Name = name + " write" }.Start();
    }

    public bool Send(byte[] frame, bool first = false)
    {
        lock (gate)
        {
            if (Closed || finishing) return false;
            (first ? urgent : normal).Enqueue(frame);
            Interlocked.Add(ref pending, frame.Length);
            Monitor.Pulse(gate);
        }
        return true;
    }

    /// <summary>Schickt noch alles Wartende samt dieser letzten Nachricht und trennt dann.</summary>
    public void Finish(byte[] last)
    {
        lock (gate)
        {
            if (Closed || finishing) return;
            if (last != null) { normal.Enqueue(last); Interlocked.Add(ref pending, last.Length); }
            finishing = true;
            Monitor.Pulse(gate);
        }
    }

    private void Write()
    {
        var bundle = new byte[64 * 1024];
        var nextPing = Environment.TickCount64;
        try
        {
            while (!Closed)
            {
                byte[] one = null;
                int filled = 0;
                bool last = false;
                lock (gate)
                {
                    if (urgent.Count == 0 && normal.Count == 0 && !finishing) Monitor.Wait(gate, 1000);
                    // Kleine Nachrichten zusammenfassen, grosse einzeln schreiben.
                    while (true)
                    {
                        var q = urgent.Count > 0 ? urgent : normal;
                        if (q.Count == 0) break;
                        var f = q.Peek();
                        if (f.Length > bundle.Length - filled) { if (filled == 0) one = q.Dequeue(); break; }
                        q.Dequeue();
                        Buffer.BlockCopy(f, 0, bundle, filled, f.Length);
                        filled += f.Length;
                    }
                    last = finishing && urgent.Count == 0 && normal.Count == 0;
                }
                if (one != null) stream.Write(one, 0, one.Length); else if (filled > 0) stream.Write(bundle, 0, filled);
                Interlocked.Add(ref pending, -(one?.Length ?? filled));
                if (last) { try { socket.Shutdown(SocketShutdown.Send); } catch { } Thread.Sleep(300); Close("closed"); return; }
                var now = Environment.TickCount64;
                if (now >= nextPing)
                {
                    nextPing = now + PingEveryMs;
                    var ping = Wire.Pack(Op.Ping, w => w.Write(now));
                    stream.Write(ping, 0, ping.Length);
                }
                if (Silence > SilenceMs) { Close("no answer"); return; }
            }
        }
        catch (Exception e) { Close(Short(e)); }
    }

    private void Read()
    {
        var head = new byte[5];
        try
        {
            while (!Closed)
            {
                Fill(head, 5);
                var size = BinaryPrimitives.ReadInt32LittleEndian(head) - 1;
                if (size < 0 || size > MaxFrame) { Close("invalid message"); return; }
                var body = size == 0 ? Array.Empty<byte>() : new byte[size];
                Fill(body, size);
                Interlocked.Exchange(ref lastHeard, Environment.TickCount64);
                switch ((Op)head[4])
                {
                    case Op.Ping when size == 8: Send(Wire.Pack(Op.Pong, w => w.Write(body)), true); break;
                    case Op.Pong when size == 8: NoteRtt((int)(Environment.TickCount64 - BinaryPrimitives.ReadInt64LittleEndian(body))); break;
                    default: Frame?.Invoke(this, (Op)head[4], body); break;
                }
            }
        }
        catch (Exception e) { Close(Short(e)); }
    }

    /// <summary>Geglaettete Laufzeit; Ausreisser durch volle Leitungen sollen die Anzeige nicht springen lassen.</summary>
    public void NoteRtt(int ms)
    {
        if (ms is < 0 or > 60000) return;
        var old = Rtt;
        Volatile.Write(ref rtt, old < 0 ? ms : (old * 3 + ms + 2) / 4);
    }

    private void Fill(byte[] b, int n)
    {
        for (var at = 0; at < n;)
        {
            var got = stream.Read(b, at, n - at);
            if (got <= 0) throw new EndOfStreamException();
            at += got;
            if (n > 65536) Interlocked.Exchange(ref lastHeard, Environment.TickCount64); // langer Block auf langsamer Leitung
        }
    }

    private static string Short(Exception e) => e switch
    {
        EndOfStreamException => "closed by the other side",
        IOException { InnerException: SocketException s } => s.SocketErrorCode.ToString(),
        SocketException s => s.SocketErrorCode.ToString(),
        ObjectDisposedException => "disconnected",
        _ => e.GetType().Name + ": " + e.Message,
    };

    public void Close(string why)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        Reason = why;
        try { stream.Dispose(); } catch { }
        try { socket.Dispose(); } catch { }
        lock (gate) Monitor.PulseAll(gate);
        Lost?.Invoke(this);
    }

    public void Dispose() => Close("disconnected");
}

/// <summary>Datagramme: Kennung, Art, Sitzungsnummer, Inhalt. Ohne gueltige Sitzungsnummer wird nichts angenommen.</summary>
internal static class Gram
{
    public const byte Mark = 0xD5, Ping = 1, Pong = 2, Data = 3, Seek = 9, Found = 10;
    public const int Head = 10, DataHead = Head + Wire.GameHead;
    /// <summary>Anfrage mindestens so gross wie die Antwort, sonst liesse sich der Server als Verstaerker missbrauchen.</summary>
    public const int SeekSize = 1100;

    public static byte[] Make(byte kind, ulong token, int extra)
    {
        var b = new byte[Head + extra];
        b[0] = Mark; b[1] = kind;
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(2), token);
        return b;
    }

    public static byte[] Game(ulong token, int channel, ulong peer, ReadOnlySpan<byte> data)
    {
        var b = Make(Data, token, Wire.GameHead + data.Length);
        Wire.PutGame(b.AsSpan(Head), channel, peer, data);
        return b;
    }

    public static bool Read(byte[] b, int n, out byte kind, out ulong token)
    {
        kind = 0; token = 0;
        if (n < Head || b[0] != Mark) return false;
        kind = b[1];
        token = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(2));
        return true;
    }
}

/// <summary>Eine angekommene Spielnachricht, bis das Spiel sie abholt.</summary>
internal readonly struct Mail
{
    public readonly ulong From; public readonly byte[] Data; public readonly int At, Length;
    public Mail(ulong from, byte[] data, int at, int length) { From = from; Data = data; At = at; Length = length; }
}
