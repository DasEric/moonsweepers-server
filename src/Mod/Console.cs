using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using BepInEx.Logging;

namespace MoonDedicated;

/// <summary>
/// Ein- und Ausgabe des Servers ueber die normalen Standardkanaele. Dadurch funktioniert er im eigenen Fenster (MoonServer.exe),
/// in einer Eingabeaufforderung und in Containern, deren Konsole Befehle durchreicht.
/// </summary>
internal static class Console
{
    public static readonly ConcurrentQueue<string> Lines = new();
    private static TextWriter output;

    public static void Open()
    {
        try
        {
            output = TextWriter.Synchronized(new StreamWriter(System.Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            Logger.Listeners.Add(new Listener());
        }
        catch { output = null; }
        new Thread(() =>
        {
            try
            {
                using var r = new StreamReader(System.Console.OpenStandardInput(), new UTF8Encoding(false));
                while (r.ReadLine() is { } line) if (line.Trim().Length > 0) Lines.Enqueue(line.Trim());
            }
            catch { }
        }) { IsBackground = true, Name = "Console" }.Start();
    }

    public static void Say(string text)
    {
        try { output?.WriteLine(text); } catch { output = null; }
    }

    /// <summary>Nur eigene Meldungen; das volle Protokoll steht in BepInEx\LogOutput.log.</summary>
    private sealed class Listener : ILogListener
    {
        public LogLevel LogLevelFilter => LogLevel.All;

        public void LogEvent(object sender, LogEventArgs e)
        {
            if (e.Source?.SourceName != "Moon Dedicated" || (e.Level & LogLevel.Debug) != 0) return;
            var mark = (e.Level & (LogLevel.Error | LogLevel.Fatal)) != 0 ? Text.S("FEHLER: ", "ERROR: ") : (e.Level & LogLevel.Warning) != 0 ? Text.S("Achtung: ", "Warning: ") : "";
            Say($"{DateTime.Now:HH:mm:ss}  {mark}{e.Data}");
        }

        public void Dispose() { }
    }
}
