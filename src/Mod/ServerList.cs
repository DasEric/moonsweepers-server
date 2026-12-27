using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MoonDedicated;

/// <summary>Ein Server, wie ihn die Liste im Spiel zeigt.</summary>
internal sealed class ServerEntry
{
    public string Host = "", Name = "", Password = "";
    public int Port;
    public bool Saved, Lan, NeedsPassword;
    public ulong Id;
    public ServerInfo Info;
    public int Ping = -1;
    public Fault Fault;
    public ushort Protocol;
    public bool Asked;
    public Task<ClientNet.Answer> Asking;
    public string Address => Wire.Show(Host, Port);
    public bool Online => Info != null;
}

/// <summary>Gespeicherte und im eigenen Netz gefundene Server samt ihrem aktuellen Stand.</summary>
internal static class ServerList
{
    public static readonly List<ServerEntry> All = new();
    public static event Action Changed;
    private static bool loaded;
    private static Task<List<(string host, int port, ServerInfo info)>> seeking;

    private static string File_ => Path.Combine(Settings.ClientFolder, "servers.txt");

    public static ServerEntry ById(ulong id) => All.FirstOrDefault(e => e.Id == id);

    /// <summary>Nummer fuer die Liste des Spiels; unterscheidet nur Adressen, der Server hat seine eigene.</summary>
    private static ulong IdOf(string host, int port)
    {
        ulong h = 14695981039346656037;
        foreach (var c in Encoding.UTF8.GetBytes(host.ToLowerInvariant() + "|" + port)) h = (h ^ c) * 1099511628211;
        return Room.MakeId(h ^ h >> 48);
    }

    public static void Load()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            if (!File.Exists(File_)) return;
            foreach (var line in File.ReadAllLines(File_, Encoding.UTF8))
            {
                var p = line.Split('\t');
                if (p.Length < 1 || !Wire.TryAddress(p[0], out var host, out var port)) continue;
                var e = Get(host, port);
                e.Saved = true;
                e.Name = p.Length > 1 ? Wire.Clean(p[1], 64) : "";
                e.Password = p.Length > 2 ? Settings.Reveal(p[2]) : "";
            }
        }
        catch (Exception e) { Plugin.L.LogError("servers.txt: " + e.Message); }
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Settings.ClientFolder);
            File.WriteAllLines(File_, All.Where(e => e.Saved).Select(e => $"{Wire.Show(e.Host, e.Port)}\t{e.Info?.Name ?? e.Name}\t{Settings.Hide(e.Password)}"), Encoding.UTF8);
        }
        catch (Exception e) { Plugin.L.LogError("servers.txt: " + e.Message); }
    }

    public static ServerEntry Get(string host, int port)
    {
        var id = IdOf(host, port);
        var e = ById(id);
        if (e == null) All.Add(e = new ServerEntry { Host = host, Port = port, Id = id });
        return e;
    }

    public static ServerEntry Add(string host, int port, string password)
    {
        Load();
        var e = Get(host, port);
        e.Saved = true;
        if (password != "") e.Password = password;
        Save();
        Ask(e);
        Changed?.Invoke();
        return e;
    }

    public static void Remove(ServerEntry e)
    {
        e.Saved = false;
        if (!e.Lan) All.Remove(e);
        Save();
        Changed?.Invoke();
    }

    /// <summary>Beigetreten: Wer sich verbunden hat, will den Server beim naechsten Mal wiederfinden.</summary>
    public static void Joined(ServerEntry e)
    {
        e.Info = Room.Client?.Info ?? e.Info;
        if (!e.Lan) e.Saved = true;
        Save();
        Changed?.Invoke();
    }

    public static void Refresh()
    {
        Load();
        // Direkt eingetippte Adressen, zu denen es nie zum Beitritt kam, bleiben nur bis zum naechsten Aktualisieren.
        All.RemoveAll(e => !e.Saved && !e.Lan && e.Asking == null && (e != Join.Target || !MoonCleaners.MoonSteamLobby.Busy));
        foreach (var e in All) Ask(e);
        seeking ??= ClientNet.Seek(Wire.DefaultPort);
    }

    private static void Ask(ServerEntry e) => e.Asking ??= ClientNet.Ask(e.Host, e.Port);

    /// <summary>Jedes Bild: fertige Antworten einsammeln.</summary>
    public static void Pump()
    {
        var changed = false;
        foreach (var e in All)
        {
            if (e.Asking == null || !e.Asking.IsCompleted) continue;
            var a = e.Asking.Result;
            e.Asking = null; e.Asked = true; e.Info = a.Info; e.Ping = a.Ping; e.Fault = a.Fault; e.Protocol = a.Protocol;
            if (a.Info != null) { e.NeedsPassword = a.Info.Password; if (e.Name != a.Info.Name) { e.Name = a.Info.Name; if (e.Saved) Save(); } }
            changed = true;
        }
        if (seeking != null && seeking.IsCompleted)
        {
            var found = seeking.Result;
            seeking = null;
            foreach (var e in All.Where(e => e.Lan).ToArray())
                if (!found.Any(f => f.host == e.Host && f.port == e.Port)) { e.Lan = false; if (!e.Saved) All.Remove(e); changed = true; }
            foreach (var (host, port, info) in found)
            {
                // Schon unter anderer Adresse in der Liste (gespeichert als Name oder ueber das Internet)?
                if (All.Any(e => e.Info?.Room == info.Room && !(e.Host == host && e.Port == port))) continue;
                var n = Get(host, port);
                if (!n.Lan) changed = true;
                n.Lan = true;
                Ask(n);
            }
        }
        if (changed) Changed?.Invoke();
    }
}
