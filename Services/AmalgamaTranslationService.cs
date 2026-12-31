using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpotifyLyricsWallpaper.Services;

public sealed record TranslationPair(string O, string T);
public sealed record TranslationResult(bool Found, string Url, List<TranslationPair> Pairs);

/// <summary>
/// Fetches line-by-line Russian song translations from amalgama-lab.com
/// using its internal JSON catalog endpoints (cascadeSelectBand/Song) and HTML parser.
/// </summary>
public static class AmalgamaTranslationService
{
    private sealed record CascadeItem(string Value, string Text);

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly ConcurrentDictionary<string, List<CascadeItem>> BandsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, List<CascadeItem>> SongsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TranslationResult> ResultCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> LineTransCache = new(StringComparer.OrdinalIgnoreCase);

    // Windows-1251 lookup table for bytes 0x80..0xBF (0xC0..0xFF map directly to U+0410..U+044F)
    private static readonly char[] Cp1251Mid =
    {
        '\u0402','\u0403','\u201A','\u0453','\u201E','\u2026','\u2020','\u2021',
        '\u20AC','\u2030','\u0409','\u2039','\u040A','\u040C','\u040B','\u040F',
        '\u0452','\u2018','\u2019','\u201C','\u201D','\u2022','\u2013','\u2014',
        '\u0098','\u2122','\u0459','\u203A','\u045A','\u045C','\u045B','\u045F',
        '\u00A0','\u040E','\u045E','\u0408','\u00A4','\u0490','\u00A6','\u00A7',
        '\u0401','\u00A9','\u0404','\u00AB','\u00AC','\u00AD','\u00AE','\u0407',
        '\u00B0','\u00B1','\u0406','\u0456','\u0491','\u00B5','\u00B6','\u00B7',
        '\u0451','\u2116','\u0454','\u00BB','\u0458','\u0405','\u0455','\u0457'
    };

    private static readonly Regex RxStringContainer = new(
        @"<div\s+class=""string_container""[^>]*>\s*<div\s+class=""original""[^>]*>([\s\S]*?)</div>\s*<div\s+class=""translate""[^>]*>([\s\S]*?)</div>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RxVtipLink = new(
        @"<a\b[^>]*class=""[^""]*vtip[^""]*""[^>]*>[\s\S]*?</a>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RxTipDiv = new(
        @"<div\b[^>]*class=""[^""]*tip[^""]*""[^>]*>[\s\S]*?</div>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RxSup = new(
        @"<sup\b[^>]*>[\s\S]*?</sup>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RxBr = new(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxTags = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex RxSpaces = new(@"\s+", RegexOptions.Compiled);

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,en;q=0.8");
        return client;
    }

    public static async Task<TranslationResult> FetchTranslationAsync(string artist, string title, CancellationToken ct = default)
    {
        artist = (artist ?? "").Trim();
        title = (title ?? "").Trim();
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            return new TranslationResult(false, "", new List<TranslationPair>());

        // Skip tracks that are already in Russian (Cyrillic title/artist)
        if (HasMostlyCyrillic(title))
            return new TranslationResult(false, "", new List<TranslationPair>());

        var cacheKey = NormKey(artist) + "|" + NormKey(StripSubtitle(title));
        if (ResultCache.TryGetValue(cacheKey, out var cached))
            return cached;

        try
        {
            var result = await ResolveAndFetchAsync(artist, title, ct);
            if (ResultCache.Count > 300) ResultCache.Clear();
            ResultCache[cacheKey] = result;
            return result;
        }
        catch
        {
            return new TranslationResult(false, "", new List<TranslationPair>());
        }
    }

