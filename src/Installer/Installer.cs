// Installer of the mod for players ("Moon Dedicated" for Moon Sweepers).
// Build: see build.ps1. Only needs the .NET Framework that comes with Windows 10/11.
//
//   no arguments                        window
//   /folder "game"                      window with this game folder
//   /go "game"                          same, and installs right away (used after downloading a newer installer)
//   /update "game" <pid> steam          waits until the game has closed, updates and starts it again (used by the mod)
//   /silent install   ["game"]          no window, returns 0 if everything went fine
//   /silent uninstall ["game"]
//   /silent detect    ["game"]          prints the game folder
//
// Files are only added. No file of the game is changed.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Moon Sweepers Dedicated Servers - Setup")]
[assembly: AssemblyProduct("Moon Dedicated")]
[assembly: AssemblyCompany("DasEric")]
[assembly: AssemblyCopyright("© 2026 DasEric, github.com/DasEric/moonsweepers-server")]

static class Mod
{
    const string Own = @"BepInEx\plugins\MoonDedicated\";
    const string Patcher = @"BepInEx\patchers\MoonDedicated.Compat.dll";
    const string Settings = @"BepInEx\config\MoonDedicated";
    const string Loader = @"BepInEx\core\BepInEx.Unity.IL2CPP.dll";
    const string Proxy = "winhttp.dll";
    const string Marker = Own + "installed.txt", OldMarker = Own + "installiert.txt"; // OldMarker: version 1.0.0
    const string Aside = ".before-moondedicated", OldAside = ".vorher";

    public static bool Installed(string game) { return File.Exists(Path.Combine(game, Own + "MoonDedicated.dll")); }

