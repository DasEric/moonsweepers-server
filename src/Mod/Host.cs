using System;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using Il2CppInterop.Runtime.Attributes;
using MoonCleaners;
using Steamworks;
using UnityEngine;
using Il2CppTask = Il2CppSystem.Threading.Tasks.Task;

namespace MoonDedicated;

/// <summary>Ablauf des Servers: Welt waehlen oder anlegen, Port oeffnen, Schicht starten, speichern, Befehle ausfuehren, sauber beenden.</summary>
public sealed class Host : MonoBehaviour
{
    public Host(IntPtr p) : base(p) { }

    private enum Step { Menu, Loading, Running, Saving, Done }

    /// <summary>Steht in jeder Sprache am Anfang der Bereit-Meldung; darauf warten MoonServer.exe und das Pterodactyl-Panel.</summary>
    private const string Ready = "READY";
    /// <summary>Ganz anhalten kennt das Spiel nicht (es teilt durch die vergangene Zeit). So vergehen an einem leeren Tag knapp neun Sekunden.</summary>
    private const float Asleep = 0.0001f;

    private Step step = Step.Menu;
    private float since, nextTick, nextSave, nextInfo, leaveSave, nextMemory, nextWarning, nextLook;
    private bool visited; // seit dem Start war jemand da
    private int exitCode, errors;
    private Il2CppTask saving;
    private string savedFor = "";
    private Task<string> backing;
    private bool backupWanted;
    private ServerNet net;
    private MoonWorld world;
    private MoonWalker figure;
    private readonly DateTime started = DateTime.Now;
    private System.Diagnostics.Process parent; // MoonServer.exe: ist sie weg, kann niemand mehr "stop" eingeben

    internal static void Install(Harmony h)
    {
        void Pre(Type t, string n, string own) => h.Patch(AccessTools.Method(t, n) ?? throw new MissingMethodException(t.Name, n), prefix: new HarmonyMethod(typeof(Host), own));
        try
        {
            // Eine neue Welt verlangt sonst eine von Hand gezeichnete Unterschrift unter den Arbeitsvertrag.
            Pre(typeof(MoonNewHire), nameof(MoonNewHire.SignedFor), nameof(Yes));
            // Der Server hat eine Spielfigur, weil das Spiel ohne keine Welt fuehrt. Ohne Standortmeldung erfahren die Mitspieler nichts von ihr:
            // kein stehender Astronaut, kein Namensschild, kein Eintrag in der Mannschaftsliste und auf dem Kompass.
            Pre(typeof(MoonCrewSession), nameof(MoonCrewSession.SendPose), nameof(Never));
            // Die Einweisung der ersten Schicht gilt den Spielern, jeder bekommt seine eigene. Fuer die Serverfigur wuerde sie die Tuer sperren.
            Pre(typeof(MoonFirstShift), nameof(MoonFirstShift.Start), nameof(NoLesson));
            // Stellt sonst laufend die Bildrate aus den Spieleinstellungen wieder her.
            Pre(typeof(MoonFramePacing), nameof(MoonFramePacing.Refresh), nameof(Never));
            // Ist der Mond sauber, zeigt das Spiel einen Abspann und kehrt danach ins Hauptmenue zurueck. Der Server laeuft weiter.
            Pre(typeof(MoonEnding), nameof(MoonEnding.Play), nameof(NoFilm));
        }
        catch (MissingMethodException e) { Hooks.Missing.Add(e.Message); }
        Lean.Install(h); Construction.Install(h);
    }

    private static bool Never() => false;
    private static bool Yes(ref bool __result) { __result = true; return false; }
    private static bool NoLesson(MoonFirstShift __instance) { __instance.enabled = false; UnityEngine.Object.Destroy(__instance); return false; }
    private static bool NoFilm(MoonEnding __instance) { __instance.finishedAtStart = true; return false; }

    private MoonWorld World() => world != null ? world : world = UnityEngine.Object.FindAnyObjectByType<MoonWorld>();
    private static int Crew => Math.Max(0, Room.Members.Count - 1);