    private static async Task<TranslationResult> ResolveAndFetchAsync(string artist, string title, CancellationToken ct)
    {
        var artistVariants = BuildArtistVariants(artist);
        var titleVariants = BuildTitleVariants(title);
        var triedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Step 1: Resolve artist & song via amalgama-lab.com internal JSON catalog
        var letters = new List<string>();
        foreach (var av in artistVariants)
        {
            AddLetterCandidates(av, letters);
        }

        var bandMatches = new List<(string Letter, CascadeItem Band, int Score)>();
        foreach (var letter in letters)
        {
            var bands = await GetBandsForLetterAsync(letter, ct);
            if (bands.Count == 0) continue;

            foreach (var b in bands)
            {
                int score = ScoreBand(b.Text, b.Value, artistVariants);
                if (score >= 70)
                {
                    bandMatches.Add((letter, b, score));
                }
            }
        }

        bandMatches.Sort((a, b) => b.Score.CompareTo(a.Score));

        foreach (var bm in bandMatches.Take(3))
        {
            var songs = await GetSongsForBandAsync(bm.Letter, bm.Band.Value, ct);
            if (songs.Count == 0) continue;

            CascadeItem? bestSong = null;
            int bestSongScore = 0;
            foreach (var s in songs)
            {
                int sc = ScoreSong(s.Text, s.Value, titleVariants);
                if (sc > bestSongScore)
                {
                    bestSongScore = sc;
                    bestSong = s;
                }
            }

            if (bestSong != null && bestSongScore >= 75)
            {
                string url = $"https://www.amalgama-lab.com/songs/{bm.Letter}{bm.Band.Value}{bestSong.Value}";
                if (triedUrls.Add(url))
                {
                    var pairs = await DownloadAndParseSongAsync(url, ct);
                    if (pairs.Count > 0)
                        return new TranslationResult(true, url, pairs);
                }
            }
        }

        // Step 2: Direct slug fallback in case catalog lookup didn't match
        foreach (var av in artistVariants.Take(2))
        {
            string aSlug = ToAmalgamaSlug(av);
            if (string.IsNullOrEmpty(aSlug)) continue;
            string letter = aSlug[0] + "/";
            foreach (var tv in titleVariants.Take(2))
            {
                string sSlug = ToAmalgamaSlug(tv);
                if (string.IsNullOrEmpty(sSlug)) continue;
                string url = $"https://www.amalgama-lab.com/songs/{letter}{aSlug}/{sSlug}.html";
                if (!triedUrls.Add(url)) continue;
                var pairs = await DownloadAndParseSongAsync(url, ct);
                if (pairs.Count > 0)
                    return new TranslationResult(true, url, pairs);
            }
        }

        return new TranslationResult(false, "", new List<TranslationPair>());
    }

    private static async Task<List<CascadeItem>> GetBandsForLetterAsync(string letter, CancellationToken ct)
    {
        if (BandsCache.TryGetValue(letter, out var cached))
            return cached;

        var url = $"https://www.amalgama-lab.com/fast_song_menu/cascadeSelectBand.php?letter={Uri.EscapeDataString(letter)}";
        var list = await FetchCascadeListAsync(url, ct);
        if (list.Count > 0)
            BandsCache[letter] = list;
        return list;
    }

    private static async Task<List<CascadeItem>> GetSongsForBandAsync(string letter, string bandValue, CancellationToken ct)
    {
        var key = letter + "|" + bandValue;
        if (SongsCache.TryGetValue(key, out var cached))
            return cached;

        var url = $"https://www.amalgama-lab.com/fast_song_menu/cascadeSelectSong.php?letter={Uri.EscapeDataString(letter)}&band={Uri.EscapeDataString(bandValue)}";
        var list = await FetchCascadeListAsync(url, ct);
        if (list.Count > 0)
            SongsCache[key] = list;
        return list;
    }

    private static async Task<List<CascadeItem>> FetchCascadeListAsync(string url, CancellationToken ct)
    {
        var result = new List<CascadeItem>();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.amalgama-lab.com/");

            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return result;

            var json = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(json) || json[0] != '[') return result;

