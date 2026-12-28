using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace MoonDedicated;

/// <summary>Ein angemeldeter oder sich gerade anmeldender Spieler auf dem Server.</summary>
internal sealed class Peer
{
    public Link Link;
    public ulong Id, Token;
    public string Name = "";
    public byte[] Nonce;
    public bool Asked, LoginSent;
    public volatile bool In;
    public volatile IPEndPoint Udp;
    public long UdpHeard = -100000;
    public bool UdpAlive => Udp != null && Environment.TickCount64 - Interlocked.Read(ref UdpHeard) < 8000;
}

/// <summary>
/// Netzwerkseite des Servers: nimmt Verbindungen an, prueft Version und Passwort, verteilt Nachrichten zwischen den
/// Spielern und haelt die fuer den Server selbst bereit. Alles Weitere entscheidet der Spielfaden (<see cref="Room"/>).
/// </summary>
internal sealed class ServerNet : IDisposable
{
    public const int Channels = 3, MaxPending = 48, MaxPerAddress = 12, SlowLimit = 48 << 20;

    private readonly ConcurrentDictionary<ulong, Peer> players = new(), tokens = new();
    private readonly ConcurrentDictionary<Peer, byte> all = new();
    private readonly ConcurrentQueue<Mail>[] inbox = Enumerable.Range(0, Channels).Select(_ => new ConcurrentQueue<Mail>()).ToArray();
    private readonly ConcurrentDictionary<string, (int fails, long until)> wrong = new();
    /// <summary>Fuer den Spielfaden: Anmeldungen, Abgaenge und Lobby-Eintraege in der Reihenfolge ihres Eintreffens.</summary>
    public readonly ConcurrentQueue<Action> Main = new();

    private readonly ulong owner;
    private readonly byte[] passwordKey;
    private readonly Action<string> log;
    private TcpListener listener;
    private Socket udp;
    private volatile bool stopped;
    private volatile ServerInfo info;

    public Action<Peer, byte[]> OnLogin;          // Spielfaden: Aufnahme entscheiden
    public Action<Peer> OnGone;                   // Spielfaden: war angemeldet und ist weg
    public Action<Peer, string, string> OnMemberData;
    public int Port { get; private set; }
    public long BytesIn, BytesOut;

    public ServerNet(ulong owner, string password, Action<string> log)
    {
        this.owner = owner;
        this.log = log;
        passwordKey = string.IsNullOrEmpty(password) ? null : Wire.PasswordKey(password, owner);
    }

    public bool HasPassword => passwordKey != null;
    /// <summary>Der Spielfaden legt hier immer einen fertigen Stand ab, die Netzwerkfaeden lesen ihn nur.</summary>
    public ServerInfo Info { get => info; set => info = value; }

    public void Start(string bind, int port)
    {
        var any = string.IsNullOrWhiteSpace(bind) || bind is "0.0.0.0" or "*" or "::";
        IPAddress address = null;
        if (!any && !IPAddress.TryParse(bind, out address)) throw new ArgumentException(Text.S($"bind = {bind} ist keine IP-Adresse", $"bind = {bind} is not an IP address"));
        // Am liebsten IPv6 und IPv4 zugleich; wo es kein IPv6 gibt (manche Container), nur IPv4.
        var families = any ? new[] { AddressFamily.InterNetworkV6, AddressFamily.InterNetwork } : new[] { address.AddressFamily };
        Exception first = null;
        foreach (var family in families)
        {
            try
            {
                var at = any ? family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any : address;
                var l = new TcpListener(at, port);
                if (family == AddressFamily.InterNetworkV6) l.Server.DualMode = any;
                l.ExclusiveAddressUse = true;
                l.Start(16);
                listener = l;
                Port = ((IPEndPoint)l.LocalEndpoint).Port;
                udp = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
                udp.Dispose();
                udp = Wire.Udp(family);
                if (family == AddressFamily.InterNetworkV6) udp.DualMode = any;
                udp.Bind(new IPEndPoint(at, Port));
                break;
            }
            catch (Exception e)
            {
                first ??= e;
                try { listener?.Stop(); } catch { }
                try { udp?.Dispose(); } catch { }
                listener = null; udp = null;
            }
        }
        if (listener == null) throw new IOException(Text.S($"Port {port} lässt sich nicht öffnen: ", $"Can't open port {port}: ") + first?.Message, first);
        new Thread(Accept) { IsBackground = true, Name = "Server accept" }.Start();
        new Thread(Datagrams) { IsBackground = true, Name = "Server UDP" }.Start();
        new Thread(Watch) { IsBackground = true, Name = "Server watch" }.Start();
    }