    static ZipArchive Payload() { return new ZipArchive(Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"), ZipArchiveMode.Read); }

    static byte[] Bytes(ZipArchiveEntry e)
    {
        using (Stream s = e.Open()) using (var m = new MemoryStream()) { s.CopyTo(m); return m.ToArray(); }
    }

    static void Put(string file, byte[] data) { Directory.CreateDirectory(Path.GetDirectoryName(file)); File.WriteAllBytes(file, data); }

    static string Mark(string game)
    {
        foreach (string m in new[] { Marker, OldMarker }) if (File.Exists(Path.Combine(game, m))) return File.ReadAllText(Path.Combine(game, m));
        return "";
    }

    static bool LoaderIsOurs(string game) { string m = Mark(game); return m.Contains("BepInEx: yes") || m.Contains("BepInEx: ja"); }

    public static string VersionOf(string game)
    {
        Match m = Regex.Match(Mark(game), @"Moon Dedicated (\d+\.\d+\.\d+)");
        return m.Success ? m.Groups[1].Value : "?";
    }

    // ask: question to the user, true = go on
    public static void Install(string game, Func<string, bool> ask)
    {
        bool present = File.Exists(Path.Combine(game, Loader));
        bool ours = !present || LoaderIsOurs(game);
        using (ZipArchive zip = Payload())
        {
            string dll = Path.Combine(game, Proxy);
            if (!present && File.Exists(dll) && !File.ReadAllBytes(dll).SequenceEqual(Bytes(zip.GetEntry(Proxy))))
            {
                if (!ask(L.S("Im Spielordner liegt schon eine andere winhttp.dll, vermutlich von einem anderen Mod.\n\nSie wird umbenannt und beim Entfernen zurückgeholt. Weitermachen?",
                    "There is already another winhttp.dll in the game folder, probably from another mod.\n\nIt will be renamed and brought back when you uninstall. Continue?"))) throw new OperationCanceledException();
                string old = dll + Aside;
                if (File.Exists(old)) File.Delete(old);
                File.Move(dll, old);
            }
            // The marker comes first, so that an interrupted installation can be removed cleanly, too.
            string own = Path.Combine(game, Own);
            Put(Path.Combine(game, Marker), Encoding.UTF8.GetBytes("Moon Dedicated " + Release.Own + "\r\nBepInEx: " + (ours ? "yes" : "no") + "\r\n(The installer needs this file to uninstall.)\r\n"));
            foreach (string f in Directory.GetFiles(own, "*", SearchOption.AllDirectories)) if (f != Path.Combine(game, Marker)) File.Delete(f); // files of an older version
            RemoveEmpty(own);
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                if (e.FullName.EndsWith("/")) continue;
                string n = e.FullName.Replace('/', '\\');
                bool mine = n.StartsWith(Own) || n == Patcher;
                if (!mine && !ours) continue;                                                                   // leave an existing BepInEx alone
                string file = Path.Combine(game, n);
                if (n.StartsWith(@"BepInEx\config\") && File.Exists(file)) continue;                            // keep settings
                Put(file, Bytes(e));
            }
        }
    }

    static bool Foreign(string dir, string own)
    {
        if (!Directory.Exists(dir)) return false;
        return Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories).Any(f => !f.StartsWith(own, StringComparison.OrdinalIgnoreCase));
    }

    static void RemoveEmpty(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (string d in Directory.GetDirectories(dir)) RemoveEmpty(d);
        if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    }

    // returns a text if something stays behind, otherwise null
    public static string Uninstall(string game)
    {
        bool ours = LoaderIsOurs(game);
        string own = Path.Combine(game, Own), patcher = Path.Combine(game, Patcher), settings = Path.Combine(game, Settings);
        string kept = L.S("Deine Serverliste bleibt in BepInEx\\config\\MoonDedicated, falls du den Mod wieder installierst.", "Your server list stays in BepInEx\\config\\MoonDedicated in case you install the mod again.");
        if (File.Exists(patcher)) File.Delete(patcher);
        if (Directory.Exists(own)) Directory.Delete(own, true);
        if (!ours) return File.Exists(Path.Combine(game, Loader)) ? L.S("BepInEx war schon vorher da und bleibt im Spielordner. ", "BepInEx was there before and stays in the game folder. ") + kept : null;

        // BepInEx came with this installer: remove it, unless other mods use it by now.
        if (Foreign(Path.Combine(game, @"BepInEx\plugins"), own) || Foreign(Path.Combine(game, @"BepInEx\patchers"), patcher))
            return L.S("BepInEx bleibt im Spielordner, weil es noch andere Mods gibt. ", "BepInEx stays in the game folder because there are other mods. ") + kept;
        using (ZipArchive zip = Payload())
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                if (e.FullName.EndsWith("/")) continue;
                string file = Path.Combine(game, e.FullName.Replace('/', '\\'));
                if (File.Exists(file)) File.Delete(file);
            }
        string bep = Path.Combine(game, "BepInEx");
        bool keep = Directory.Exists(settings);
        if (Directory.Exists(bep)) // log, cache and generated libraries
        {
            foreach (string f in Directory.GetFiles(bep)) File.Delete(f);
            foreach (string d in Directory.GetDirectories(bep)) if (!keep || !d.EndsWith("\\config")) Directory.Delete(d, true);
            if (!keep) Directory.Delete(bep, true);
            else foreach (string f in Directory.GetFiles(Path.Combine(bep, "config"))) File.Delete(f);
        }
        RemoveEmpty(Path.Combine(game, "dotnet"));
        string dll = Path.Combine(game, Proxy);
        foreach (string x in new[] { Aside, OldAside }) if (File.Exists(dll + x) && !File.Exists(dll)) File.Move(dll + x, dll);
        return keep ? kept : null;
    }

    public static bool Writable(string game)
    {
        string f = Path.Combine(game, "moondedicated_test.tmp");
        try { File.WriteAllText(f, "x"); File.Delete(f); return true; }
        catch (Exception) { return false; }
    }
}

class Window : Form
{
    static readonly Color Back = Color.FromArgb(24, 25, 33), Bar = Color.FromArgb(34, 35, 46), Row = Color.FromArgb(50, 51, 62), Cream = Color.FromArgb(242, 237, 228),
        Orange = Color.FromArgb(255, 122, 46), Dark = Color.FromArgb(28, 27, 33), Dim = Color.FromArgb(165, 161, 156), Good = Color.FromArgb(120, 220, 160), Btn = Color.FromArgb(70, 71, 84);
    readonly TextBox path = new TextBox();
    readonly Label state = new Label();
    readonly Button install, remove, browse;
    readonly Label version;
    volatile Release newer; // a newer installer on GitHub
    bool busy;

    Label Line(string t, int x, int y, int w, int h, float size, Color c)
    {
        var l = new Label { Text = t, Location = new Point(x, y), Size = new Size(w, h), Font = new Font("Segoe UI", size), ForeColor = c, BackColor = Color.Transparent };
        Controls.Add(l);
        return l;
    }

