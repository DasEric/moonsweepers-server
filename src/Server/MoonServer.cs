// MoonServer.exe: sets up the dedicated server for Moon Sweepers, starts it and keeps it running.
// Build: see build.ps1. Only needs the .NET Framework that comes with Windows 10/11.
//
//   MoonServer.exe            start the server (sets everything up the first time)
//   MoonServer.exe import     bring one of your own worlds to the server
//   MoonServer.exe help       overview
//   Options: --game "folder"  game folder, if it isn't found
//            --yes            ask nothing, use the defaults
//            --saves "folder", --steam <id>, --world "name"   answers for "import"
//
// The game folder and your saves are only read. Everything else is next to this file: game, data, import, backups, mods, logs, server.cfg.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

[assembly: AssemblyTitle("Moon Sweepers Dedicated Server")]
[assembly: AssemblyProduct("Moon Dedicated")]
[assembly: AssemblyCompany("DasEric")]
[assembly: AssemblyCopyright("© 2026 DasEric, github.com/DasEric/moonsweepers-server")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.6.2")] // otherwise paths longer than 260 characters are blocked

class Problem : Exception { public Problem(string m) : base(m) { } }

static class Program
{
    static readonly string Root = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
    static readonly string Copy = Path.Combine(Root, "game"), Data = Path.Combine(Root, "data"), Logs = Path.Combine(Root, "logs"), Cfg = Path.Combine(Root, "server.cfg");
    static readonly string State = Path.Combine(Copy, "moonserver.txt");
    const string Studio = "DragDropGames", Own = "MoonDedicated"; // same length: the name is replaced in place in the copy
    static readonly object gate = new object();
    static bool quiet;
    static readonly Dictionary<string, string> opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); Console.Title = "Moon Sweepers Server"; } catch (Exception) { }
        string verb = "";
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].TrimStart('-', '/').ToLowerInvariant();
            string name = a == "game" || a == "spiel" ? "game" : a == "saves" || a == "spielstand" ? "saves" : a == "steam" ? "steam" : a == "world" || a == "welt" ? "world" : null;
            if (a == "yes" || a == "ja") quiet = true;
            else if (name != null && args[i].StartsWith("-") && i + 1 < args.Length) opt[name] = args[++i];
            else verb = a;
        }
        if (Console.IsInputRedirected) quiet = true;
        int code;
        try
        {
            if (verb == "help" || verb == "hilfe" || verb == "?") { Help(); return 0; }
            if (Game.Normalize(Root) != null && !Root.StartsWith(Copy, StringComparison.OrdinalIgnoreCase)) throw new Problem(L.S("Bitte einen eigenen Ordner nehmen, nicht den Spielordner. Diese Datei zum Beispiel nach C:\\MoonServer verschieben.", "Please use a folder of its own, not the game folder. For example, move this file to C:\\MoonServer."));
            // The files of a world have very long names, and the game itself can't handle more than 260 characters.
            if (Root.Length > 70) throw new Problem(L.S("Der Pfad dieses Ordners ist zu lang (" + Root.Length + " Zeichen, höchstens 70). Bitte zum Beispiel nach C:\\MoonServer verschieben.", "The path of this folder is too long (" + Root.Length + " characters, 70 at most). For example, move it to C:\\MoonServer."));
            Directory.CreateDirectory(Logs);
            try { Lock(); }
            catch (IOException) { throw new Problem(L.S("Der Server aus diesem Ordner läuft schon.", "The server in this folder is already running.")); }
            if (verb == "import" || verb == "world" || verb == "welt") code = World();
            else if (verb == "") { if (!Update(false, out code)) { Prepare(); Config(); code = Run(); } }
            else throw new Problem("\"" + verb + "\": " + L.S("kenne ich nicht. MoonServer.exe hilfe zeigt alles.", "unknown. MoonServer.exe help shows everything."));
        }
        catch (Problem p) { Say(L.S("FEHLER  ", "ERROR  ") + p.Message); code = 1; }
        catch (Exception e) { Say(L.S("FEHLER  ", "ERROR  ") + e.Message); Log(e.ToString()); code = 1; }
        finally { if (only != null) only.Dispose(); }
        if (!quiet && code != 0) { Console.WriteLine(); Console.Write(L.S("Eingabetaste schließt das Fenster.", "Press Enter to close this window.")); Console.ReadLine(); }
        return code;
    }

    static FileStream only;
    static void Lock() { only = new FileStream(Path.Combine(Root, "server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 8, FileOptions.DeleteOnClose); }

    static void Help()
    {
        Console.WriteLine(L.S(
            "MoonServer.exe            Server starten (richtet beim ersten Mal alles ein)\nMoonServer.exe import     eine eigene Welt auf den Server bringen\n--game \"Ordner\"           Spielordner, falls er nicht gefunden wird\n--yes                     keine Fragen stellen, Vorgaben nehmen",
            "MoonServer.exe            start the server (sets everything up the first time)\nMoonServer.exe import     bring one of your own worlds to the server\n--game \"folder\"           game folder, if it isn't found\n--yes                     ask nothing, use the defaults"));
    }

    static void Log(string line)
    {
        try { Directory.CreateDirectory(Logs); lock (gate) File.AppendAllText(Path.Combine(Logs, "server-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log"), line + "\r\n", new UTF8Encoding(false)); }
        catch (Exception) { }
    }

    static void Say(string line)
    {
        try { Console.WriteLine(line); } catch (Exception) { }
        Log(line);
    }

    static string Ask(string question, string preset)
    {
        if (quiet) return preset;
        Console.Write(question + (preset == "" ? ": " : " [" + preset + "]: "));
        string a = Console.ReadLine();
        return string.IsNullOrWhiteSpace(a) ? preset : a.Trim();
    }

    // ---- Updates ----

    const int Outdated = 43; // the server stops with this code when nobody is online and there is a new version
    static bool failed;      // don't stop the server again for an update that doesn't work

    static bool Updating { get { return !failed && !Regex.IsMatch(Get("auto_update", "yes"), "^(no|nein|false|off|aus|0)$", RegexOptions.IgnoreCase); } }

    // Replaces this file with the newest release and runs it. Returns false if everything stays as it is; without internet the server simply starts.
    static bool Update(bool running, out int code)
    {
        code = 0;
        string me = Assembly.GetExecutingAssembly().Location, fresh = me + ".new", old = null;
        foreach (string f in Directory.GetFiles(Root, Path.GetFileName(me) + ".old*")) try { File.Delete(f); } catch (Exception) { } // left over from the last update
        if (!Updating || !running && Environment.GetEnvironmentVariable("MOON_UPDATED") == "1") return false;
        Process p;
        try
        {
            Release r = Release.Latest("MoonServer.exe");
            if (r == null || r.Version <= Release.Own) return false;
            Say(L.S("Neue Version " + r.Version + " gefunden (bisher " + Release.Own + "), wird geladen ...", "New version " + r.Version + " found (this is " + Release.Own + "), downloading ..."));
            r.Download(fresh);
            Version got = AssemblyName.GetAssemblyName(fresh).Version;
            if (new Version(got.Major, got.Minor, got.Build) != r.Version) throw new InvalidDataException(L.S("Der Download ist nicht Version ", "The download is not version ") + r.Version);
            for (int i = 0; File.Exists(old = me + ".old" + (i == 0 ? "" : i.ToString())); i++) { }
            File.Move(me, old); // Windows allows renaming a running program, but not replacing it
            try
            {
                File.Move(fresh, me);
                only.Dispose();
                // This program waits, so that the window, the console and whoever started it notice nothing.
                var info = new ProcessStartInfo(me, string.Join(" ", Environment.GetCommandLineArgs().Skip(1).Select(Quote))) { UseShellExecute = false, RedirectStandardInput = running };
                info.EnvironmentVariables["MOON_UPDATED"] = "1";
                if (!running) SetConsoleCtrlHandler(ctrl = delegate { return true; }, true);
                p = Process.Start(info);
            }
            catch (Exception)
            {
                if (File.Exists(me)) File.Delete(me);
                File.Move(old, me);
                Lock();
                throw;
            }
        }
        catch (Exception e)
        {
            failed = true;
            try { File.Delete(fresh); } catch (Exception) { }
            Say(L.S("Kein Update möglich, weiter mit Version " + Release.Own + ": ", "No update possible, continuing with version " + Release.Own + ": ") + e.Message);
            return false;
        }
        if (running) server = p; // what is typed here goes to the new program
        p.WaitForExit();
        code = p.ExitCode;
        quiet = true;
        return true;
    }

    static string Quote(string a) { return a != "" && a.IndexOfAny(new[] { ' ', '"' }) < 0 ? a : "\"" + Regex.Replace(a.Replace("\"", "\\\""), @"(\\+)$", "$1$1") + "\""; }

    // ---- Copy of the game ----

    // Everything mods put into the real game folder stays there. The server gets its own mod loader.
    static bool Skip(string rel)
    {
        string top = rel.Split('\\')[0].ToLowerInvariant();
        return top == "bepinex" || top == "dotnet" || top == "winhttp.dll" || top.StartsWith("winhttp.dll.") || top == "doorstop_config.ini" || top == ".doorstop_version" || top == "changelog.txt" || top == "moonserver.txt";
    }

    static string Stamp(string game)
    {
        return string.Join(" ", new[] { "GameAssembly.dll", @"MoonSweepers_Data\globalgamemanagers", @"MoonSweepers_Data\il2cpp_data\Metadata\global-metadata.dat" }.Select(delegate(string f)
        {
            var i = new FileInfo(Path.Combine(game, f));
            return i.Exists ? i.Length + ":" + i.LastWriteTimeUtc.Ticks : "-";
        }));
    }

    static void Prepare()
    {
        string[] state = File.Exists(State) ? File.ReadAllLines(State) : new string[0];
        Func<int, string> old = delegate(int i) { return i < state.Length ? state[i] : ""; };
        string source = opt.ContainsKey("game") ? Game.Normalize(opt["game"]) : Game.Normalize(old(0)) ?? Game.Find();
        if (opt.ContainsKey("game") && source == null) throw new Problem(L.S("Dort liegt kein Moon Sweepers: ", "Moon Sweepers isn't in ") + opt["game"]);
        if (source != null && source.Equals(Copy, StringComparison.OrdinalIgnoreCase)) source = null;
        bool have = File.Exists(Path.Combine(Copy, Game.Exe)) && old(1) != "";
        if (source == null && !have)
        {
            source = Game.Normalize(Ask(L.S("Moon Sweepers nicht gefunden. In welchem Ordner liegt das Spiel?", "Moon Sweepers not found. In which folder is the game?"), ""));
            if (source == null) throw new Problem(L.S("Ohne installiertes Spiel geht es nicht. Mit --game \"Ordner\" lässt sich der Spielordner angeben.", "The game has to be installed. Use --game \"folder\" to tell where it is."));
        }
        string stamp = source != null ? Stamp(source) : old(1);
        bool fresh = source != null && (!have || stamp != old(1));
        if (fresh)
        {
            Say(have ? L.S("Das Spiel wurde aktualisiert, die Kopie des Servers wird angepasst ...", "The game was updated, updating the server's copy ...") : L.S("Der Server bekommt eine eigene Kopie des Spiels, das Original bleibt unverändert ...", "The server gets its own copy of the game, the original stays unchanged ..."));
            Say(L.S("  von  ", "  from ") + source);
            Say(L.S("  nach ", "  to   ") + Copy);
            Directory.CreateDirectory(Copy);
            File.Delete(State); // only a complete copy counts
            Mirror(source);
            Rename();
        }
        string mine = Payload(false);
        if (fresh || old(2) != mine)
        {
            Payload(true);
            Say(L.S("Mod-Lader und Server-Mod sind eingerichtet.", "Mod loader and server mod are set up."));
        }
        if (fresh) Reuse(source);
        Mods();
        File.WriteAllLines(State, new[] { source ?? old(0), stamp, mine });
    }

    static void Mirror(string source)
    {
        var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories).Select(f => f.Substring(source.Length + 1)).Where(f => !Skip(f)).ToArray();
        var todo = files.Where(delegate(string f)
        {
            FileInfo a = new FileInfo(Path.Combine(source, f)), b = new FileInfo(Path.Combine(Copy, f));
            return !b.Exists || a.Length != b.Length || a.LastWriteTimeUtc != b.LastWriteTimeUtc;
        }).ToArray();
        long total = todo.Sum(f => new FileInfo(Path.Combine(source, f)).Length), done = 0;
        long free = new DriveInfo(Path.GetPathRoot(Copy)).AvailableFreeSpace;
        if (free < total + 500L * 1048576) throw new Problem(L.S("Zu wenig Platz auf dem Laufwerk: ", "Not enough disk space: ") + (total / 1048576 + 500) + L.S(" MB nötig, ", " MB needed, ") + free / 1048576 + L.S(" MB frei.", " MB free."));
        int shown = -1;
        foreach (string f in todo)
        {
            string to = Path.Combine(Copy, f);
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Copy(Path.Combine(source, f), to, true);
            File.SetAttributes(to, FileAttributes.Normal);
            done += new FileInfo(to).Length;
            int p = total == 0 ? 100 : (int)(done * 100 / total);
            if (p / 10 != shown / 10 || shown < 0) { shown = p; Say("  " + p + " %"); }
        }
        // Files the game no longer has would get in the way after an update.
        var keep = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        foreach (string f in Directory.GetFiles(Copy, "*", SearchOption.AllDirectories))
        {
            string rel = f.Substring(Copy.Length + 1);
            if (!Skip(rel) && !keep.Contains(rel)) File.Delete(f);
        }
    }

    // Unity stores settings under the name of the studio. With a name of its own, the server never gets in the way of the game.
    static void Rename()
    {
        foreach (string f in new[] { @"MoonSweepers_Data\globalgamemanagers", @"MoonSweepers_Data\app.info" })
        {
            string file = Path.Combine(Copy, f);
            DateTime time = File.GetLastWriteTimeUtc(file);
            byte[] b = File.ReadAllBytes(file), from = Encoding.ASCII.GetBytes(Studio), to = Encoding.ASCII.GetBytes(Own);
            int n = 0;
            for (int i = Array.IndexOf(b, from[0]); i >= 0 && i + from.Length <= b.Length; i = Array.IndexOf(b, from[0], i + 1))
            {
                int k = 0;
                while (k < from.Length && b[i + k] == from[k]) k++;
                if (k == from.Length) { Buffer.BlockCopy(to, 0, b, i, to.Length); n++; }
            }
            if (n == 0 && Encoding.ASCII.GetString(b).IndexOf(Own, StringComparison.Ordinal) < 0)
                throw new Problem(L.S("Das Spiel ist anders aufgebaut als erwartet (" + f + "). Der Server startet nicht, damit er nie in deinen Spielstand schreibt.", "The game is built differently than expected (" + f + "). The server doesn't start, so that it never writes to your saves."));
            File.WriteAllBytes(file, b);
            File.SetLastWriteTimeUtc(file, time);
        }
    }

    // returns the id of the built-in package and unpacks it if wanted
    static string Payload(bool write)
    {
        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
        {
            string id;
            using (var h = SHA256.Create()) id = BitConverter.ToString(h.ComputeHash(s)).Replace("-", "").Substring(0, 16);
            if (!write) return id;
            s.Position = 0;
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
                foreach (ZipArchiveEntry e in zip.Entries)
                {
                    if (e.FullName.EndsWith("/")) continue;
                    string file = Path.Combine(Copy, e.FullName.Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    using (Stream a = e.Open()) using (FileStream b = File.Create(file)) a.CopyTo(b);
                }
            return id;
        }
    }

    // Further mods. The copy is made anew on every start, so an update of the server doesn't lose them.
    static void Mods()
    {
        string from = Path.Combine(Root, "mods"), to = Path.Combine(Copy, @"BepInEx\plugins\mods");
        Directory.CreateDirectory(from);
        if (Directory.Exists(to)) Directory.Delete(to, true);
        foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            string file = Path.Combine(to, f.Substring(from.Length + 1));
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.Copy(f, file, true);
            File.SetAttributes(file, FileAttributes.Normal);
        }
        string names = string.Join(", ", Directory.GetFileSystemEntries(from).Select(Path.GetFileName));
        if (names != "") Say(L.S("Weitere Mods: ", "Additional mods: ") + names);
    }

    // If the game already has a mod loader, there are finished libraries. That saves a minute and the download on the first start.
    // The loader itself checks whether they fit.
    static void Reuse(string source)
    {
        string from = Path.Combine(source, "BepInEx"), to = Path.Combine(Copy, "BepInEx");
        if (!File.Exists(Path.Combine(from, @"interop\assembly-hash.txt")) || !Directory.Exists(Path.Combine(from, "unity-libs"))) return;
        foreach (string d in new[] { "unity-libs", "interop" })
        {
            Directory.CreateDirectory(Path.Combine(to, d));
            foreach (string f in Directory.GetFiles(Path.Combine(from, d))) File.Copy(f, Path.Combine(to, d, Path.GetFileName(f)), true);
        }
    }

    // ---- Settings ----

    static void Config()
    {
        if (File.Exists(Cfg))
        {
            // Files from before 1.1.4 don't have this switch yet.
            if (!Regex.IsMatch(File.ReadAllText(Cfg), @"^[ \t]*auto_update[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                File.AppendAllText(Cfg, "\r\n" + L.S("# Soll sich MoonServer.exe selbst aktualisieren? (yes/no)", "# Should MoonServer.exe update itself? (yes/no)") + "\r\nauto_update = yes\r\n", new UTF8Encoding(false));
            return;
        }
        if (!quiet) { Console.WriteLine(); Console.WriteLine(L.S("Kurz einrichten. Die Eingabetaste nimmt den Vorschlag, ändern geht später in server.cfg.", "Quick setup. Enter takes the suggestion, you can change everything later in server.cfg.")); }
        string name = Ask(L.S("Name des Servers", "Name of the server"), "Moon Sweepers Server"), pass = Ask(L.S("Passwort (leer = keins)", "Password (empty = none)"), ""), max = Ask(L.S("Wie viele Spieler höchstens (1 bis 15)", "Maximum number of players (1 to 15)"), "8");
        int n;
        if (!int.TryParse(max, out n) || n < 1 || n > 15) max = "8";
        string text;
        using (var r = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(L.S("server.de.cfg", "server.cfg")), Encoding.UTF8)) text = r.ReadToEnd();
        Set(ref text, "name", name);
        Set(ref text, "password", pass);
        Set(ref text, "max_players", max);
        File.WriteAllText(Cfg, text, new UTF8Encoding(true));
        Say(L.S("server.cfg angelegt.", "server.cfg created."));
    }

    static void Set(ref string text, string key, string value)
    {
        var line = new Regex("^" + key + @"[ \t]*=[^\r\n]*", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        string neu = key + " = " + value;
        text = line.IsMatch(text) ? line.Replace(text, delegate { return neu; }, 1) : text.TrimEnd() + "\r\n" + neu + "\r\n";
    }

    static string Get(string key, string preset)
    {
        Match m = File.Exists(Cfg) ? Regex.Match(File.ReadAllText(Cfg), "^" + key + @"[ \t]*=[ \t]*([^\r\n]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase) : Match.Empty;
        return m.Success && m.Groups[1].Value.Trim() != "" ? m.Groups[1].Value.Trim() : preset;
    }

    // ---- Running ----

    static Process server;
    static volatile bool wanted;
    delegate bool CtrlHandler(int type);
    static CtrlHandler ctrl;
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(CtrlHandler h, bool add);

    static void Send(string line)
    {
        Process p = server;
        if (p == null) return;
        byte[] b = Encoding.UTF8.GetBytes(line + "\n");
        try { p.StandardInput.BaseStream.Write(b, 0, b.Length); p.StandardInput.BaseStream.Flush(); } catch (Exception) { }
    }

    static bool IsStop(string line)
    {
        string w = line.Trim().TrimStart('/').ToLowerInvariant();
        return w == "stopp" || w == "stop" || w == "beenden" || w == "quit" || w == "exit";
    }

    static int Run()
    {
        foreach (string f in Directory.GetFiles(Logs, "server-*.log")) if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f);
        ctrl = delegate(int type)
        {
            // Ctrl+C, window closed, logging off: save and stop. Windows only gives a few seconds after the window is closed,
            // but the server itself finishes saving without this window.
            wanted = true;
            Send("stop");
            Process p = server;
            if (type != 0 && type != 1 && p != null) try { p.WaitForExit(4500); } catch (Exception) { }
            return true;
        };
        SetConsoleCtrlHandler(ctrl, true);
        new Thread(delegate()
        {
            try
            {
                using (var r = new StreamReader(Console.OpenStandardInput(), Console.IsInputRedirected ? new UTF8Encoding(false) : Console.InputEncoding))
                    for (string line; (line = r.ReadLine()) != null;)
                    {
                        if (line.Trim() == "") continue;
                        Log("> " + line);
                        if (IsStop(line)) wanted = true;
                        Send(line);
                    }
            }
            catch (Exception) { }
        }) { IsBackground = true }.Start();

        for (int fails = 0; ;)
        {
            DateTime began = DateTime.UtcNow;
            int code = Once();
            if (code == Outdated)
            {
                if (wanted || Update(true, out code)) return code;
                failed = true;
                continue;
            }
            if (wanted || code == 0) return code;
            string why = code == 45 ? L.S("Der Port ist schon belegt. Bitte in server.cfg einen anderen eintragen.", "The port is already in use. Please set another one in server.cfg.")
                : code == 20 ? L.S("Der Server-Mod passt nicht zu dieser Spielversion. Es braucht eine neuere MoonServer.exe: ", "The server mod doesn't match this game version. You need a newer MoonServer.exe: ") + "https://github.com/" + Release.Repo + "/releases"
                : code == 10 ? L.S("Diese Welt kann nicht laufen, siehe oben.", "This world can't run, see above.") : null;
            if (why != null) throw new Problem(why);
            fails = (DateTime.UtcNow - began).TotalMinutes > 10 ? 1 : fails + 1;
            if (fails > 3) throw new Problem(L.S("Der Server ist dreimal hintereinander abgestürzt (Code ", "The server crashed three times in a row (code ") + code + "). Logs: " + Logs + ", " + Path.Combine(Copy, @"BepInEx\LogOutput.log"));
            Say(L.S("Der Server ist abgestürzt (Code " + code + "). Neustart in 10 Sekunden ...", "The server crashed (code " + code + "). Restarting in 10 seconds ..."));
            for (int i = 0; i < 100 && !wanted; i++) Thread.Sleep(100);
            if (wanted) return code;
        }
    }

    static int Once()
    {
        var info = new ProcessStartInfo(Path.Combine(Copy, Game.Exe),
            "-batchmode -force-driver-type-warp -screen-width 320 -screen-height 180 -logFile \"" + Path.Combine(Logs, "unity.log") + "\" -moondedicated \"" + Cfg + "\"")
        {
            WorkingDirectory = Copy, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = new UTF8Encoding(false),
        };
        info.EnvironmentVariables["MOON_PARENT"] = Process.GetCurrentProcess().Id.ToString();
        info.EnvironmentVariables["MOON_SYSTEM_LANGUAGE"] = L.S("de", "en");
        info.EnvironmentVariables["MOON_AUTO_UPDATE"] = Updating ? "1" : "0";
        info.EnvironmentVariables.Remove("DOORSTOP_DISABLE");
        Say(DateTime.Now.ToString("HH:mm:ss") + L.S("  Der Server startet, das dauert meist unter einer Minute ...", "  The server is starting, this usually takes less than a minute ..."));
        using (Process p = Process.Start(info))
        {
            server = p;
            for (string line; (line = p.StandardOutput.ReadLine()) != null;)
            {
                if (line.StartsWith("[UnityMemory]") || line.StartsWith("    \"memorysetup-")) continue; // Unity lists its memory settings when it starts
                Say(line);
                if (line.Contains("  READY  ")) Addresses();
            }
            p.WaitForExit();
            server = null;
            return p.ExitCode;
        }
    }

    static void Addresses()
    {
        string port = Get("port", "27420");
        foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.Description.Contains("Hyper-V")) continue;
            IPInterfaceProperties ip = n.GetIPProperties();
            foreach (UnicastIPAddressInformation a in ip.UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."))
                    Say("          " + (a.Address + ":" + port).PadRight(24) + n.Name + (ip.GatewayAddresses.Count > 0 ? L.S("  (Heimnetz)", "  (home network)") : ""));
        }
        Say("          " + L.S("Für Freunde aus dem Internet: Port " + port + " (TCP und UDP) im Router freigeben, dann gilt deine öffentliche Adresse.", "For friends on the internet: forward port " + port + " (TCP and UDP) in your router, then they join with your public address."));
    }

    // ---- Import a world ----

    class Slot { public string Dir, Name, Mode; public DateTime Played; }

    static List<Slot> Slots(string sessions)
    {
        var list = new List<Slot>();
        if (!Directory.Exists(sessions)) return list;
        foreach (string d in Directory.GetDirectories(sessions, "slot-*"))
        {
            Match m = Regex.Match(Path.GetFileName(d), @"^slot-([a-z]+)-(\d+)$");
            string file = Path.Combine(d, "world.json");
            if (!m.Success || !File.Exists(file)) continue;
            var o = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
            string slot = Path.Combine(d, "slot.json");
            list.Add(new Slot { Dir = d, Name = o.ContainsKey("name") ? o["name"] as string : "", Mode = m.Groups[1].Value == "normal" && o.ContainsKey("openCatalogue") && false.Equals(o["openCatalogue"]) ? "grind" : m.Groups[1].Value, Played = File.GetLastWriteTime(File.Exists(slot) ? slot : file) });
        }
        return list.Where(s => !string.IsNullOrWhiteSpace(s.Name)).OrderByDescending(s => s.Played).ToList();
    }

    static ulong SteamAccount()
    {
        try
        {
            object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\ActiveProcess", "ActiveUser", null);
            uint id = v is int ? unchecked((uint)(int)v) : 0;
            return id == 0 ? 0 : 76561197960265728UL + id;
        }
        catch (Exception) { return 0; }
    }

    static int World()
    {
        string from = opt.ContainsKey("saves") ? Path.GetFullPath(opt["saves"])
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"AppData\LocalLow", Studio, "MoonSweepers");
        string sessions = Path.Combine(from, "MoonSessions");
        List<Slot> slots = Slots(sessions);
        if (slots.Count == 0) throw new Problem(L.S("Dort gibt es keine Welten: ", "There are no worlds in ") + sessions);
        // Only the game that owns these saves could be writing to them right now.
        if (!opt.ContainsKey("saves") && Process.GetProcessesByName("MoonSweepers").Any(p => !Inside(p))) throw new Problem(L.S("Bitte erst Moon Sweepers beenden, sonst ist die Kopie vielleicht unvollständig.", "Please quit Moon Sweepers first, otherwise the copy may be incomplete."));
        Slot pick;
        if (opt.ContainsKey("world")) pick = slots.FirstOrDefault(s => s.Name.Equals(opt["world"], StringComparison.OrdinalIgnoreCase));
        else
        {
            for (int i = 0; i < slots.Count; i++) Console.WriteLine("  " + (i + 1) + "  " + slots[i].Name + "  (" + slots[i].Mode + ", " + slots[i].Played.ToString("g") + ")");
            int n;
            pick = int.TryParse(Ask(L.S("Welche Welt soll auf den Server", "Which world do you want on the server"), "1"), out n) && n >= 1 && n <= slots.Count ? slots[n - 1] : null;
        }
        if (pick == null) throw new Problem(L.S("Diese Welt gibt es nicht.", "There is no such world."));
        ulong steam = SteamAccount();
        string id = opt.ContainsKey("steam") ? opt["steam"] : Ask(L.S("Deine Steam-Nummer (SteamID64), damit deine Werkzeuge und Fahrzeuge bei dir bleiben (- = der erste Spieler bekommt sie)", "Your SteamID64, so that you keep your tools and vehicles (- = the first player gets them)"), steam == 0 ? "-" : steam.ToString());
        ulong check;
        if (id != "-" && (!ulong.TryParse(id, out check) || check < 76561197960265728UL)) throw new Problem(id + L.S(" ist keine SteamID64 (17 Ziffern, beginnt mit 7656).", " isn't a SteamID64 (17 digits, starting with 7656)."));

        // The server itself takes over everything it finds in the import folder.
        string zip = Path.Combine(Root, "import", string.Concat(pick.Name.Split(Path.GetInvalidFileNameChars())).Trim() + ".zip"), dir = @"\\?\" + pick.Dir, top = Path.GetFileName(pick.Dir) + "/";
        Directory.CreateDirectory(Path.GetDirectoryName(zip));
        using (var z = new ZipArchive(File.Create(zip + ".tmp"), ZipArchiveMode.Create))
        {
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                string inside = f.Substring(dir.Length + 1).Replace('\\', '/');
                if (inside.EndsWith(".bak") || inside.EndsWith(".tmp") || inside.Contains("/backups/")) continue;
                if (id != "-" && (inside == "owner.txt" || inside == "imported.txt")) continue; // a world that has been on a server before
                using (Stream to = z.CreateEntry(top + inside, CompressionLevel.Fastest).Open()) using (FileStream read = File.OpenRead(f)) read.CopyTo(to);
            }
            if (id != "-") using (var w = new StreamWriter(z.CreateEntry(top + "owner.txt").Open())) w.Write(id);
        }
        File.Delete(zip);
        File.Move(zip + ".tmp", zip);
        Say(L.S("\"" + pick.Name + "\" liegt bereit. Beim nächsten Start von MoonServer.exe läuft der Server mit dieser Welt. Das Original ist unverändert.", "\"" + pick.Name + "\" is ready. The next time you start MoonServer.exe, the server runs this world. The original is unchanged."));
        if (!quiet) { Console.Write(L.S("Eingabetaste schließt das Fenster.", "Press Enter to close this window.")); Console.ReadLine(); }
        return 0;
    }

    static bool Inside(Process p)
    {
        try { return p.MainModule.FileName.StartsWith(Copy + "\\", StringComparison.OrdinalIgnoreCase); } catch (Exception) { return false; }
    }
}