    // ---- Annahme und Anmeldung (Netzwerkfaeden) ----

    private void Accept()
    {
        while (!stopped)
        {
            Socket s;
            try { s = listener.AcceptSocket(); }
            catch { if (stopped) return; Thread.Sleep(100); continue; }
            try
            {
                var link = new Link(s);
                var waiting = all.Keys.Where(p => !p.In).ToArray();
                if (waiting.Length >= MaxPending || waiting.Count(p => p.Link.Ip == link.Ip) >= MaxPerAddress) { link.Dispose(); continue; }
                var peer = new Peer { Link = link, Nonce = Wire.Random(16) };
                link.Tag = peer;
                link.Frame = Frame;
                link.Lost = Lost;
                all[peer] = 0;
                link.Start("Player " + link.Ip);
            }
            catch { try { s.Dispose(); } catch { } }
        }
    }

    private void Frame(Link link, Op op, byte[] body)
    {
        var peer = (Peer)link.Tag;
        try
        {
            if (peer.In) { Playing(peer, op, body); return; }
            using var r = Wire.Reader(body);
            switch (op)
            {
                case Op.Hello when !peer.Asked:
                    if (r.ReadUInt32() != Wire.Magic) { link.Close("foreign protocol"); return; }
                    peer.Asked = true;
                    link.Send(Wire.Pack(Op.Info, w => Describe(peer.Nonce).Write(w)));
                    break;
                case Op.Login when peer.Asked && !peer.LoginSent:
                    peer.LoginSent = true;
                    Login(peer, r);
                    break;
                default: link.Close("unexpected message"); break;
            }
        }
        catch (Exception e) when (e is IOException or FormatException or ArgumentException) { link.Close("unreadable message"); }
    }

    private ServerInfo Describe(byte[] nonce)
    {
        var i = info;
        return new ServerInfo { Room = i.Room, Owner = i.Owner, Name = i.Name, Version = i.Version, Mode = i.Mode, Text = i.Text, Players = i.Players, Capacity = i.Capacity,
            Password = HasPassword, Running = i.Running, Nonce = nonce, Mod = i.Mod };
    }

    private void Login(Peer peer, BinaryReader r)
    {
        var link = peer.Link;
        // Zuerst der Mod: Was danach kommt, kann bei einer anderen Version schon anders aussehen.
        var protocol = r.ReadUInt16();
        var mod = protocol == Wire.Protocol ? Wire.Clean(r.ReadString(), 16) : "";
        if (protocol != Wire.Protocol || mod != info.Mod)
        {
            log(Text.S($"{link.Ip} abgewiesen: Mod-Version {(mod == "" ? "?" : mod)}, der Server hat {info.Mod}", $"{link.Ip} refused: mod version {(mod == "" ? "?" : mod)}, the server has {info.Mod}"));
            Refuse(peer, Refusal.Mod, info.Mod);
            return;
        }
        var version = Wire.Clean(r.ReadString(), 32);
        var id = r.ReadUInt64();
        var name = Wire.Clean(r.ReadString(), 48);
        var proof = r.ReadBytes(r.ReadByte());
        var key = r.ReadBytes(r.ReadByte());
        if (version != info.Version) { Refuse(peer, Refusal.Version, info.Version); return; }
        if (id == 0 || id == owner || key.Length != 32) { Refuse(peer, Refusal.Text, "Incomplete login"); return; }
        if (HasPassword)
        {
            var now = Environment.TickCount64;
            if (wrong.TryGetValue(link.Ip, out var w) && w.fails >= 5 && now < w.until) { Refuse(peer, Refusal.TooMany, ""); return; }
            if (proof.Length == 0) { Refuse(peer, Refusal.Password, ""); return; }
            if (!CryptographicOperations.FixedTimeEquals(proof, Wire.PasswordProof(passwordKey, peer.Nonce, id)))
            {
                wrong.AddOrUpdate(link.Ip, (1, now + 60000), (_, o) => (now < o.until ? o.fails + 1 : 1, now + 60000));
                log(Text.S("Falsches Passwort von ", "Wrong password from ") + $"{name} ({link.Ip})");
                Refuse(peer, Refusal.Password, "");
                return;
            }
            wrong.TryRemove(link.Ip, out _);
        }
        if (!info.Running) { Refuse(peer, Refusal.Starting, ""); return; }
        peer.Id = id;
        peer.Name = name.Length > 0 ? name : "Player " + id % 10000;
        Main.Enqueue(() => { if (!link.Closed) OnLogin(peer, key); });
    }