    Button Push(string t, int x, int y, int w, int h, Color c, Color ink, float size, EventHandler f)
    {
        var b = new Button { Text = t, Location = new Point(x, y), Size = new Size(w, h), FlatStyle = FlatStyle.Flat, BackColor = c, ForeColor = ink, Font = new Font("Segoe UI Semibold", size), Cursor = Cursors.Hand };
        b.FlatAppearance.BorderSize = 0;
        b.Click += f;
        Controls.Add(b);
        return b;
    }

    // go: install right away. pid: wait for this process first, then install, run "restart" and close.
    public Window(string start, bool go, int pid, string restart)
    {
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        base.Text = L.S("Moon Sweepers – Eigene Server", "Moon Sweepers – Dedicated Servers");
        ClientSize = new Size(620, 396);
        BackColor = Back;
        ForeColor = Cream;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }
        var bar = new Panel { Location = new Point(0, 0), Size = new Size(620, 62), BackColor = Bar };
        var title = new Label { Text = L.S("EIGENE SERVER", "DEDICATED SERVERS"), Location = new Point(18, 13), AutoSize = true, Font = new Font("Segoe UI Semibold", 18), ForeColor = Orange };
        bar.Controls.Add(title);
        version = new Label { Text = L.S("Mod für Moon Sweepers", "Mod for Moon Sweepers") + "  ·  " + Release.Own, Location = new Point(300, 23), Size = new Size(300, 24), TextAlign = ContentAlignment.TopRight, Font = new Font("Segoe UI", 10), ForeColor = Cream };
        bar.Controls.Add(version);
        Controls.Add(bar);
        Line(L.S("Spielordner", "Game folder"), 20, 80, 300, 24, 10.5f, Cream);
        path.Location = new Point(22, 108);
        path.Size = new Size(430, 28);
        path.Font = new Font("Segoe UI", 10.5f);
        path.BackColor = Row;
        path.ForeColor = Cream;
        path.BorderStyle = BorderStyle.FixedSingle;
        path.TextChanged += delegate { Check(); };
        Controls.Add(path);
        browse = Push(L.S("Auswählen …", "Browse …"), 464, 106, 134, 32, Btn, Cream, 10, delegate { Choose(); });
        state.Location = new Point(20, 150);
        state.Size = new Size(580, 84);
        state.Font = new Font("Segoe UI", 10.5f);
        Controls.Add(state);
        install = Push("", 22, 244, 280, 48, Orange, Dark, 13, delegate { Run(true); });
        remove = Push(L.S("Entfernen", "Uninstall"), 318, 244, 280, 48, Btn, Cream, 12, delegate { Run(false); });
        Line(L.S("Im Spiel: Spiel beitreten > Eigene Server.", "In the game: Join game > Dedicated servers."), 20, 310, 580, 22, 10, Dim);
        Line(L.S("Der Mod wird mit BepInEx geladen (LGPL-2.1). Dateien und Spielstände des Spiels werden nicht verändert.", "The mod is loaded by BepInEx (LGPL-2.1). Files and saves of the game are not changed."), 20, 336, 590, 40, 9, Dim);
        path.Text = start ?? Game.Find() ?? "";
        Check();
        Shown += delegate
        {
            install.Select();
            if (restart != null) Update(pid, restart);
            else if (go) Run(true);
            else Background(delegate { Release r = Release.Latest(Program.Setup); if (r != null && r.Version > Release.Own) newer = r; }, delegate { if (!busy) Check(); });
        };
    }

    // Runs work beside the window, then done in the window.
    void Background(Action work, Action<Exception> done)
    {
        new Thread(delegate()
        {
            Exception bad = null;
            try { work(); } catch (Exception e) { bad = e; }
            try { BeginInvoke((Action)delegate { done(bad); }); } catch (InvalidOperationException) { } // window closed
        }) { IsBackground = true }.Start();
    }

    void Say(string t, Color c) { state.Text = t; state.ForeColor = c; }
    string Chosen { get { return Game.Normalize(path.Text); } }

