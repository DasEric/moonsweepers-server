// Shared by MoonServer.exe and the installer: language and the releases on GitHub.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

static class L
{
    // German if Windows is German, otherwise English. MOON_SYSTEM_LANGUAGE=de/en overrides it.
    public static readonly bool German = (Environment.GetEnvironmentVariable("MOON_SYSTEM_LANGUAGE") ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName).StartsWith("de", StringComparison.OrdinalIgnoreCase);
    public static string S(string de, string en) { return German ? de : en; }
}

class Release
{
    public const string Repo = "DasEric/moonsweepers-server";
    public Version Version;
    public string Url, Digest;
    public long Size;

    public static Version Own { get { Version v = Assembly.GetExecutingAssembly().GetName().Version; return new Version(v.Major, v.Minor, v.Build); } }

    class Client : WebClient // gives up after 15 seconds instead of 100 if GitHub does not answer
    {
        protected override WebRequest GetWebRequest(Uri u) { WebRequest r = base.GetWebRequest(u); r.Timeout = 15000; return r; }
    }

    static WebClient Web()
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
        var w = new Client();
        w.Headers[HttpRequestHeader.UserAgent] = "MoonDedicated/" + Own;
        return w;
    }

    // The newest release that contains the file, or null if there is none.
    public static Release Latest(string file)
    {
        string test = Environment.GetEnvironmentVariable("MOON_UPDATE_URL"); // only for tests
        string text;
        using (WebClient w = Web()) { w.Encoding = Encoding.UTF8; text = w.DownloadString(test ?? "https://api.github.com/repos/" + Repo + "/releases/latest"); }
        var o = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
        Version v;
        if (!Version.TryParse(((string)o["tag_name"]).TrimStart('v', 'V'), out v)) return null;
        foreach (Dictionary<string, object> a in (System.Collections.IEnumerable)o["assets"])
        {
            string url = (string)a["browser_download_url"];
            if ((string)a["name"] != file || test == null && !url.StartsWith("https://github.com/" + Repo + "/releases/download/", StringComparison.OrdinalIgnoreCase)) continue;
            object d;
            return new Release { Version = v, Url = url, Size = Convert.ToInt64(a["size"]), Digest = a.TryGetValue("digest", out d) ? d as string ?? "" : "" };
        }
        return null;
    }

    public void Download(string to)
    {
        using (WebClient w = Web()) w.DownloadFile(Url, to);
        string sum;
        using (var h = SHA256.Create()) using (FileStream f = File.OpenRead(to)) sum = "sha256:" + BitConverter.ToString(h.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        if (new FileInfo(to).Length == Size && (Digest == "" || Digest.Equals(sum, StringComparison.OrdinalIgnoreCase))) return;
        File.Delete(to);
        throw new InvalidDataException(L.S("Der Download ist beschädigt.", "The download is damaged."));
    }
}
