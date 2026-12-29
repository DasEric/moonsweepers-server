// Shared by MoonServer.exe and the installer: language, version and download page.
using System;
using System.Globalization;
using System.Reflection;

static class L
{
    // German if Windows is German, otherwise English. MOON_SYSTEM_LANGUAGE=de/en overrides it.
    public static readonly bool German = (Environment.GetEnvironmentVariable("MOON_SYSTEM_LANGUAGE") ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName).StartsWith("de", StringComparison.OrdinalIgnoreCase);
    public static string S(string de, string en) { return German ? de : en; }
}

static class Release
{
    // New versions are published here. These programs never look for them or download anything; the mod shows a notice.
    public const string Page = "https://github.com/DasEric/moonsweepers-server/releases/latest";
    public static Version Own { get { Version v = Assembly.GetExecutingAssembly().GetName().Version; return new Version(v.Major, v.Minor, v.Build); } }
}
