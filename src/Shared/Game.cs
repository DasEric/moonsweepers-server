// Finds the folder of Moon Sweepers. Shared by MoonServer.exe and the installer.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

static class Game
{
    public const string AppId = "5335510";
    public const string Folder = "Moon Sweepers";
    public const string Exe = "MoonSweepers.exe";

    static bool Is(string p) { return File.Exists(Path.Combine(p, Exe)) && File.Exists(Path.Combine(p, "GameAssembly.dll")); }

    // takes the game folder, a folder in it or the folder above; returns the game folder or null
    public static string Normalize(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return null;
        try
        {
            p = Path.GetFullPath(p.Trim().Trim('"'));
            if (File.Exists(p)) p = Path.GetDirectoryName(p);
            for (string q = p; q != null; q = Path.GetDirectoryName(q)) if (Is(q)) return q;
            foreach (string sub in new[] { Folder, Path.Combine("common", Folder), Path.Combine("steamapps", "common", Folder) })
                if (Is(Path.Combine(p, sub))) return Path.Combine(p, sub);
        }
        catch (Exception) { }
        return null;
    }

    static string Reg(RegistryKey root, string key, string name)
    {
        try { using (RegistryKey k = root.OpenSubKey(key)) return k == null ? null : k.GetValue(name) as string; }
        catch (Exception) { return null; }
    }

    public static string Find()
    {
        var steam = new List<string>();
        Action<string> addSteam = delegate(string s) { if (!string.IsNullOrEmpty(s)) steam.Add(s.Replace('/', '\\')); };
        addSteam(Reg(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"));
        addSteam(Reg(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"));
        addSteam(Reg(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"));

        var tries = new List<string>();
        foreach (string un in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App " + AppId, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Steam App " + AppId })
            tries.Add(Reg(Registry.LocalMachine, un, "InstallLocation"));
        foreach (string s in steam.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            tries.Add(s);
            foreach (string vdf in new[] { @"steamapps\libraryfolders.vdf", @"config\libraryfolders.vdf" })
            {
                try
                {
                    string f = Path.Combine(s, vdf);
                    if (!File.Exists(f)) continue;
                    foreach (Match m in Regex.Matches(File.ReadAllText(f), "\"(?:path|\\d+)\"\\s+\"([^\"]+)\"")) tries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                }
                catch (Exception) { }
            }
        }
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed) continue;
            foreach (string s in new[] { "SteamLibrary", "Steam", @"Program Files (x86)\Steam", @"Program Files\Steam", @"Games\Steam", @"Games\SteamLibrary", "Games", "Spiele", "" })
                tries.Add(Path.Combine(d.RootDirectory.FullName, s));
        }
        foreach (string t in tries) if (t != null && t.Contains(":")) { string g = Normalize(t); if (g != null) return g; }
        return null;
    }

    // Is the game running from this folder? (If Windows doesn't tell where a process comes from: yes.)
    public static bool Running(string game)
    {
        foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe)))
        {
            try { if (p.MainModule.FileName.StartsWith(game.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true; }
            catch (Exception) { return true; }
        }
        return false;
    }
}