    public void Refuse(Peer peer, Refusal why, string text) =>
        peer.Link.Finish(Wire.Pack(Op.Reject, w => { w.Write((byte)why); w.Write(text ?? ""); }));

    /// <summary>Spielfaden: Der Spieler ist aufgenommen. Ab jetzt gelten seine Nachrichten.</summary>
    public void Admit(Peer peer, Action<BinaryWriter> snapshot)
    {
        peer.Token = BitConverter.ToUInt64(Wire.Random(8)) | 1;
        if (players.TryRemove(peer.Id, out var old)) { old.In = false; tokens.TryRemove(old.Token, out _); old.Link.Finish(Wire.Pack(Op.Bye, w => w.Write(Leaving.Again))); }
        peer.Link.MaxFrame = Wire.MaxFrame;
        peer.Link.Send(Wire.Pack(Op.Welcome, w => { w.Write(peer.Token); snapshot(w); }));
        players[peer.Id] = peer;
        tokens[peer.Token] = peer;
        peer.In = true;
        if (peer.Link.Closed) Lost(peer.Link);
    }

    private void Lost(Link link)
    {
        var peer = (Peer)link.Tag;
        all.TryRemove(peer, out _);
        if (peer.Token != 0) tokens.TryRemove(peer.Token, out _);
        if (!peer.In) return;
        peer.In = false;
        players.TryRemove(new KeyValuePair<ulong, Peer>(peer.Id, peer));
        Main.Enqueue(() => OnGone(peer));
    }

    // ---- Laufender Betrieb ----