    void Check()
    {
        string g = Chosen;
        bool there = g != null && Mod.Installed(g);
        install.Enabled = g != null && !busy;
        remove.Enabled = there && !busy;
        path.Enabled = browse.Enabled = !busy;
        install.BackColor = install.Enabled ? Orange : Row;
        remove.BackColor = remove.Enabled ? Btn : Row;
        install.Text = there ? L.S("Aktualisieren", "Update") : L.S("Installieren", "Install");
        if (busy) return;
        string more = newer == null ? "" : "\n" + L.S("Version " + newer.Version + " ist erschienen und wird beim Installieren geladen.", "Version " + newer.Version + " is out and will be downloaded when you install.");
        if (path.Text.Trim() == "") Say(L.S("Das Spiel wurde nicht gefunden. Bitte den Ordner „Moon Sweepers“ auswählen.\nIn Steam: Rechtsklick auf das Spiel > Verwalten > Lokale Dateien durchsuchen.",
            "The game wasn't found. Please choose the folder \"Moon Sweepers\".\nIn Steam: right-click the game > Manage > Browse local files."), Color.Khaki);
        else if (g == null) Say(L.S("In diesem Ordner liegt Moon Sweepers nicht.\nGesucht wird der Ordner „Moon Sweepers“ unter steamapps\\common.", "Moon Sweepers isn't in this folder.\nLook for the folder \"Moon Sweepers\" in steamapps\\common."), Color.Khaki);
        else if (there) Say(L.S("Version " + Mod.VersionOf(g) + " ist installiert.", "Version " + Mod.VersionOf(g) + " is installed.") + more, Good);
        else Say(L.S("Spiel gefunden. Bereit zum Installieren.", "Game found. Ready to install.") + more, Good);
    }

    void Choose()
    {
        using (var d = new FolderBrowserDialog { Description = L.S("Ordner von Moon Sweepers auswählen", "Choose the folder of Moon Sweepers"), ShowNewFolderButton = false, SelectedPath = Chosen ?? path.Text })
            if (d.ShowDialog(this) == DialogResult.OK) path.Text = Game.Normalize(d.SelectedPath) ?? d.SelectedPath;
    }

