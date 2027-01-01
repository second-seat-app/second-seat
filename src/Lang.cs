using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// The log, the pipe and the exceptions stay English. A sentence is translated only where a person sees it.
static class Lang
{
    static readonly List<KeyValuePair<Regex, string>> known = Load(CultureInfo.CurrentUICulture);

    static List<KeyValuePair<Regex, string>> Load(CultureInfo user)
    {
        for (var c = user; c.Name != ""; c = c.Parent)
            using (var file = typeof(Lang).Assembly.GetManifestResourceStream(c.Name + ".txt")) if (file != null) using (var text = new StreamReader(file)) return Read(text.ReadToEnd());
        return new List<KeyValuePair<Regex, string>>();
    }

    static List<KeyValuePair<Regex, string>> Read(string text)
    {
        return text.Split('\n').Select(line => Regex.Split(line.Trim(), " = ")).Where(pair => pair.Length == 2)
            .Select(pair => new KeyValuePair<Regex, string>(new Regex(@"\A" + Regex.Replace(Regex.Escape(pair[0]), @"\\\{\d}", "(.+?)") + @"\z"), pair[1])).ToList();
    }

    public static string Of(string english)
    {
        foreach (var k in known) { var m = k.Key.Match(english); if (m.Success) return string.Format(k.Value, m.Groups.Cast<Group>().Skip(1).Select(g => (object)Of(g.Value)).ToArray()); }
        return english;
    }
}
