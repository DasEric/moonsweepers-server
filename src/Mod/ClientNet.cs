using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MoonDedicated;

internal enum Fault { None, Address, Unreachable, NotAServer, Refused, Lost }

/// <summary>Verbindung eines Spielers zum Server.</summary>
internal sealed class ClientNet : IDisposable
{
    internal sealed class Ticket
    {
        public string Host, Password, Version, Mod, Name;
        public int Port;
        public ulong Id;
        public byte[] Secret;
    }

    private readonly Ticket ticket;
    private readonly ConcurrentQueue<Mail>[] inbox = Enumerable.Range(0, ServerNet.Channels).Select(_ => new ConcurrentQueue<Mail>()).ToArray();
    private readonly ConcurrentDictionary<ulong, int> pings = new();
    public readonly ConcurrentQueue<Action> Main = new();
    private Link link;
    private Socket udp;
    private IPEndPoint remote;
    private ulong token;
    private long udpHeard = -100000;
    private int udpRtt = -1;
    private volatile bool stopped, welcomed;
    private bool answered;

    public ServerInfo Info { get; private set; }
    public Action<BinaryReader> OnWelcome;
    public Action<Fault, Refusal, string> OnFail;   // vor der Aufnahme
    public Action<string> OnLost;                    // danach
    public Action<Op, BinaryReader> OnNews;

    public ClientNet(Ticket t) { ticket = t; }

    public bool UdpAlive => Environment.TickCount64 - Interlocked.Read(ref udpHeard) < 8000;
    public int Rtt => UdpAlive && udpRtt >= 0 ? udpRtt : link?.Rtt ?? -1;
    public int Pending => link?.Pending ?? 0;
    public int PingOf(ulong id) => pings.TryGetValue(id, out var p) && p >= 0 && Rtt >= 0 ? p + Rtt : -1;

    public void Start() => new Thread(Dial) { IsBackground = true, Name = "Server dial" }.Start();

    private void Fail(Fault f, Refusal r = Refusal.Text, string text = "")
    {
        if (answered) return;
        answered = true;
        Main.Enqueue(() => OnFail(f, r, text));
    }

    private void Dial()
    {
        try
        {
            var s = Reach(ticket.Host, ticket.Port, 6000, out var fault);
            if (s == null) { Fail(fault); return; }
            if (stopped) { s.Dispose(); return; }
            remote = (IPEndPoint)s.RemoteEndPoint;
            link = new Link(s) { Frame = Frame, Lost = Lost };
            link.Start("Server");
            link.Send(Wire.Pack(Op.Hello, w => w.Write(Wire.Magic)));
            for (var i = 0; i < 200 && Info == null && !link.Closed && !stopped; i++) Thread.Sleep(50);
            if (Info == null) { Fail(Fault.NotAServer); link.Close("no answer"); }
        }
        catch (Exception e) { Fail(Fault.Unreachable, Refusal.Text, e.Message); }
    }

