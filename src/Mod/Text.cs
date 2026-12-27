using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MoonCleaners;

namespace MoonDedicated;

/// <summary>
/// Texte. Im Spiel gelten die Sprachen des Spiels: Schluessel ist der englische Text, die Uebersetzungen stehen in languages.txt.
/// Die Konsole des Servers kann Englisch und Deutsch.
/// </summary>
internal static class Text
{
    /// <summary>Sprache der Serverkonsole.</summary>
    public static bool German;
    public static string S(string de, string en) => German ? de : en;

    private static Dictionary<string, Dictionary<string, string>> all;

    public static string T(string english, params object[] args)
    {
        string code;
        try { code = MoonLoc.Code; } catch { code = "english"; }
        var text = english;
        if (code != "english")
        {
            if (Table.TryGetValue(english.Replace("\n", "\\n"), out var row) && row.TryGetValue(code, out var own)) text = own;
            else try { text = MoonLoc.T(english) ?? english; } catch { }
        }
        text = text.Replace("\\n", "\n");
        for (var i = 0; i < args.Length; i++) text = text.Replace("{" + i + "}", args[i]?.ToString() ?? "");
        return text;
    }

    internal static Dictionary<string, Dictionary<string, string>> Table => all ??= Load();

    private static Dictionary<string, Dictionary<string, string>> Load()
    {
        var table = new Dictionary<string, Dictionary<string, string>>();
        using var s = typeof(Text).Assembly.GetManifestResourceStream("languages.txt");
        if (s == null) return table;
        using var r = new StreamReader(s, Encoding.UTF8);
        Dictionary<string, string> row = null;
        while (r.ReadLine() is { } line)
        {
            if (line.StartsWith("= ")) { table[line[2..]] = row = new(); continue; }
            var eq = line.IndexOf('=');
            if (row != null && eq > 0 && line[0] != '#') row[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return table;
    }
}