    private void Playing(Peer peer, Op op, byte[] body)
    {
        switch (op)
        {
            case Op.Game when body.Length >= 9:
                Interlocked.Add(ref BytesIn, body.Length);
                Route(peer, body[0], BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(1)), body, 9, body.Length - 9, true);
                break;
            case Op.MemberData when body.Length < 8192:
            {
                using var r = Wire.Reader(body);
                string key = r.ReadString(), value = r.ReadString();
                if (key.Length is > 0 and < 64) Main.Enqueue(() => OnMemberData(peer, key, value));
                break;
            }
            case Op.Bye: peer.Link.Close("left"); break;
        }
    }

    private void Route(Peer from, byte channel, ulong to, byte[] b, int at, int length, bool reliable)
    {
        if (channel >= Channels || length <= 0) return;
        if (to == owner) { inbox[channel].Enqueue(new Mail(from.Id, b, at, length)); return; }
        if (to != from.Id && players.TryGetValue(to, out var peer)) Deliver(peer, from.Id, channel, b.AsSpan(at, length), reliable);
    }

    private bool Deliver(Peer to, ulong from, byte channel, ReadOnlySpan<byte> data, bool reliable)
    {
        Interlocked.Add(ref BytesOut, data.Length);
        if (!reliable)
        {
            var alive = to.UdpAlive;
            if (alive && data.Length <= Wire.MaxDatagram)
            {
                try { udp.SendTo(Gram.Game(to.Token, channel, from, data), to.Udp); return true; } catch { }
            }
            // Ohne UDP (gesperrter Port) ueber TCP; was dort nicht zeitnah wegkaeme, ist als Bewegung ohnehin veraltet.
            if (to.Link.Pending > (data.Length > Wire.MaxDatagram ? 512 : 64) * 1024) return true;
        }
        else if (to.Link.Pending > SlowLimit) { to.Link.Close("connection too slow"); return false; }
        return to.Link.Send(Wire.PackGame(channel, from, data));
    }

    /// <summary>Spielfaden: Nachricht des Servers an einen Spieler.</summary>
    public bool Send(ulong to, byte channel, ReadOnlySpan<byte> data, bool reliable) => players.TryGetValue(to, out var p) && Deliver(p, owner, channel, data, reliable);

    public bool TryTake(int channel, out Mail mail) { mail = default; return channel < Channels && inbox[channel].TryDequeue(out mail); }

    public Peer Find(ulong id) => players.TryGetValue(id, out var p) ? p : null;
    public ICollection<Peer> Players => players.Values;
    public void Broadcast(byte[] frame, ulong except = 0) { foreach (var p in players.Values) if (p.Id != except) p.Link.Send(frame); }

    public void Drop(ulong id, string why)
    {
        if (players.TryGetValue(id, out var p)) p.Link.Finish(Wire.Pack(Op.Bye, w => w.Write(why ?? "")));
    }

    // ---- UDP ----

    private void Datagrams()
    {
        var b = new byte[2048];
        EndPoint from = new IPEndPoint(udp.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        var any = from;
        while (!stopped)
        {
            int n;
            try { from = any; n = udp.ReceiveFrom(b, ref from); }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { if (stopped) return; continue; }
            try
            {
                if (!Gram.Read(b, n, out var kind, out var token)) continue;
                if (kind == Gram.Seek)
                {
                    if (!Wire.IsLocal(((IPEndPoint)from).Address) || n < Gram.SeekSize || BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(Gram.Head)) != Wire.Magic) continue;
                    using var m = new MemoryStream();
                    using var w = new BinaryWriter(m);
                    w.Write((ushort)Port);
                    Describe(Array.Empty<byte>()).Write(w);
                    var answer = Gram.Make(Gram.Found, token, (int)m.Length);
                    m.ToArray().CopyTo(answer, Gram.Head);
                    if (answer.Length <= n) udp.SendTo(answer, from);
                    continue;
                }
                if (!tokens.TryGetValue(token, out var peer) || !peer.In) continue;
                if (!from.Equals(peer.Udp)) peer.Udp = (IPEndPoint)from;
                Interlocked.Exchange(ref peer.UdpHeard, Environment.TickCount64);
                switch (kind)
                {
                    case Gram.Ping when n == Gram.Head + 8:
                        b[1] = Gram.Pong;
                        udp.SendTo(b, 0, n, SocketFlags.None, from);
                        break;
                    case Gram.Data when n > Gram.DataHead:
                        Interlocked.Add(ref BytesIn, n);
                        Route(peer, b[Gram.Head], BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(Gram.Head + 1)), b[Gram.DataHead..n], 0, n - Gram.DataHead, false);
                        break;
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { return; }
        }
    }

    private void Watch()
    {
        for (var round = 0; !stopped; round++)
        {
            Thread.Sleep(1000);
            var now = Environment.TickCount64;
            foreach (var p in all.Keys) if (!p.In && now - p.Link.Since > 15000) p.Link.Close("login took too long");
            foreach (var k in wrong) if (now > k.Value.until) wrong.TryRemove(k.Key, out _);
            if (round % 4 != 0 || players.IsEmpty) continue;
            var pings = players.Values.Select(p => (p.Id, p.Link.Rtt)).ToArray();
            Broadcast(Wire.Pack(Op.Pings, w => { w.Write((byte)pings.Length); foreach (var (id, rtt) in pings) { w.Write(id); w.Write((short)Math.Clamp(rtt, -1, 30000)); } }));
        }
    }

    public void Dispose()
    {
        if (stopped) return;
        stopped = true;
        foreach (var p in all.Keys) p.Link.Finish(p.In ? Wire.Pack(Op.Bye, w => w.Write(Leaving.Stopped)) : null);
        try { listener?.Stop(); } catch { }
        try { udp?.Dispose(); } catch { }
    }
}