            using var doc = JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var val = el.TryGetProperty("value", out var vEl) ? vEl.GetString() ?? "" : "";
                var txt = el.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(val) && !string.IsNullOrWhiteSpace(txt))
                    result.Add(new CascadeItem(val, WebUtility.HtmlDecode(txt)));
            }
        }
        catch { }
        return result;
    }

    private static async Task<List<TranslationPair>> DownloadAndParseSongAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.amalgama-lab.com/");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new List<TranslationPair>();

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            var charset = resp.Content.Headers.ContentType?.CharSet ?? "";
            string html = charset.Contains("utf-8", StringComparison.OrdinalIgnoreCase)
                ? Encoding.UTF8.GetString(bytes)
                : DecodeWindows1251(bytes);

            return ParseAmalgamaHtml(html);
        }
        catch
        {
            return new List<TranslationPair>();
        }
    }

    internal static List<TranslationPair> ParseAmalgamaHtml(string html)
    {
        var pairs = new List<TranslationPair>();
        if (string.IsNullOrEmpty(html)) return pairs;

        int start = html.IndexOf("id=\"click_area\"", StringComparison.OrdinalIgnoreCase);
        if (start < 0) start = html.IndexOf("id='click_area'", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return pairs;

        string section = html.Substring(start);

        // Stop before a second translation block or footer/notes if present
        int end = section.Length;
        string[] stopMarkers =
        {
            "class='few'",
            "class=\"few\"",
            "class=\"translate few\"",
            "class='translate few'",
            "id=\"quality\"",
            "id=\"author\"",
            "<div class=\"tip\""
        };
        foreach (var marker in stopMarkers)
        {
            // Skip past the opening tag of click_area (first 60 chars)
            int idx = section.IndexOf(marker, 60, StringComparison.OrdinalIgnoreCase);
            if (idx > 0 && idx < end)
            {
                // Back up to the start of the enclosing string_container so we don't include the 2nd title row
                int scIdx = section.LastIndexOf("<div class=\"string_container\"", idx, Math.Min(idx, 300), StringComparison.OrdinalIgnoreCase);
                end = scIdx > 0 ? scIdx : idx;
            }
        }
        section = section.Substring(0, end);

        foreach (Match m in RxStringContainer.Matches(section))
        {
            string orig = CleanHtmlText(m.Groups[1].Value);
            string tran = CleanHtmlText(m.Groups[2].Value);
            if (string.IsNullOrWhiteSpace(orig) || string.IsNullOrWhiteSpace(tran)) continue;
            pairs.Add(new TranslationPair(orig, tran));
        }

        return pairs;
    }

    private static string CleanHtmlText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string s = RxTipDiv.Replace(raw, " ");
        s = RxVtipLink.Replace(s, "");
        s = RxSup.Replace(s, "");
        s = RxBr.Replace(s, " ");
        s = RxTags.Replace(s, "");
        s = WebUtility.HtmlDecode(s);
        s = RxSpaces.Replace(s, " ").Trim();
        return s;
    }

    private static string DecodeWindows1251(byte[] bytes)
    {
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b < 0x80)
                chars[i] = (char)b;
            else if (b >= 0xC0)
                chars[i] = (char)(0x0410 + (b - 0xC0));
            else
                chars[i] = Cp1251Mid[b - 0x80];
        }
        return new string(chars);
    }

    private static List<string> BuildArtistVariants(string artist)
    {
        var list = new List<string>();
        void Add(string v)
        {
            v = v.Trim();
            if (!string.IsNullOrEmpty(v) && !list.Contains(v, StringComparer.OrdinalIgnoreCase))
                list.Add(v);
        }

        Add(artist);
        var noTopic = Regex.Replace(artist, @"\s*-\s*Topic\s*$", "", RegexOptions.IgnoreCase).Trim();
        Add(noTopic);

        // Primary artist before feat / comma / ampersand / semicolon
        var primary = Regex.Split(noTopic, @"\s*(?:,|;|feat\.?|ft\.?|featuring|&|×|\bx\b)\s*", RegexOptions.IgnoreCase)[0].Trim();
        Add(primary);

        // Strip leading "The " / "A "
        foreach (var v in list.ToList())
        {
            var noThe = Regex.Replace(v, @"^(?:the|a|an)\s+", "", RegexOptions.IgnoreCase).Trim();
            Add(noThe);
        }

        return list;
    }

    private static List<string> BuildTitleVariants(string title)
    {
        var list = new List<string>();
        void Add(string v)
        {
            v = v.Trim();
            if (!string.IsNullOrEmpty(v) && !list.Contains(v, StringComparer.OrdinalIgnoreCase))
                list.Add(v);
        }

        Add(title);
        Add(StripSubtitle(title));

        // Also try part before any " - " / " – " / " — " dash suffix (e.g. "Starman - 2012 Remaster" -> "Starman")
        var beforeDash = Regex.Replace(title, @"\s+[-–—]\s+.*$", "").Trim();
        Add(beforeDash);
        Add(StripSubtitle(beforeDash));

        // Fallback without any trailing parentheses/brackets (e.g. "Song (Taylor's Version)")
        var noParens = Regex.Replace(beforeDash, @"\s*[\(\[][^\)\]]*[\)\]]\s*$", "").Trim();
        Add(noParens);

        return list;
    }

    private static string StripSubtitle(string title)
    {
        if (string.IsNullOrEmpty(title)) return "";
        string s = Regex.Replace(title, @"\s*[\(\[][^\)\]]*(?:\b(?:19|20)\d{2}\b|feat\.?|ft\.?|remaster|version|edit|live|acoustic|deluxe|bonus|official|video|audio|lyric|mono|stereo|mix|explicit|clean|single|radio|anniversary|soundtrack|original|demo|instrumental)[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+[-–—]\s+.*(?:\b(?:19|20)\d{2}\b|remaster|live|acoustic|radio|single|edit|version|deluxe|bonus|explicit|clean|mono|stereo|mix|anniversary|soundtrack|original|demo|instrumental|from\s).*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+(?:feat\.?|ft\.?|featuring)\s+.*$", "", RegexOptions.IgnoreCase);
        return s.Trim();
    }

    private static void AddLetterCandidates(string artistVariant, List<string> letters)
    {
        string norm = FoldAscii(artistVariant).ToLowerInvariant();
        foreach (char c in norm)
        {
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                string l = c + "/";
                if (!letters.Contains(l, StringComparer.OrdinalIgnoreCase))
                    letters.Add(l);
                break;
            }
        }
    }

    private static int ScoreBand(string bandText, string bandValue, List<string> artistVariants)
    {
        string bt = NormKey(bandText);
        string btNoThe = StripArticle(bt);
        string bv = NormKey(bandValue.Replace('_', ' ').Trim('/'));
        int best = 0;

        foreach (var av in artistVariants)
        {
            string na = NormKey(av);
            string naNoThe = StripArticle(na);
            if (string.IsNullOrEmpty(na)) continue;

            if (bt == na || bv == na) return 100;
            if (!string.IsNullOrEmpty(naNoThe) && (btNoThe == naNoThe || bv == naNoThe))
                best = Math.Max(best, 96);
            else if (bt.Contains(na) || na.Contains(bt))
            {
                double ratio = (double)Math.Min(bt.Length, na.Length) / Math.Max(1, Math.Max(bt.Length, na.Length));
                if (ratio >= 0.72) best = Math.Max(best, (int)(70 + ratio * 22));
            }
        }

        return best;
    }

    private static int ScoreSong(string songText, string songValue, List<string> titleVariants)
    {
        string cleanText = songText.TrimEnd('*', ' ');
        string st = NormKey(cleanText);
        string stNoArt = StripArticle(st);
        string sv = NormKey(songValue.Replace(".html", "", StringComparison.OrdinalIgnoreCase).Replace('_', ' '));
        int best = 0;

        foreach (var tv in titleVariants)
        {
            string nt = NormKey(tv);
            string ntNoArt = StripArticle(nt);
            if (string.IsNullOrEmpty(nt)) continue;

            if (st == nt || sv == nt) return 100;
            if (!string.IsNullOrEmpty(ntNoArt) && (stNoArt == ntNoArt || sv == ntNoArt))
                best = Math.Max(best, 95);
            else
            {
                // Also compare without parentheses (e.g. "Song (Part 1)" vs "Song")
                string stNoPar = NormKey(Regex.Replace(cleanText, @"\([^)]*\)", " "));
                if (!string.IsNullOrEmpty(stNoPar) && stNoPar == nt)
                    best = Math.Max(best, 92);
                else
                {
                    double sim = TokenSimilarity(st, nt);
                    if (sim >= 0.75) best = Math.Max(best, (int)(65 + sim * 28));
                }
            }
        }

        return best;
    }

    private static double TokenSimilarity(string a, string b)
    {
        var ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (ta.Length == 0 || tb.Length == 0) return 0;
        var setA = new HashSet<string>(ta);
        var setB = new HashSet<string>(tb);
        int inter = 0;
        foreach (var w in setA) if (setB.Contains(w)) inter++;
        return (2.0 * inter) / (setA.Count + setB.Count);
    }

    private static string StripArticle(string norm)
    {
        if (norm.StartsWith("the ", StringComparison.Ordinal)) return norm[4..];
        if (norm.StartsWith("a ", StringComparison.Ordinal)) return norm[2..];
        if (norm.StartsWith("an ", StringComparison.Ordinal)) return norm[3..];
        return norm;
    }

    private static string ToAmalgamaSlug(string s)
    {
        string f = FoldAscii(s).ToLowerInvariant();
        f = Regex.Replace(f, @"['’‘`´ʼ′‛‚]", "");
        f = Regex.Replace(f, @"[^a-z0-9]+", "_").Trim('_');
        return f;
    }

    private static string NormKey(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string f = FoldAscii(s).ToLowerInvariant();
        var sb = new StringBuilder(f.Length);
        bool prevSpace = false;
        foreach (char c in f)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                prevSpace = false;
            }
            else if (c is '\'' or '’' or '‘' or '`' or '´' or 'ʼ' or '′' or '‛' or '‚')
            {
                // Drop all apostrophe / single-quote variants so "I'll" == "I‘ll" == "Ill"
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    private static string FoldAscii(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("æ", "ae").Replace("Æ", "Ae")
             .Replace("ø", "o").Replace("Ø", "O")
             .Replace("ß", "ss").Replace("$", "s");
        string norm = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(norm.Length);
        foreach (char c in norm)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private static bool HasMostlyCyrillic(string s)
    {
        int cyr = 0, lat = 0;
        foreach (char c in s)
        {
            if ((c >= '\u0400' && c <= '\u04FF')) cyr++;
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) lat++;
        }
        return cyr > 0 && cyr >= lat;
    }

    /// <summary>
    /// Batch-translates unique lyric lines to Russian via Google Translate (clients5)
    /// with MyMemory fallback. Used both for songs absent from Amalgama-lab and to fill
    /// individual unmatched lines inside partially-matched songs.
    /// </summary>
    public static async Task<Dictionary<string, string>> TranslateLinesToRussianAsync(
        IReadOnlyList<string> rawLines,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (rawLines == null || rawLines.Count == 0) return result;

        var pending = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in rawLines)
        {
            var line = (raw ?? "").Trim();
            if (string.IsNullOrWhiteSpace(line) || line == "♪" || HasMostlyCyrillic(line)) continue;
            if (!seen.Add(line)) continue;

            if (LineTransCache.TryGetValue(line, out var cached))
            {
                if (!string.IsNullOrWhiteSpace(cached)) result[line] = cached;
            }
            else
            {
                pending.Add(line);
            }
        }

        if (pending.Count == 0) return result;

        // Chunk pending lines into small URL-safe batches (~14 lines / ~900 chars per request)
        var batches = new List<List<string>>();
        var cur = new List<string>();
        int curChars = 0;
        foreach (var line in pending)
        {
            if (cur.Count >= 14 || (curChars + line.Length > 850 && cur.Count > 0))
            {
                batches.Add(cur);
                cur = new List<string>();
                curChars = 0;
            }
            cur.Add(line);
            curChars += line.Length + 2;
        }
        if (cur.Count > 0) batches.Add(cur);

        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            var translated = await TryGoogleClients5BatchAsync(batch, ct);

            // If batch split didn't preserve exact line count, fall back per-line or MyMemory
            if (translated == null || translated.Count != batch.Count)
            {
                translated = new List<string>(batch.Count);
                foreach (var line in batch)
                {
                    var single = await TryGoogleClients5SingleAsync(line, ct)
                                 ?? await TryMyMemorySingleAsync(line, ct)
                                 ?? "";
                    translated.Add(single);
                }
            }

            if (LineTransCache.Count > 4000) LineTransCache.Clear();
            for (int i = 0; i < batch.Count; i++)
            {
                var orig = batch[i];
                var tr = (translated[i] ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(tr) && !string.Equals(tr, orig, StringComparison.OrdinalIgnoreCase))
                {
                    LineTransCache[orig] = tr;
                    result[orig] = tr;
                }
            }
        }

        return result;
    }

    private static async Task<List<string>?> TryGoogleClients5BatchAsync(List<string> lines, CancellationToken ct)
    {
        try
        {
            string joined = string.Join("\n", lines.Select(l => l.Replace("\r", " ").Replace("\n", " ")));
            string url = "https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl=ru&q=" + Uri.EscapeDataString(joined);
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct);
            var text = ExtractClients5Text(json);
            if (string.IsNullOrWhiteSpace(text)) return null;

            var parts = text.Split('\n').Select(s => s.Trim()).ToList();
            return parts.Count == lines.Count ? parts : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryGoogleClients5SingleAsync(string line, CancellationToken ct)
    {
        try
        {
            string url = "https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl=ru&q=" + Uri.EscapeDataString(line);
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct);
            return ExtractClients5Text(json);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractClients5Text(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                var first = root[0];
                if (first.ValueKind == JsonValueKind.Array && first.GetArrayLength() > 0 && first[0].ValueKind == JsonValueKind.String)
                    return first[0].GetString();
                if (first.ValueKind == JsonValueKind.String)
                    return first.GetString();
            }
        }
        catch { }
        return null;
    }

    private static async Task<string?> TryMyMemorySingleAsync(string line, CancellationToken ct)
    {
        try
        {
            string url = "https://api.mymemory.translated.net/get?langpair=en|ru&q=" + Uri.EscapeDataString(line);
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("responseData", out var rd) &&
                rd.TryGetProperty("translatedText", out var tt) &&
                tt.ValueKind == JsonValueKind.String)
            {
                var s = WebUtility.HtmlDecode(tt.GetString() ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(s) && !s.StartsWith("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
                    return s;
            }
        }
        catch { }
        return null;
    }
}