    /// <summary>Alle Adressen eines Namens der Reihe nach, IPv4 und IPv6.</summary>
    public static Socket Reach(string host, int port, int timeoutMs, out Fault fault)
    {
        fault = Fault.Address;
        IPAddress[] list;
        try { list = IPAddress.TryParse(host, out var ip) ? new[] { ip } : Dns.GetHostAddresses(host); }
        catch { return null; }
        list = list.Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6).Take(6).ToArray();
        if (list.Length == 0) return null;
        fault = Fault.Unreachable;
        var end = Environment.TickCount64 + timeoutMs;
        for (var i = 0; i < list.Length; i++)
        {
            var left = (int)(end - Environment.TickCount64);
            if (left <= 0) return null;
            var s = new Socket(list[i].AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                var t = s.ConnectAsync(new IPEndPoint(list[i], port));
                if (t.Wait(Math.Max(500, i == list.Length - 1 ? left : left / 2)) && s.Connected) return s;
            }
            catch { }
            s.Dispose();
        }
        return null;
    }

    private void Frame(Link l, Op op, byte[] body)
    {
        try
        {
            if (op == Op.Game && body.Length > 9 && welcomed)
            {
                var c = body[0];
                if (c < inbox.Length) inbox[c].Enqueue(new Mail(BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(1)), body, 9, body.Length - 9));
                return;
            }
            var r = Wire.Reader(body);
            switch (op)
            {
                case Op.Info when Info == null:
                    var info = ServerInfo.Read(r, out var protocol);
                    if (info == null) { Fail(Fault.NotAServer); l.Close("not a server"); return; }
                    Info = info;
                    if (protocol != Wire.Protocol || info.Mod != ticket.Mod) { Fail(Fault.Refused, Refusal.Mod, info.Mod); l.Close("other mod version"); return; }
                    if (info.Version != ticket.Version) { Fail(Fault.Refused, Refusal.Version, info.Version); l.Close("other game version"); return; }
                    if (info.Password && string.IsNullOrEmpty(ticket.Password)) { Fail(Fault.Refused, Refusal.Password); l.Close("password missing"); return; }
                    l.MaxFrame = Wire.MaxFrame;
                    l.Send(Wire.Pack(Op.Login, w =>
                    {
                        w.Write(Wire.Protocol); w.Write(ticket.Mod); w.Write(ticket.Version); w.Write(ticket.Id); w.Write(ticket.Name ?? "");
                        var proof = info.Password ? Wire.PasswordProof(Wire.PasswordKey(ticket.Password, info.Owner), info.Nonce, ticket.Id) : Array.Empty<byte>();
                        w.Write((byte)proof.Length); w.Write(proof);
                        var key = Wire.PlayerKey(ticket.Secret, info.Owner);
                        w.Write((byte)key.Length); w.Write(key);
                    }));
                    break;
                case Op.Reject when !welcomed:
                    var why = (Refusal)r.ReadByte();
                    Fail(Fault.Refused, why, Wire.Clean(r.ReadString(), 200));
                    l.Close("refused");
                    break;
                case Op.Welcome when !welcomed && Info != null:
                    token = r.ReadUInt64();
                    welcomed = answered = true;
                    Main.Enqueue(() => OnWelcome(r));
                    new Thread(Datagrams) { IsBackground = true, Name = "Server UDP" }.Start();
                    break;
                case Op.Pings:
                    for (int i = 0, n = r.ReadByte(); i < n; i++) { var id = r.ReadUInt64(); pings[id] = r.ReadInt16(); }
                    break;
                case Op.Bye:
                    l.Close("!" + Wire.Clean(r.ReadString(), 200));
                    break;
                default:
                    if (welcomed) Main.Enqueue(() => OnNews(op, r));
                    break;
            }
        }
        catch (Exception e) when (e is IOException or FormatException or ArgumentException) { l.Close("unreadable message"); }
    }

    private void Lost(Link l)
    {
        if (stopped) return;
        if (!welcomed) { Fail(Info == null ? Fault.NotAServer : Fault.Lost, Refusal.Text, l.Reason); return; }
        try { udp?.Dispose(); } catch { }
        Main.Enqueue(() => OnLost(l.Reason));
    }

    // ---- Spielnachrichten ----

    public bool Send(ulong to, byte channel, ReadOnlySpan<byte> data, bool reliable)
    {
        if (!welcomed || link.Closed) return false;
        if (!reliable)
        {
            if (UdpAlive && data.Length <= Wire.MaxDatagram)
            {
                try { udp.SendTo(Gram.Game(token, channel, to, data), remote); return true; } catch { }
            }
            if (link.Pending > (data.Length > Wire.MaxDatagram ? 512 : 64) * 1024) return true;
        }
        return link.Send(Wire.PackGame(channel, to, data));
    }

    public bool TryTake(int channel, out Mail mail) { mail = default; return channel < inbox.Length && inbox[channel].TryDequeue(out mail); }

    public void SendMemberData(string key, string value) => link?.Send(Wire.Pack(Op.MemberData, w => { w.Write(key); w.Write(value ?? ""); }));

    private void Datagrams()
    {
        try
        {
            udp = Wire.Udp(remote.AddressFamily);
            udp.Bind(new IPEndPoint(remote.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        }
        catch { return; } // dann eben alles ueber TCP
        new Thread(() =>
        {
            while (!stopped && !link.Closed)
            {
                var p = Gram.Make(Gram.Ping, token, 8);
                BinaryPrimitives.WriteInt64LittleEndian(p.AsSpan(Gram.Head), Environment.TickCount64);
                try { udp.SendTo(p, remote); } catch (ObjectDisposedException) { return; } catch { }
                Thread.Sleep(UdpAlive ? 2000 : 700);
            }
        }) { IsBackground = true, Name = "Server UDP keepalive" }.Start();
        var b = new byte[2048];
        EndPoint any = new IPEndPoint(remote.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!stopped && !link.Closed)
        {
            int n;
            var from = any;
            try { n = udp.ReceiveFrom(b, ref from); }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { if (stopped || link.Closed) return; continue; }
            if (!Gram.Read(b, n, out var kind, out var t) || t != token) continue;
            Interlocked.Exchange(ref udpHeard, Environment.TickCount64);
            if (kind == Gram.Pong && n == Gram.Head + 8)
            {
                var ms = (int)(Environment.TickCount64 - BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(Gram.Head)));
                if (ms is >= 0 and < 30000) udpRtt = udpRtt < 0 ? ms : (udpRtt * 3 + ms + 2) / 4;
            }
            else if (kind == Gram.Data && n > Gram.DataHead && b[Gram.Head] < inbox.Length)
                inbox[b[Gram.Head]].Enqueue(new Mail(BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(Gram.Head + 1)), b[Gram.DataHead..n], 0, n - Gram.DataHead));
        }
    }

    public void Dispose()
    {
        if (stopped) return;
        stopped = true;
        link?.Finish(Wire.Pack(Op.Bye, w => w.Write("")));
        try { udp?.Dispose(); } catch { }
    }

    // ---- Auskunft fuer die Serverliste ----

    internal readonly struct Answer { public readonly ServerInfo Info; public readonly int Ping; public readonly Fault Fault; public readonly ushort Protocol;
        public Answer(ServerInfo i, int ping, Fault f, ushort protocol) { Info = i; Ping = ping; Fault = f; Protocol = protocol; } }

    public static Task<Answer> Ask(string host, int port, int timeoutMs = 4000) => Task.Factory.StartNew(() =>
    {
        try
        {
            using var s = Reach(host, port, timeoutMs, out var fault);
            if (s == null) return new Answer(null, -1, fault, 0);
            s.NoDelay = true; s.ReceiveTimeout = s.SendTimeout = timeoutMs;
            var at = System.Diagnostics.Stopwatch.StartNew();
            s.Send(Wire.Pack(Op.Hello, w => w.Write(Wire.Magic)));
            using var n = new NetworkStream(s, false);
            var end = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < end)
            {
                var head = Exactly(n, 5);
                var ping = (int)at.ElapsedMilliseconds;
                var size = BinaryPrimitives.ReadInt32LittleEndian(head) - 1;
                if (size is < 0 or > Wire.MaxFrameBeforeLogin) break;
                var body = Exactly(n, size);
                if ((Op)head[4] != Op.Info) continue;
                var i = ServerInfo.Read(Wire.Reader(body), out var protocol);
                return i == null ? new Answer(null, -1, Fault.NotAServer, 0) : new Answer(i, Math.Max(1, ping), Fault.None, protocol);
            }
        }
        catch { }
        return new Answer(null, -1, Fault.NotAServer, 0);
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static byte[] Exactly(Stream s, int n)
    {
        var b = new byte[n];
        for (var at = 0; at < n;) { var g = s.Read(b, at, n - at); if (g <= 0) throw new EndOfStreamException(); at += g; }
        return b;
    }

    /// <summary>Server im eigenen Netz: eine Rundfrage, jeder Server antwortet selbst.</summary>
    public static Task<List<(string host, int port, ServerInfo info)>> Seek(int port, int waitMs = 1200) => Task.Factory.StartNew(() =>
    {
        var found = new List<(string, int, ServerInfo)>();
        try
        {
            using var s = Wire.Udp(AddressFamily.InterNetwork);
            s.EnableBroadcast = true;
            s.Bind(new IPEndPoint(IPAddress.Any, 0));
            s.ReceiveTimeout = 200;
            var nonce = BitConverter.ToUInt64(Wire.Random(8));
            var q = Gram.Make(Gram.Seek, nonce, Gram.SeekSize - Gram.Head);
            BinaryPrimitives.WriteUInt32LittleEndian(q.AsSpan(Gram.Head), Wire.Magic);
            foreach (var to in Broadcasts()) try { s.SendTo(q, new IPEndPoint(to, port)); } catch { }
            var b = new byte[2048];
            for (var end = Environment.TickCount64 + waitMs; Environment.TickCount64 < end;)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = s.ReceiveFrom(b, ref from); } catch (SocketException) { continue; }
                if (!Gram.Read(b, n, out var kind, out var t) || kind != Gram.Found || t != nonce) continue;
                try
                {
                    var r = Wire.Reader(b[Gram.Head..n]);
                    var p = r.ReadUInt16();
                    var i = ServerInfo.Read(r, out _);
                    if (i == null) continue;
                    if (!found.Any(f => f.Item3.Room == i.Room)) found.Add((((IPEndPoint)from).Address.ToString(), p, i));
                }
                catch (IOException) { }
            }
        }
        catch { }
        return found;
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static IEnumerable<IPAddress> Broadcasts()
    {
        yield return IPAddress.Broadcast;
        yield return IPAddress.Loopback;
        var more = new List<IPAddress>();
        try
        {
            foreach (var i in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (i.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var a in i.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a.Address)) continue;
                    byte[] ip = a.Address.GetAddressBytes(), mask = a.IPv4Mask.GetAddressBytes();
                    if (mask.All(m => m == 0)) continue;
                    more.Add(new IPAddress(ip.Select((x, k) => (byte)(x | ~mask[k])).ToArray()));
                }
            }
        }
        catch { }
        foreach (var m in more.Distinct()) yield return m;
    }
}
