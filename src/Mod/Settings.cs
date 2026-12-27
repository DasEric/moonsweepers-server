using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using MoonCleaners;

namespace MoonDedicated;

/// <summary>Einstellungen des Servers aus server.cfg ("name = wert", # leitet einen Kommentar ein). Umgebungsvariablen MOON_NAME usw. gehen vor.</summary>
internal static class Settings
{
    /// <summary>Das Spiel verschickt Positionen 15-mal je Sekunde, und Physik laeuft ohnehin mit fester Rate. Mehr Bilder als das Doppelte kosten nur Rechenzeit.</summary>
    private const int MostFps = 30;

    public static string Root = "", Data = "";

    public static string Name = "Moon Sweepers Server", Password = "", Description = "", World = "Server", Bind = "";
    public static int Port = Wire.DefaultPort, MaxPlayers = 8, SaveMinutes = 5, Fps = MostFps, IdleFps = 15, BackupHours = 6, BackupKeep = 10;
    public static bool Trusted = true, PauseWhenEmpty = true, Debug;
    public static ulong WorldOwner;
    public static MoonPlayMode Mode = MoonPlayMode.Normal;
    public static MoonDifficulty Difficulty = MoonDifficulty.Standard;
    public static MoonSize Size = MoonSize.Normal;

    private static readonly Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);

    public static void Read(string file)
    {
        file = Path.GetFullPath(file);
        Root = Path.GetDirectoryName(file) ?? ".";
        Data = Path.Combine(Root, "data");
        if (File.Exists(file))
            foreach (var raw in File.ReadAllLines(file, Encoding.UTF8))
            {
                var line = raw.Trim();
                var eq = line.IndexOf('=');
                if (line.Length == 0 || line[0] is '#' or ';' || eq < 1) continue;
                values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        var language = Get("language").ToLowerInvariant();
        if (language == "") language = (Environment.GetEnvironmentVariable("MOON_SYSTEM_LANGUAGE") ?? "").ToLowerInvariant();
        Text.German = language is "de" or "german" or "deutsch";
        if (!File.Exists(file)) Plugin.L.LogWarning(Text.S($"{file} fehlt, es gelten die Voreinstellungen", $"{file} is missing, using defaults"));

        Name = Or(Wire.Clean(Get("name"), 48), Name);
        Password = Get("password");
        Description = Wire.Clean(Get("description"), 120);
        World = Or(Wire.Clean(Get("world"), 32), World);
        Bind = Get("bind");
        Port = Number("port", Port, 1, 65535);
        MaxPlayers = Number("max_players", MaxPlayers, 1, 15); // der Server selbst belegt einen der 16 Plaetze des Spiels
        SaveMinutes = Number("save_minutes", SaveMinutes, 1, 120);
        BackupHours = Number("backup_hours", BackupHours, 1, 720);
        BackupKeep = Number("backup_keep", BackupKeep, 0, 1000);
        Fps = Math.Min(MostFps, Number("fps", Fps, 15, 240)); // bis 1.1.1 stand in jeder server.cfg 60
        IdleFps = Math.Min(MostFps, Number("idle_fps", IdleFps, 5, 240));
        PauseWhenEmpty = Choice("pause_when_empty", PauseWhenEmpty, ("yes", true), ("no", false), ("true", true), ("false", false), ("1", true), ("0", false));
        Debug = Choice("debug", Debug, ("yes", true), ("no", false), ("true", true), ("false", false), ("1", true), ("0", false));
        Trusted = Choice("new_players", Trusted, ("trusted", true), ("restricted", false));
        Mode = Choice("mode", Mode, ("normal", MoonPlayMode.Normal), ("grind", MoonPlayMode.Grind), ("creative", MoonPlayMode.Creative));
        Difficulty = Choice("difficulty", Difficulty, ("relaxed", MoonDifficulty.Relaxed), ("standard", MoonDifficulty.Standard), ("challenging", MoonDifficulty.Challenging));
        Size = Choice("size", Size, ("small", MoonSize.Easy), ("medium", MoonSize.Normal), ("large", MoonSize.Hard));
        if (Get("world_owner") is { Length: > 0 } o && !Takeover.TrySteamId(o, out WorldOwner))
            Plugin.L.LogWarning(Text.S($"world_owner = {o} ist keine SteamID64 (17 Ziffern, beginnt mit 7656)", $"world_owner = {o} is not a SteamID64 (17 digits, starts with 7656)"));
        Directory.CreateDirectory(Data);
    }

    private static string Or(string v, string fallback) => string.IsNullOrWhiteSpace(v) ? fallback : v;

    private static string Get(string key)
    {
        var v = Environment.GetEnvironmentVariable("MOON_" + key.ToUpperInvariant());
        if (string.IsNullOrEmpty(v) && !values.TryGetValue(key, out v)) return ""; // leere Variablen zaehlen nicht, sonst stuende ein Server mit Passwort in server.cfg offen
        return v.Trim();
    }

    private static int Number(string key, int fallback, int min, int max)
    {
        var v = Get(key);
        if (v == "") return fallback;
        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max) return n;
        Plugin.L.LogWarning(Text.S($"{key} = {v} geht nicht (erlaubt: {min} bis {max}), es gilt {fallback}", $"{key} = {v} is not valid (allowed: {min} to {max}), using {fallback}"));
        return fallback;
    }

    private static T Choice<T>(string key, T fallback, params (string name, T value)[] list)
    {
        var v = Get(key);
        if (v == "") return fallback;
        foreach (var (name, value) in list) if (string.Equals(name, v, StringComparison.OrdinalIgnoreCase)) return value;
        Plugin.L.LogWarning(Text.S($"{key} = {v} kenne ich nicht. Möglich: ", $"{key} = {v} is unknown. Possible: ") + string.Join(", ", list.Select(l => l.name)));
        return fallback;
    }

    /// <summary>Bleibende Nummer dieses Servers. Daran haengen Passwortbeweis und Spielerkennzeichen.</summary>
    public static ulong Identity()
    {
        var file = Path.Combine(Data, "server.id");
        if (File.Exists(file) && ulong.TryParse(File.ReadAllText(file).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) && id != 0) return id & 0xFFFFFFFFFFFF;
        id = BitConverter.ToUInt64(Wire.Random(8)) & 0xFFFFFFFFFFFF | 1;
        File.WriteAllText(file, id.ToString("X12"));
        return id;
    }

    // ---- Spieler ----

    public static string ClientFolder => Path.Combine(BepInEx.Paths.ConfigPath, "MoonDedicated");
    private static byte[] secret;

    /// <summary>Zufaelliges Geheimnis dieser Installation. Server sehen nur ein daraus abgeleitetes, eigenes Kennzeichen.</summary>
    public static byte[] Secret()
    {
        if (secret != null) return secret;
        var file = Path.Combine(ClientFolder, "identity.key");
        try { if (File.Exists(file)) { var b = Convert.FromBase64String(File.ReadAllText(file).Trim()); if (b.Length == 32) return secret = b; } }
        catch (Exception e) { Plugin.L.LogWarning("identity.key is unreadable, creating a new one: " + e.Message); }
        Directory.CreateDirectory(ClientFolder);
        secret = Wire.Random(32);
        File.WriteAllText(file, Convert.ToBase64String(secret));
        return secret;
    }

    // Gemerkte Passwoerter verschluesselt Windows selbst; lesen kann sie nur derselbe Benutzer auf demselben PC.

    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptProtectData(ref Blob input, IntPtr name, IntPtr extra, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref Blob input, IntPtr name, IntPtr extra, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr p);

    private static byte[] Crypt(byte[] data, bool protect)
    {
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = pin.AddrOfPinnedObject() };
            const int NoWindows = 1;
            if (!(protect ? CryptProtectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoWindows, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoWindows, out output))) return null;
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            LocalFree(output.Data);
            return result;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
        finally { pin.Free(); }
    }

    public static string Hide(string password)
    {
        if (string.IsNullOrEmpty(password)) return "";
        var b = Crypt(Encoding.UTF8.GetBytes(password), true);
        return b == null ? "" : Convert.ToBase64String(b);
    }

    public static string Reveal(string hidden)
    {
        if (string.IsNullOrEmpty(hidden)) return "";
        try { var b = Crypt(Convert.FromBase64String(hidden), false); return b == null ? "" : Encoding.UTF8.GetString(b); }
        catch (FormatException) { return ""; }
    }
}
