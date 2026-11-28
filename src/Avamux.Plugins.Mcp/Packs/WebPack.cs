using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Avamux.Plugins;
using static Avamux.Plugins.Mcp.Packs.ToolKit;

namespace Avamux.Plugins.Mcp.Packs;

/// <summary>
/// The web for models: fetching a page as markdown (read in parts, like a long file) and searching. Searches go to a
/// SearXNG server when the plugin's <c>searxngUrl</c> option names one, else to DuckDuckGo's plain HTML page.
/// </summary>
internal static class WebPack
{
    public const string SearxngOption = "searxngUrl";
    private const int MaxDownload = 8 * 1024 * 1024;
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(15);

    public static AiToolPack Create(Func<string, string?> option, HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = true, MaxAutomaticRedirections = 10 })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) avamux");
        http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,text/markdown,text/plain,application/json;q=0.9,*/*;q=0.8");
        // Pages fetched lately, as text, so reading on (offset) does not fetch again.
        var pages = new Dictionary<string, (DateTime At, string Text)>();
        return new AiToolPack
        {
            Id = "web", Name = "Web", Category = AiToolCategories.Web,
            Description = "Fetch web pages as markdown, and search the web.",
            Tools =
            [
                new AiTool
                {
                    Name = "fetch",
                    Description = $"Fetch a web page or file from a URL. HTML comes back as markdown (the page's main part, without scripts and menus); text and JSON as they are; pictures as pictures. Long pages come in parts of {MaxLines} lines or {MaxBytes / 1024}KB: use offset to read on.",
                    Snippet = "Fetch a web page as markdown",
                    Guidelines = ["Use fetch to read a page from a URL (web_search finds them); read on with offset when it says there is more"],
                    InputSchema = Schema(("url", "string", "The address (http or https).", true), ("offset", "number", "Line to start from (1-indexed), to read on.", false),
                        ("limit", "number", "Most lines to return.", false), ("raw", "boolean", "The HTML as it is, not markdown.", false)),
                    Risk = AiToolRisk.Network,
                    Run = call => Guard(() => FetchAsync(http, pages, call)),
                },
                new AiTool
                {
                    Name = "web_search",
                    Description = "Search the web. Returns the top results: title, address and a snippet each. Fetch a result to read it.",
                    Snippet = "Search the web",
                    InputSchema = Schema(("query", "string", "What to search for.", true), ("count", "number", "How many results (default 8, at most 20).", false)),
                    Risk = AiToolRisk.Network,
                    Run = call => Guard(() => SearchAsync(http, option(SearxngOption), call)),
                },
            ],
        };
    }

    private static Uri Address(string text)
    {
        text = text.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ToolInputException($"'{text}' is not an http or https address.");
        return uri;
    }

    private static async Task<AiToolResult> FetchAsync(HttpClient http, Dictionary<string, (DateTime At, string Text)> pages, AiToolCall call)
    {
        var uri = Address(Require(call.Input, "url"));
        var raw = Bool(call.Input, "raw");
        var key = (raw ? "raw:" : "") + uri.AbsoluteUri;
        string? text = null;
        lock (pages)
        {
            foreach (var old in pages.Where(p => DateTime.UtcNow - p.Value.At > Keep).Select(p => p.Key).ToList()) pages.Remove(old);
            if (pages.TryGetValue(key, out var kept)) text = kept.Text;
        }
        if (text is null)
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, call.Cancel);
            var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            var bytes = await ReadAsync(response.Content, call.Cancel);
            var final = response.RequestMessage?.RequestUri ?? uri;
            if (!response.IsSuccessStatusCode)
                return AiToolResult.Error($"{(int)response.StatusCode} {response.ReasonPhrase} from {final}" + (bytes.Length > 0 && IsText(type) ? "\n\n" + Limit(Encode(bytes, response.Content.Headers.ContentType).Trim()) : ""));
            if (type.StartsWith("image/", StringComparison.Ordinal) && type != "image/svg+xml")
            {
                var file = Save(call, final, bytes, type);
                return new AiToolResult { Text = $"{final} is a picture [{type}, {bytes.Length:N0} bytes, saved to {file}]", Files = [new AiAttachment(file, type, Path.GetFileName(file))] };
            }
            if (!IsText(type) && !LooksLikeText(bytes))
            {
                var file = Save(call, final, bytes, type);
                return AiToolResult.Ok($"{final} is not text ({(type.Length > 0 ? type : "unknown type")}, {bytes.Length:N0} bytes). It was saved to {file}, for other tools to read.");
            }
            var body = Encode(bytes, response.Content.Headers.ContentType);
            text = !raw && (type.Contains("html") || (type.Length == 0 && body.TrimStart().StartsWith('<'))) ? Markdown(body, final) : body;
            text = $"URL: {final}\n\n{text.Trim()}";
            lock (pages) pages[key] = (DateTime.UtcNow, text);
        }
        return AiToolResult.Ok(Page(text, Int(call.Input, "offset"), Int(call.Input, "limit")));
    }

    /// <summary>Part of a long text, as read gives it: from a line, at most so many lines or bytes, saying how to read on.</summary>
    internal static string Page(string text, int? offset, int? limit)
    {
        var lines = SplitLines(text).Select(Clip).ToList();
        var start = Math.Max(1, offset ?? 1);
        if (start > lines.Count) return $"Offset {start} is beyond the end ({lines.Count} lines).";
        var (kept, n, _) = Head(lines.Skip(start - 1).ToList(), Math.Min(MaxLines, limit is > 0 and var l ? l : MaxLines));
        var end = start + n - 1;
        return end < lines.Count ? $"{kept}\n\n[Lines {start}–{end} of {lines.Count}. Use offset={end + 1} to read on.]" : kept;
    }

    private static async Task<byte[]> ReadAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            memory.Write(buffer, 0, read);
            if (memory.Length > MaxDownload) break;
        }
        return memory.ToArray();
    }

    private static bool IsText(string type) =>
        type.StartsWith("text/", StringComparison.Ordinal) || type.Contains("json") || type.Contains("xml") || type.Contains("javascript") || type.Contains("yaml") || type.Contains("toml");

    private static bool LooksLikeText(byte[] bytes) => bytes.Length > 0 && !bytes.Take(4096).Contains((byte)0);

    private static string Encode(byte[] bytes, MediaTypeHeaderValue? type)
    {
        try { if (type?.CharSet is { Length: > 0 } cs) return Encoding.GetEncoding(cs.Trim('"')).GetString(bytes); }
        catch (ArgumentException) { }
        return Encoding.UTF8.GetString(bytes);
    }

    private static string Save(AiToolCall call, Uri from, byte[] bytes, string type)
    {
        var dir = Path.Combine(call.StateDirectory ?? Path.GetTempPath(), "tool-output");
        Directory.CreateDirectory(dir);
        var name = Path.GetFileName(from.AbsolutePath);
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) name = "download" + (type.Split('/') is [_, var ext] ? "." + ext.Split('+')[0] : "");
        var file = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{name}");
        File.WriteAllBytes(file, bytes);
        return file;
    }

    /// <summary>A page's main part as markdown: without scripts, styles, menus and footers, with links made absolute.</summary>
    internal static string Markdown(string html, Uri baseUri)
    {
        var document = new HtmlParser().ParseDocument(html);
        var title = document.Title?.Trim();
        foreach (var e in document.QuerySelectorAll("script, style, noscript, template, svg, canvas, iframe, object, embed, link, meta, button, input, select, textarea").ToList()) e.Remove();
        foreach (var a in document.QuerySelectorAll("a[href]")) if (Absolute(a.GetAttribute("href"), baseUri) is { } href) a.SetAttribute("href", href);
        foreach (var img in document.QuerySelectorAll("img[src]")) if (Absolute(img.GetAttribute("src"), baseUri) is { } src) img.SetAttribute("src", src);
        IElement? root = document.QuerySelector("main") ?? document.QuerySelector("[role=main]")
            ?? document.QuerySelectorAll("article").OrderByDescending(a => a.TextContent.Length).FirstOrDefault();
        if (root is null || root.TextContent.Trim().Length < 200)
        {
            root = document.Body;
            foreach (var e in root?.QuerySelectorAll("nav, aside, footer, header, [role=navigation], [role=banner], [role=contentinfo], [aria-hidden=true]").ToList() ?? []) e.Remove();
        }
        else foreach (var e in root.QuerySelectorAll("nav, aside, [role=navigation]").ToList()) e.Remove();
        var config = new ReverseMarkdown.Config { GithubFlavored = true };
        config.Tags.Unknown = ReverseMarkdown.Config.UnknownTagsOption.Bypass;
        config.Links.SmartHref = true;
        config.Formatting.RemoveComments = true;
        var converter = new ReverseMarkdown.Converter(config);
        var markdown = converter.Convert(root?.InnerHtml ?? "");
        // Fewer blank lines than converters leave.
        var lines = SplitLines(markdown).Select(l => l.TrimEnd()).ToList();
        var sb = new StringBuilder();
        if (title is { Length: > 0 } && !markdown.TrimStart().StartsWith("# " + title, StringComparison.Ordinal)) sb.Append("# ").Append(title).Append("\n\n");
        var blank = 0;
        foreach (var line in lines)
        {
            blank = line.Length == 0 ? blank + 1 : 0;
            if (blank < 2) sb.Append(line).Append('\n');
        }
        return sb.ToString().Trim();
    }

    private static string? Absolute(string? href, Uri baseUri) =>
        href is { Length: > 0 } && !href.StartsWith('#') && !href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(baseUri, href, out var abs) ? abs.AbsoluteUri : null;

    internal sealed record Hit(string Title, string Url, string Snippet);

    private static async Task<AiToolResult> SearchAsync(HttpClient http, string? searxng, AiToolCall call)
    {
        var query = Require(call.Input, "query").Trim();
        var count = Math.Clamp(Int(call.Input, "count") ?? 8, 1, 20);
        List<Hit> hits;
        string engine;
        if (searxng is { Length: > 0 })
        {
            engine = "SearXNG";
            var url = searxng.TrimEnd('/') + "/search?format=json&q=" + Uri.EscapeDataString(query);
            using var response = await http.GetAsync(url, call.Cancel);
            if (!response.IsSuccessStatusCode) return AiToolResult.Error($"SearXNG at {searxng} answered {(int)response.StatusCode} {response.ReasonPhrase} (is JSON output on in its settings.yml: search.formats?).");
            hits = Searxng(await response.Content.ReadAsStringAsync(call.Cancel));
        }
        else
        {
            engine = "DuckDuckGo";
            using var form = new FormUrlEncodedContent([new("q", query), new("kl", "wt-wt")]);
            using var response = await http.PostAsync("https://html.duckduckgo.com/html/", form, call.Cancel);
            if (!response.IsSuccessStatusCode) return AiToolResult.Error($"DuckDuckGo answered {(int)response.StatusCode} {response.ReasonPhrase}. A SearXNG server of your own avoids this: avamux mcp option {SearxngOption} <its address>.");
            hits = DuckDuckGo(await response.Content.ReadAsStringAsync(call.Cancel));
        }
        if (hits.Count == 0) return AiToolResult.Ok($"No results for \"{query}\" ({engine}).");
        var sb = new StringBuilder();
        var i = 0;
        foreach (var h in hits.Take(count))
        {
            sb.Append(++i).Append(". ").Append(h.Title).Append('\n').Append("   ").Append(h.Url).Append('\n');
            if (h.Snippet.Length > 0) sb.Append("   ").Append(h.Snippet).Append('\n');
            sb.Append('\n');
        }
        return AiToolResult.Ok(sb.ToString().TrimEnd());
    }

    internal static List<Hit> Searxng(string json)
    {
        var hits = new List<Hit>();
        if (JsonNode.Parse(json)?["results"] is not JsonArray results) return hits;
        foreach (var r in results.OfType<JsonObject>())
            if (Str(r, "url") is { Length: > 0 } url) hits.Add(new Hit(Squash(Str(r, "title") ?? url), url, Squash(Str(r, "content") ?? "")));
        return hits;
    }

    internal static List<Hit> DuckDuckGo(string html)
    {
        var document = new HtmlParser().ParseDocument(html);
        var hits = new List<Hit>();
        foreach (var result in document.QuerySelectorAll(".result"))
        {
            if (result.ClassList.Contains("result--ad")) continue;
            if (result.QuerySelector("a.result__a") is not { } link) continue;
            var href = link.GetAttribute("href") ?? "";
            // Results link through DuckDuckGo (//duckduckgo.com/l/?uddg=<the address>).
            if (href.Contains("uddg=", StringComparison.Ordinal))
            {
                var q = href[(href.IndexOf('?') + 1)..].Split('&').FirstOrDefault(p => p.StartsWith("uddg=", StringComparison.Ordinal));
                if (q is not null) href = Uri.UnescapeDataString(q[5..]);
            }
            if (href.StartsWith("//", StringComparison.Ordinal)) href = "https:" + href;
            if (!href.StartsWith("http", StringComparison.Ordinal) || href.Contains("duckduckgo.com/y.js", StringComparison.Ordinal)) continue;
            hits.Add(new Hit(Squash(link.TextContent), href, Squash(result.QuerySelector(".result__snippet")?.TextContent ?? "")));
        }
        return hits;
    }

    private static string Squash(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