    // The folder needs administrator rights: start again with them. False: not possible or not wanted.
    bool Elevate(string arguments)
    {
        try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, arguments) { UseShellExecute = true, Verb = "runas" }); Close(); return true; }
        catch (Exception) { Say(L.S("Ohne Administratorrechte kann in diesen Ordner nichts geschrieben werden.", "Nothing can be written to this folder without administrator rights."), Color.Khaki); return false; }
    }

    static bool IsAdmin { get { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); } }
    static bool NeedsAdmin(string g) { return !Mod.Writable(g) && !IsAdmin; }

    void Run(bool ins)
    {
        string g = Chosen;
        if (g == null || busy) return;
        if (ins && newer != null) { Fetch(g); return; }
        if (Game.Running(g)) { MessageBox.Show(this, L.S("Moon Sweepers läuft noch. Bitte erst speichern und das Spiel beenden.", "Moon Sweepers is still running. Please save and quit the game first."), base.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        if (NeedsAdmin(g)) { Elevate((ins ? "/go" : "/folder") + " \"" + g + "\""); return; }
        if (!ins && MessageBox.Show(this, L.S("Den Mod aus dem Spielordner entfernen?", "Remove the mod from the game folder?"), base.Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        Work(ins, g);
    }

    bool Work(bool ins, string g)
    {
        Cursor = Cursors.WaitCursor;
        Say(ins ? L.S("Kopiere Dateien …", "Copying files …") : L.S("Entferne Dateien …", "Removing files …"), Cream);
        Refresh();
        try
        {
            string rest = null;
            bool update = Mod.Installed(g);
            if (ins) Mod.Install(g, delegate(string q) { return MessageBox.Show(this, q, base.Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes; });
            else rest = Mod.Uninstall(g);
            Check();
            Say(!ins ? L.S("Der Mod ist entfernt.", "The mod has been removed.") + (rest == null ? "" : "\n" + rest)
                : update ? L.S("Fertig! Der Mod ist jetzt auf Version ", "Done! The mod is now version ") + Release.Own + "."
                : L.S("Fertig! Starte das Spiel wie gewohnt über Steam.\nNur der erste Start dauert bis zu zwei Minuten länger und braucht Internet. Bitte so lange warten, auch wenn noch kein Spielfenster zu sehen ist.",
                    "Done! Start the game through Steam as usual.\nOnly the first start takes up to two minutes longer and needs internet. Please wait, even if there is no game window yet."), Good);
            return true;
        }
        catch (OperationCanceledException) { Say(L.S("Abgebrochen, es wurde nichts verändert.", "Cancelled, nothing was changed."), Color.Khaki); }
        catch (Exception e) { Say(L.S("Das hat nicht geklappt: ", "That didn't work: ") + e.Message, Color.Salmon); }
        finally { Cursor = Cursors.Default; }
        return false;
    }

    // Loads the newer installer and lets it do the rest.
    void Fetch(string g)
    {
        Release r = newer;
        string to = Path.Combine(Path.GetTempPath(), "moondedicated-" + Guid.NewGuid().ToString("N"), Program.Setup);
        busy = true;
        Check();
        Say(L.S("Lade Version ", "Downloading version ") + r.Version + " …", Cream);
        Background(delegate { Directory.CreateDirectory(Path.GetDirectoryName(to)); r.Download(to); }, delegate(Exception bad)
        {
            busy = false;
            if (bad == null) try { Process.Start(new ProcessStartInfo(to, "/go \"" + g + "\"") { UseShellExecute = true }); Close(); return; } catch (Exception e) { bad = e; }
            newer = null; // then this version has to do
            Check();
            Say(L.S("Die neue Version ließ sich nicht laden (", "The new version couldn't be downloaded (") + bad.Message + L.S(").\nMit „" + install.Text + "“ geht es mit Version " + Release.Own + " weiter.", ").\nPress \"" + install.Text + "\" to continue with version " + Release.Own + "."), Color.Khaki);
        });
    }

    // Started by the mod: the game is closing right now.
    void Update(int pid, string restart)
    {
        string g = Chosen;
        if (g == null) return;
        if (NeedsAdmin(g) && Elevate("/update \"" + g + "\" " + pid + " \"" + restart + "\"")) return;
        busy = true;
        Check();
        Say(L.S("Warte, bis das Spiel beendet ist …", "Waiting for the game to close …"), Cream);
        Background(delegate
        {
            try { using (Process p = Process.GetProcessById(pid)) if (!p.WaitForExit(90000)) throw new TimeoutException(L.S("Das Spiel läuft noch.", "The game is still running.")); }
            catch (ArgumentException) { } // already gone
            for (int i = 0; i < 50 && Game.Running(g); i++) Thread.Sleep(200);
        }, delegate(Exception bad)
        {
            busy = false;
            Check();
            if (bad != null) { Say(bad.Message, Color.Khaki); return; }
            if (!Work(true, g)) return;
            Say(L.S("Fertig! Das Spiel startet wieder …", "Done! Starting the game again …"), Good);
            var wait = new System.Windows.Forms.Timer { Interval = 2500 }; // Steam needs a moment to notice that the game has ended
            wait.Tick += delegate
            {
                wait.Stop();
                string what = restart == "steam" ? "steam://rungameid/" + Game.AppId : restart;
                // With administrator rights the Explorer has to do it, so that the game doesn't get them as well.
                try { if (IsAdmin) Process.Start("explorer.exe", "\"" + what + "\""); else Process.Start(new ProcessStartInfo(what) { UseShellExecute = true }); } catch (Exception) { }
                Close();
            };
            wait.Start();
        });
    }
}

static class Program
{
    public const string Setup = "MoonSweepers-Mod-Setup.exe";
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    static void Tidy()
    {
        foreach (string d in Directory.GetDirectories(Path.GetTempPath(), "moondedicated-*"))
            try { if (!Application.ExecutablePath.StartsWith(d, StringComparison.OrdinalIgnoreCase)) { File.Delete(Path.Combine(d, Setup)); Directory.Delete(d); } } catch (Exception) { } // still in use or not ours
    }

    [STAThread]
    static int Main(string[] a)
    {
        if (a.Length > 1 && a[0] == "/silent")
        {
            AttachConsole(-1);
            try
            {
                string g = a.Length > 2 ? Game.Normalize(a[2]) : Game.Find();
                Console.WriteLine(g ?? L.S("Spiel nicht gefunden", "Game not found"));
                if (g == null) return 2;
                if (a[1] == "detect") return 0;
                if (Game.Running(g)) { Console.WriteLine(L.S("Das Spiel läuft noch", "The game is still running")); return 3; }
                if (a[1] == "install") Mod.Install(g, delegate(string q) { Console.WriteLine(q); return true; });
                else if (a[1] == "uninstall") { string r = Mod.Uninstall(g); if (r != null) Console.WriteLine(r); }
                else return 4;
                Console.WriteLine("ok");
                return 0;
            }
            catch (Exception e) { Console.WriteLine(e.Message); return 1; }
        }
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Tidy();
        int pid = 0;
        bool update = a.Length > 3 && a[0] == "/update" && int.TryParse(a[2], out pid);
        Application.Run(new Window(a.Length > 1 ? a[1] : null, a.Length > 1 && a[0] == "/go", pid, update ? a[3] : null));
        return 0;
    }
}