    private void Start()
    {
        since = Time.unscaledTime;
        Application.runInBackground = true;
        Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None); // sonst haengen an jeder gewoehnlichen Zeile in unity.log sechs weitere
        AudioListener.volume = 0f;
        Plugin.L.LogInfo($"{Settings.Name}: Moon Sweepers {Application.version}, Moon Dedicated {Plugin.Version}");
        AppDomain.CurrentDomain.ProcessExit += Exit;
        Room.Left = () => leaveSave = Time.unscaledTime + 3f; // bis dahin hat das Spiel die Sachen des Spielers eingeraeumt
        if (int.TryParse(Environment.GetEnvironmentVariable("MOON_PARENT"), out var pid))
            try { parent = System.Diagnostics.Process.GetProcessById(pid); } catch (ArgumentException) { }
        if (Settings.Debug) Debug.Start();
    }

    [HideFromIl2Cpp] private void Exit(object sender, EventArgs e) => net?.Dispose();

    private void Update()
    {
        Room.Pump();
        if (step == Step.Running && Crew > 0 && Time.timeScale < 1f) Time.timeScale = 1f; // sofort, nicht erst beim naechsten Takt
        Debug.Frame(step == Step.Running ? world : null, net);
        Construction.Watch(step == Step.Running ? world : null);
        var now = Time.unscaledTime;
        if (now < nextTick) return;
        nextTick = now + 0.25f;
        try
        {
            if (parent is { HasExited: true }) { parent = null; if (step < Step.Saving) BeginStop(0); }
            while (step != Step.Done && Console.Lines.TryDequeue(out var line)) Command(line);
            Tick(now);
            errors = 0;
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"{step}: {e}");
            nextTick = now + 5f;
            if (++errors >= 12) Stop(3, Text.S("zu viele Fehler hintereinander", "too many errors in a row"));
        }
    }

    private void Go(Step next) { step = next; since = Time.unscaledTime; }

    private void Tick(float now)
    {
        switch (step)
        {
            case Step.Menu: InMenu(now); break;
            case Step.Loading: InLoading(now); break;
            case Step.Running: Running(now); break;
            case Step.Saving: Saving(now); break;
        }
    }

    // ---- Ablauf ----

    private void InMenu(float now)
    {
        if (now - since > 300f) { Stop(4, Text.S("Hauptmenü nach 5 Minuten nicht erreicht", "main menu not reached after 5 minutes")); return; }
        if (!MoonSession.InMenu || MoonSession.Loading || now - since < 2f) return;

        var identity = Settings.Identity();
        var owner = 1ul << 56 | 3ul << 52 | identity & 0xFFFFFFFFFFFF; // Kontoart "Spielserver", nie die Nummer eines Menschen
        Players.Load();
        net = new ServerNet(owner, Settings.Password, Plugin.L.LogWarning);
        Room.Host(net, Room.MakeId(identity), owner, Settings.Name, Settings.MaxPlayers);
        PublishInfo(false);
        try { net.Start(Settings.Bind, Settings.Port); }
        catch (Exception e) { net = null; Stop(PortInUse, e.Message); return; }
        Plugin.L.LogInfo($"Port {net.Port} (TCP + UDP)" + (net.HasPassword ? Text.S(", Beitritt nur mit Passwort", ", password required") : Text.S(", kein Passwort gesetzt", ", no password set")));

        MoonSteam.SteamId = owner;
        MoonSteam.PersonaName = Settings.Name;
        MoonSteam.Initialized = true;
        if (MoonCrewSession.Instance == null) MoonCrewSession.Create();

        Worlds.Import();
        var (mode, id) = Worlds.Pick();
        MoonSaveSlots.Mode = mode;
        MoonSaveSlots.Active = id;
        Worlds.Unlock();
        if (Settings.BackupKeep > 0)
            try { if (Worlds.Backup(Worlds.Running, Settings.World) is { } file) Plugin.L.LogInfo(Text.S("Sicherung angelegt: ", "Backup created: ") + file); }
            catch (Exception e) { Plugin.L.LogError(Text.S("Sicherung fehlgeschlagen: ", "Backup failed: ") + e.Message); }
        // "Oeffentlich" nimmt neuen Spielern im Spiel erst einmal Bauen und Ausgeben weg, "nur auf Einladung" nicht.
        MoonSteamLobby._CurrentPrivacy_k__BackingField = Settings.Trusted ? MoonSteamLobby.Privacy.InviteOnly : MoonSteamLobby.Privacy.Public;
        MoonSteamLobby.inviteAfterCreate = false;
        MoonSteamLobby.OnCreated(new LobbyCreated_t { m_eResult = EResult.k_EResultOK, m_ulSteamIDLobby = Room.Id }, false);
        Room.SetData("name", Settings.Name);
        if (!MoonSteamLobby.InLobby || !MoonSteamLobby.IsHost) { Stop(6, "Lobby: " + MoonSteamLobby.Status); return; }
        Lean.BeforeWorld();
        MoonSteamLobby.StartShift();
        Go(Step.Loading);
    }

    private void InLoading(float now)
    {
        if (now - since > 900f) { Stop(7, Text.S("Welt nach 15 Minuten nicht geladen", "world not loaded after 15 minutes")); return; }
        if (!MoonSession.InGame || MoonSession.Loading) return;
        var w = World();
        if (w == null || w.IsRestoringRendering || MoonLoadingScreen.HoldsWorldInput) return;
        // Das Spiel faengt bei einem unlesbaren Spielstand mit einem leeren Mond an, speichert nichts und laesst niemanden herein.
        if (w.progressStore == null)
        {
            Stop(10, Text.S($"Der Spielstand der Welt \"{Settings.World}\" lässt sich nicht lesen. Seine Dateien sind unverändert. Um eine Sicherung zurückzuholen, ihr Zip aus \"backups\" in den Ordner \"import\" legen und neu starten.",
                $"The save of the world \"{Settings.World}\" can't be read. Its files are unchanged. To go back to a backup, put its zip from \"backups\" into the folder \"import\" and restart."));
            return;
        }
        nextSave = now + Settings.SaveMinutes * 60f;
        Go(Step.Running);
        PublishInfo(true);
        Plugin.L.LogInfo($"{Ready}  " + Text.S($"Beitreten über die Adresse dieses Rechners, Port {net.Port}. \"hilfe\" zeigt die Befehle.", $"Join with this computer's address, port {net.Port}. Type \"help\" for commands."));
    }

    private void Running(float now)
    {
        if (!MoonSession.InGame) { Stop(8, Text.S("Spielwelt wurde verlassen", "the world was closed")); return; }
        if (!Room.Active || !MoonSteamLobby.InLobby) { Plugin.L.LogError(Text.S("Lobby verloren, speichere und beende", "Lobby lost, saving and stopping")); BeginStop(9); return; }
        if (now >= nextInfo) { nextInfo = now + 1f; PublishInfo(true); }
        if (saving is { IsCompleted: true })
        {
            if (saving.IsFaulted) Plugin.L.LogError(Text.S("Speichern fehlgeschlagen: ", "Saving failed: ") + saving.Exception?.Message);
            else
            {
                Takeover.Saved();
                Plugin.L.LogInfo(Text.S("Gespeichert", "Saved") + $" ({savedFor})");
                if (backupWanted || Worlds.BackupDue(Settings.World)) StartBackup();
            }
            saving = null;
        }
        if (backing is { IsCompleted: true })
        {
            if (backing.IsFaulted) Plugin.L.LogError(Text.S("Sicherung fehlgeschlagen: ", "Backup failed: ") + backing.Exception?.InnerException?.Message);
            else if (backing.Result != null) Plugin.L.LogInfo(Text.S("Sicherung angelegt: ", "Backup created: ") + backing.Result);
            backing = null;
        }
        if (saving == null && backing == null)
        {
            if (leaveSave > 0f && now >= leaveSave) { leaveSave = 0f; Save(Text.S("Spieler gegangen", "player left")); }
            else if (now >= nextSave && !Sleeping) Save(Text.S("automatisch", "automatic"));
        }
        if (World() is { } w) { Lean.Pace(w); if (saving == null) Lean.Tidy(w); }
        if (Crew > 0) visited = true;
        if (now >= nextMemory) { nextMemory = now + 15f; WatchMemory(now); }
        if (now >= nextLook) { nextLook = now + Updates.Interval; Updates.Announce(); }
        if (Updates.Newer && Updatable && Crew == 0 && step == Step.Running && saving == null && backing == null)
        {
            Plugin.L.LogInfo(Text.S($"Niemand da, aktualisiere auf Version {Updates.Latest}", $"Nobody online, updating to version {Updates.Latest}"));
            BeginStop(Outdated);
        }
        Calm();
    }

    private void Save(string why)
    {
        nextSave = Time.unscaledTime + Settings.SaveMinutes * 60f;
        savedFor = why;
        saving = World()?.SaveProgress();
        if (saving == null && backupWanted) StartBackup(); // nichts Neues zu speichern
    }

    /// <summary>Direkt nach dem Speichern, dann passen alle Dateien zusammen. Gepackt wird nebenher.</summary>
    private void StartBackup()
    {
        backupWanted = false;
        string slot = Worlds.Running, name = Settings.World;
        backing = Task.Run(() => Worlds.Backup(slot, name));
    }

    /// <summary>
    /// Ist der Speicher des Containers voll, beendet Linux den Server ohne Vorwarnung. Vorher wird gespeichert, und ein leerer Server startet neu:
    /// was das Spiel einmal belegt hat, gibt es bis dahin nur zum Teil zurueck.
    /// </summary>
    private void WatchMemory(float now)
    {
        var m = Load.Now();
        if (m.Limit <= 0) return;
        if (Restartable && visited && Sleeping && saving == null && backing == null && m.Part > 0.75 && (DateTime.Now - started).TotalHours > 1)
        {
            Plugin.L.LogInfo(Text.S($"Niemand da und viel Speicher belegt ({m}), starte neu", $"Nobody online and a lot of memory in use ({m}), restarting"));
            BeginStop(Again);
        }
        else if (m.Part > 0.92 && now >= nextWarning)
        {
            nextWarning = now + 600f;
            Plugin.L.LogWarning(Text.S($"Der Speicher ist fast voll ({m}). Bitte bald neu starten oder dem Server mehr Speicher geben.", $"Memory is almost full ({m}). Please restart soon or give the server more memory."));
            if (saving == null && backing == null) Save(Text.S("Speicher fast voll", "memory almost full"));
        }
    }

    /// <summary>Mit diesem Code beendet, startet docker/start.sh den Server sofort wieder.</summary>
    internal const int Again = 42, PortInUse = 45; // nicht 5: so endet unter Wine jeder echte Absturz (0xC0000005)
    /// <summary>Mit diesem Code beendet, holt MoonServer.exe die neue Version und startet sie.</summary>
    private const int Outdated = 43;
    private static bool Updatable => Environment.GetEnvironmentVariable("MOON_AUTO_UPDATE") == "1";
    internal static bool Restartable => Environment.GetEnvironmentVariable("MOON_CAN_RESTART") == "1";

    private static bool Sleeping => Time.timeScale < 0.5f;

    /// <summary>Niemand sitzt vor diesem Bild: kein Ton, kaum gezeichnete Bilder, geringe Rate, solange keiner da ist.</summary>
    private void Calm()
    {
        var empty = Crew == 0;
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = empty ? Settings.IdleFps : Settings.Fps;
        // Etwa ein gezeichnetes Bild pro Sekunde; Physik, Fabrik und Netzwerk laufen mit voller Rate weiter.
        UnityEngine.Rendering.OnDemandRendering.renderFrameInterval = Math.Max(1, Application.targetFrameRate);
        AudioListener.volume = 0f;
        // Beim letzten Abschied erst noch in Ruhe speichern, dann schlafen.
        var speed = empty && Settings.PauseWhenEmpty && saving == null && leaveSave == 0f ? Asleep : 1f;
        if (Time.timeScale != speed) Time.timeScale = speed;
        HideFigure();
    }

    /// <summary>Die Figur des Servers steht am Eingang. Ohne Koerper steht sie dort niemandem im Weg, auch nicht beim Bauen oder Fahren.</summary>
    private void HideFigure()
    {
        if (figure != null) return;
        figure = UnityEngine.Object.FindAnyObjectByType<MoonWalker>();
        if (figure == null) return;
        if (figure.body != null) figure.body.isKinematic = true;
        foreach (var c in figure.GetComponentsInChildren<Collider>(true)) c.enabled = false;
        figure.enabled = false;
    }

    private void PublishInfo(bool running) => net.Info = new ServerInfo
    {
        Room = Room.Id, Owner = Room.Owner, Name = Settings.Name, Version = Application.version, Text = Settings.Description, Mod = Plugin.Version,
        Mode = Room.Data.TryGetValue("mode", out var m) ? m : "", Players = Crew, Capacity = Room.Limit, Running = running,
    };

    // ---- Beenden ----

    private void BeginStop(int code)
    {
        exitCode = code;
        var w = MoonSession.InGame && !MoonSession.Loading && step == Step.Running ? World() : null;
        if (w == null) { Quit(); return; }
        Plugin.L.LogInfo(Text.S("Speichere und beende ...", "Saving and stopping ..."));
        Time.timeScale = 1f;
        saving = w.SaveProgress();
        Go(Step.Saving);
    }

    private void Saving(float now)
    {
        if (now - since < 60f && (saving is { IsCompleted: false } || backing is { IsCompleted: false })) return;
        if (saving is { IsCompleted: false }) Plugin.L.LogError(Text.S("Speichern dauert länger als 60 s, beende trotzdem", "Saving takes longer than 60 s, stopping anyway"));
        else if (saving is { IsFaulted: true }) Plugin.L.LogError(Text.S("Speichern fehlgeschlagen: ", "Saving failed: ") + saving.Exception?.Message);
        else { Takeover.Saved(); Plugin.L.LogInfo(Text.S("Gespeichert", "Saved")); }
        Quit();
    }

    private void Stop(int code, string why)
    {
        if (step == Step.Done) return;
        Plugin.L.LogError(Text.S("Server hält an: ", "Server stops: ") + why);
        exitCode = code;
        Quit();
    }

    private void Quit()
    {
        Go(Step.Done);
        net?.Dispose();
        Plugin.L.LogInfo(Text.S("Beendet", "Stopped"));
        MoonSession.quitting = true; // sonst fragt das Spiel nach, ob man wirklich gehen will
        Application.Quit(exitCode);
    }

    // ---- Befehle ----

    private void Command(string line)
    {
        line = line.TrimStart('/');
        var cut = line.IndexOf(' ');
        string word = (cut < 0 ? line : line[..cut]).ToLowerInvariant(), rest = cut < 0 ? "" : line[(cut + 1)..].Trim();
        switch (word)
        {
            case "help" or "hilfe" or "?":
                Console.Say(Text.S("""
                    Befehle:
                      status                     Zustand des Servers
                      spieler                    wer ist da
                      sagen <Text>               Nachricht an alle
                      speichern                  sofort speichern
                      sicherung                  speichern und eine Zip-Datei in "backups" anlegen
                      stopp                      speichern und beenden
                      kick <Name|Nummer>         Spieler entfernen
                      sperren <Name|Nummer>      Spieler dauerhaft aussperren
                      entsperren <Name|Nummer>   Sperre aufheben
                      gesperrt                   Liste der Sperren
                      rechte <Name|Nummer> alle|eingeschraenkt     Bauen und Ausgeben erlauben oder nicht
                      vergessen <Name|Nummer>    Spieler darf von einem neuen PC beitreten (nur ohne Passwort nötig)
                      fahrzeuge                  alle Fahrzeuge und ihre Besitzer
                      fahrzeugweg <Nr.>          ein Fahrzeug aus der Liste endgültig entfernen
                      debug                      Protokoll über Last, Speicher und Bauten in "logs" schreiben, an und aus
                    """, """
                    Commands:
                      status                     state of the server
                      players                    who is online
                      say <text>                 message to everyone
                      save                       save now
                      backup                     save and create a zip in "backups"
                      stop                       save and stop
                      kick <name|id>             remove a player
                      ban <name|id>              ban a player
                      unban <name|id>            lift a ban
                      bans                       list of bans
                      rights <name|id> all|restricted     allow building and spending or not
                      forget <name|id>           let a player join from a new PC (only needed without password)
                      vehicles                   all vehicles and their owners
                      removevehicle <no.>        remove a vehicle from that list for good
                      debug                      write a log about load, memory and building to "logs", on and off
                    """));
                break;
            case "status": Status(); break;
            case "debug": if (Debug.On) Debug.Stop(); else Debug.Start(); break;
            case "players" or "spieler" or "list": List(); break;
            case "save" or "speichern": if (step == Step.Running && saving == null && backing == null) Save(Text.S("auf Befehl", "command")); break;
            case "backup" or "sicherung":
                if (step != Step.Running || backing != null) break;
                backupWanted = true;
                if (saving == null) Save("backup");
                break;
            case "stop" or "stopp" or "beenden" or "quit" or "exit": if (step != Step.Saving) BeginStop(0); break;
            case "say" or "sagen":
                if (rest == "") break;
                net?.Broadcast(Wire.Pack(Op.Notice, w => { w.Write(Settings.Name); w.Write(rest); }));
                Plugin.L.LogInfo($"[{Settings.Name}] {rest}");
                break;
            case "kick":
                if (Who(rest) is { } k) { MoonSteamLobby.Kick(k.Id); DropSoon(k.Id, Leaving.Kicked); Plugin.L.LogInfo(k.Name + Text.S(" entfernt", " kicked")); }
                break;
            case "ban" or "sperren":
                if (Who(rest) is { } b) { MoonSteamLobby.Ban(b.Id); DropSoon(b.Id, Leaving.Banned); Plugin.L.LogInfo($"{b.Name} ({b.Id})" + Text.S(" gesperrt", " banned")); }
                break;
            case "unban" or "entsperren":
                var u = BannedIds().FirstOrDefault(id => id.ToString() == rest || string.Equals(Players.NameOf(id), rest, StringComparison.OrdinalIgnoreCase));
                if (u != 0) { MoonSteamLobby.Unban(u); Plugin.L.LogInfo($"{Players.NameOf(u)} ({u})" + Text.S(" entsperrt", " unbanned")); }
                else Console.Say(Text.S("So jemand ist nicht gesperrt. \"gesperrt\" zeigt alle.", "Nobody like that is banned. \"bans\" lists all."));
                break;
            case "bans" or "gesperrt":
                var list = BannedIds();
                if (list.Length == 0) Console.Say(Text.S("Niemand ist gesperrt.", "Nobody is banned."));
                foreach (var id in list) Console.Say($"  {id}  {Players.NameOf(id)}");
                break;
            case "rights" or "rechte":
            {
                var at = rest.LastIndexOf(' ');
                var what = at < 0 ? "" : rest[(at + 1)..].ToLowerInvariant();
                if (what is not ("alle" or "all" or "eingeschraenkt" or "eingeschränkt" or "restricted")) { Console.Say(Text.S("So geht es: rechte <Name|Nummer> alle   oder   rechte <Name|Nummer> eingeschraenkt", "Usage: rights <name|id> all   or   rights <name|id> restricted")); break; }
                if (Who(rest[..at]) is not { } p) break;
                var full = what is "alle" or "all";
                MoonSteamLobby.SetLimits(p.Id, full ? MoonCrewLimits.Limit.None : MoonCrewLimits.Limit.Build | MoonCrewLimits.Limit.Spend);
                Plugin.L.LogInfo(p.Name + (full ? Text.S(" darf alles", " may do everything") : Text.S(" darf nicht bauen und nichts ausgeben", " may not build or spend")));
                break;
            }
            case "forget" or "vergessen":
            {
                var e = Players.All.FirstOrDefault(x => x.Id.ToString() == rest || string.Equals(x.Name, rest, StringComparison.OrdinalIgnoreCase));
                if (e == null) Console.Say(Text.S("Kenne ich nicht: ", "Unknown player: ") + rest);
                else { Players.Forget(e.Id); Plugin.L.LogInfo($"{e.Name} ({e.Id})" + Text.S(" darf von einem neuen PC beitreten", " may join from a new PC")); }
                break;
            }
            case "vehicles" or "fahrzeuge": Vehicles(null); break;
            case "removevehicle" or "fahrzeugweg": Vehicles(rest); break;
            default: Console.Say($"\"{word}\": " + Text.S("kenne ich nicht. \"hilfe\" zeigt die Befehle.", "unknown command. Type \"help\".")); break;
        }
    }

    /// <summary>Im Spiel darf nur der Besitzer der Welt fremde Fahrzeuge entfernen, zum Beispiel die von jemandem, der nicht mehr mitspielt. Hier geht es ueber die Konsole.</summary>
    private void Vehicles(string pick)
    {
        var w = step == Step.Running ? World() : null;
        if (w == null) return;
        var all = new System.Collections.Generic.List<MoonOwnedVehicle>();
        foreach (var v in w.ownedVehicles.Values) all.Add(v);
        all = all.OrderBy(v => v.owner).ThenBy(v => v.vehicle).ToList();
        string Title(MoonOwnedVehicle v) => v.vehicle >= 0 && v.vehicle < MoonPrototypeCatalog.Vehicles.Length ? MoonPrototypeCatalog.Vehicles[v.vehicle].name : "?";
        if (pick == null)
        {
            if (all.Count == 0) Console.Say(Text.S("Es gibt noch keine Fahrzeuge.", "There are no vehicles yet."));
            for (var i = 0; i < all.Count; i++) Console.Say($"  {i + 1,3}  {Title(all[i]),-24} {MoonWorld.OwnerName(all[i])}  ({all[i].owner})");
            return;
        }
        if (!int.TryParse(pick, out var n) || n < 1 || n > all.Count) { Console.Say(Text.S("Diese Nummer gibt es nicht. \"fahrzeuge\" zeigt alle.", "No such number. \"vehicles\" lists all.")); return; }
        var what = $"{Title(all[n - 1])} ({MoonWorld.OwnerName(all[n - 1])})";
        if (w.RemoveOwnedVehicle(all[n - 1].Storage, out var message)) Plugin.L.LogInfo(Text.S("Fahrzeug entfernt: ", "Vehicle removed: ") + what); else Console.Say(message);
    }

    /// <summary>Das Spiel des Betroffenen bekommt erst die Mitteilung, dann wird getrennt.</summary>
    private void DropSoon(ulong id, string why)
    {
        var peer = net.Find(id);
        if (peer == null) return;
        Task.Delay(1500).ContinueWith(_ => { if (net.Find(id) == peer) net.Drop(id, why); });
    }

    private static Room.Member Who(string text)
    {
        var crew = Room.Members.Where(m => m.Id != Room.Owner).ToArray();
        var hit = crew.Where(m => m.Id.ToString() == text || string.Equals(m.Name, text, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hit.Length == 0 && text.Length > 0) hit = crew.Where(m => m.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hit.Length == 1) return hit[0];
        Console.Say(hit.Length == 0 ? Text.S("Niemand da mit dem Namen ", "Nobody online with the name ") + $"\"{text}\"" : Text.S("Nicht eindeutig: ", "Not unique: ") + string.Join(", ", hit.Select(m => $"{m.Name} ({m.Id})")));
        return null;
    }

    private static ulong[] BannedIds() => System.Text.RegularExpressions.Regex.Matches(MoonCrewBans.BannedList() ?? "", @"\d{17}").Select(m => ulong.Parse(m.Value)).ToArray();

    private void Status()
    {
        var up = DateTime.Now - started;
        var process = System.Diagnostics.Process.GetCurrentProcess();
        var state = step switch
        {
            Step.Running => Sleeping ? Text.S("pausiert, bis jemand beitritt", "paused until someone joins") : Text.S("läuft", "running"),
            Step.Loading => Text.S("lädt die Welt", "loading the world"), Step.Menu => Text.S("startet", "starting"), _ => Text.S("beendet sich", "stopping"),
        };
        Console.Say($"{Settings.Name}: {state}, {(int)up.TotalHours}:{up.Minutes:00} h, " + Text.S("Welt", "world") + $" \"{Settings.World}\", {Crew}/{Settings.MaxPlayers} " + Text.S("Spieler", "players") + ", " +
            $"Port {net?.Port}, {1f / Math.Max(0.0001f, Time.unscaledDeltaTime):0} fps, {(Load.Now() is { Known: true } m ? m.ToString() : process.WorkingSet64 / 1048576 + " MB")} RAM, " +
            Text.S("empfangen", "received") + $" {(net?.BytesIn ?? 0) / 1048576.0:0.0} MB, " + Text.S("gesendet", "sent") + $" {(net?.BytesOut ?? 0) / 1048576.0:0.0} MB");
    }

    private void List()
    {
        if (Crew == 0) { Console.Say(Text.S("Gerade ist niemand da.", "Nobody is online.")); return; }
        foreach (var m in Room.Members.Where(m => m.Id != Room.Owner))
        {
            var p = net.Find(m.Id);
            var limited = MoonCrewLimits.HostOff(m.Id) != MoonCrewLimits.Limit.None ? Text.S("  eingeschränkt", "  restricted") : "";
            Console.Say($"  {m.Name,-24} {m.Id}  Ping {p?.Link.Rtt ?? -1} ms  {(p?.UdpAlive == true ? "UDP" : "TCP")}  {p?.Link.Ip}{limited}");
        }
    }
}
