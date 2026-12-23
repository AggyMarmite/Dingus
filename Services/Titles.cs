using System.Text.RegularExpressions;

namespace Dingus.Services;

/// <summary>Small text helpers shared by the pages: tidy titles and file sizes.</summary>
public static class Titles
{
    // The countries, languages, services and qualities providers put in front of a title. Only these count before a
    // colon or dash (in capitals): any two to four letters did, which cut "Dune: Part Two" to "Part Two", "Ant-Man" to
    // "Man" and "NCIS: Los Angeles" to "Los Angeles".
    const string Tag = "(?:EN|ENG|UK|GB|US|USA|CA|AU|NZ|IE|FR|FRE|VF|VO|VOST|DE|GER|AT|CH|ES|SPA|LAT|MX|AR|CO|CL|PE|IT|ITA|PT|POR|BR|NL|BE|SE|NO|DK|FI|IS|SC|NORDIC|PL|CZ|SK|HU|RO|BG|" +
        "GR|TR|RU|UA|EX|EXYU|HR|RS|SR|BA|SI|MK|AL|IL|IR|KU|AF|AE|SA|EG|MA|IN|HI|PK|PH|CN|JP|KR|TH|VN|NF|AMZ|DSNP|ATVP|HMAX|PMTP|4K|UHD|FHD|HD|HEVC|3D|VIP|MULTI)";

    static readonly Regex Front = new(@"^\s*(?:\|\s*)?(?:[A-Za-z]{2,4}|EXYU|NORDIC|MULTI|4K|3D)\s*\|\s*(?=\S)"
        + @"|^\s*(?!IT\s*:\s*(?:CHAPTER|Chapter))" + Tag + @"(?:-" + Tag + @")?(?:\s*:\s*|\s*[-–]\s+)(?=\S)"
        + @"|^\s*[\[(]\s*" + Tag + @"\s*[\])]\s*[:\-–]?\s*(?=\S)", RegexOptions.Compiled);

    static readonly Regex Back = new(@"\s*[\[(]\s*(?:4k|uhd|2160p|1080p|720p|fhd|hd|multi|subs?|dub(?:bed)?)\s*[\])]\s*$|\s+(?:4k|uhd|2160p|1080p|720p|fhd|hd)\s*$|\s+(?-i:MULTI|SUB|DUB)\s*$|\s*\(\d{4}\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>"EN | The Long Journey (2021) 4K" → "The Long Journey".</summary>
    public static string Clean(string name)
    {
        var s = name ?? "";
        for (int i = 0; i < 6; i++)
        {
            var t = Front.Replace(s, "").Trim();
            if (Back.Replace(t, "").Trim() is { Length: > 0 } b) t = b;
            if (t == s) break;
            s = t;
        }
        return s.Length > 0 ? s : (name ?? "").Trim();
    }

    /// <summary>"1.2 GB", "640 MB".</summary>
    public static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";

    /// <summary>
    /// Removes settings files from features that have been taken out of Dingus (they could hold sign-in tokens).
    /// </summary>
    public static void RemoveRetiredFiles()
    {
        foreach (var f in new[] { "stremio.json", "realdebrid.json" })
            try { var p = Path.Combine(AppPaths.Root, f); if (File.Exists(p)) File.Delete(p); } catch (Exception ex) { Log.Error(ex); }
    }
}
