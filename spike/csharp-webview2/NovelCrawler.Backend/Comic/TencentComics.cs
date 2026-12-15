using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;

namespace NovelCrawler.Backend.Comic;

/// <summary>
/// 腾讯动漫（m.ac.qq.com）。
/// 解析逻辑移植自 Haleydu/Cimoc（GPL-3.0，与本项目同许可证）
/// app/src/main/java/com/haleydu/cimoc/source/Tencent.java @ 891eb3f7。
/// 站点改版后适配：移动端 HTML（iPhone UA）搜索/详情/目录；章节图片列表由页面
/// `data: '...'` 混淆串承载——先求值 `window["no"+"nce"]` 表达式得到 nonce，
/// 按 `\d+[a-zA-Z]+` 匹配结果逆序删除若干字符，再 Base64 解 JSON 取 picture[].url。
/// </summary>
public static class TencentComics
{
    private const string BaseUrl = "https://m.ac.qq.com";
    private const string SourceGroup = "tencent";
    private const string MobileUa =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 16_0 like Mac OS X) AppleWebKit/605.1.15 " +
        "(KHTML, like Gecko) Version/16.0 Mobile/15E148 Safari/604.1";

    private static Dictionary<string, string> Headers(string? referer = null) => new(StringComparer.Ordinal)
    {
        ["User-Agent"] = MobileUa,
        ["Referer"] = referer ?? BaseUrl + "/",
        ["Accept-Language"] = "zh-CN,zh;q=0.9",
    };

    public static List<ComicSearchHit> Search(ComicHttp http, string keyword, int limit = 20)
    {
        var url = $"{BaseUrl}/search/result?word={Uri.EscapeDataString(keyword ?? "")}";
        var response = http.Get(url, "GET", Headers(), null, timeout: 20, retries: 2, group: SourceGroup);
        if (response.Status != 200) throw new ComicSourceException($"腾讯动漫 搜索失败 HTTP {response.Status}");
        var parser = new HtmlParser();
        var document = parser.ParseDocument(response.Text);
        var output = new List<ComicSearchHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in document.QuerySelectorAll("li.comic-item"))
        {
            var link = item.QuerySelector("a.comic-link") ?? item.QuerySelector("a[href*='/comic/index/id/']");
            var href = (link?.GetAttribute("href") ?? "").Trim();
            var match = Regex.Match(href, @"/comic/index/id/(\d+)");
            if (!match.Success || !seen.Add(match.Groups[1].Value)) continue;
            var title = (item.QuerySelector(".comic-title")?.TextContent ?? "").Trim();
            if (title.Length == 0) title = match.Groups[1].Value;
            var image = item.QuerySelector("img.cover-image") ?? item.QuerySelector("img");
            var cover = (image?.GetAttribute("src") ?? image?.GetAttribute("data-src") ?? "").Trim();
            if (cover.StartsWith("//", StringComparison.Ordinal)) cover = "https:" + cover;
            var desc = (item.QuerySelector(".comic-desc")?.TextContent ?? "").Trim();
            output.Add(new ComicSearchHit(match.Groups[1].Value, title, cover, "zh", desc));
            if (output.Count >= Math.Max(1, limit)) break;
        }
        return output;
    }

    public static List<ComicChapterHit> Chapters(ComicHttp http, string comicId)
    {
        var id = (comicId ?? "").Trim().Trim('/');
        if (id.Length == 0) throw new ComicSourceException("腾讯动漫 缺少漫画 ID");
        var url = $"{BaseUrl}/comic/chapterList/id/{Uri.EscapeDataString(id)}";
        var response = http.Get(url, "GET", Headers(), null, timeout: 20, retries: 2, group: SourceGroup);
        if (response.Status != 200) throw new ComicSourceException($"腾讯动漫 目录获取失败 HTTP {response.Status}");
        var parser = new HtmlParser();
        var document = parser.ParseDocument(response.Text);
        var items = new List<(long Seq, string Id, string Title)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var anchor in document.QuerySelectorAll("a.chapter-link[href*='/chapter/index/'], li.chapter-item a[href*='/chapter/index/']"))
        {
            var href = (anchor.GetAttribute("href") ?? "").Trim();
            var match = Regex.Match(href, @"/chapter/index/id/(\d+)/cid/(\d+)");
            if (!match.Success) continue;
            var epId = match.Groups[2].Value;
            if (!seen.Add(epId)) continue;
            var title = Regex.Replace(anchor.TextContent ?? "", @"\s+", " ").Trim();
            if (title.Length == 0) title = epId;
            var seqText = (anchor.GetAttribute("data-seq") ?? "").Trim();
            if (seqText.Length == 0) seqText = (anchor.GetAttribute("data-cid") ?? "").Trim();
            long seq;
            if (!long.TryParse(seqText, NumberStyles.Integer, CultureInfo.InvariantCulture, out seq))
            {
                long.TryParse(epId, NumberStyles.Integer, CultureInfo.InvariantCulture, out seq);
            }
            items.Add((seq, epId, title));
        }
        if (items.Count == 0) throw new ComicSourceException("腾讯动漫 目录为空(站点可能已改版)");
        var ordered = items.OrderBy(item => item.Seq).ToList();
        var output = new List<ComicChapterHit>();
        foreach (var (_, epId, title) in ordered)
        {
            output.Add(new ComicChapterHit($"{id}:{epId}", title, "", title, "zh"));
        }
        return output;
    }

    public static List<string> Pages(ComicHttp http, string comicId, string chapterId)
    {
        ComicSourceException? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return PagesOnce(http, comicId, chapterId);
            }
            catch (ComicSourceException ex)
            {
                last = ex;
            }
        }
        throw last ?? new ComicSourceException("腾讯动漫 图片列表解析失败");
    }

    private static List<string> PagesOnce(ComicHttp http, string comicId, string chapterId)
    {
        var id = (comicId ?? "").Trim();
        var ep = (chapterId ?? "").Trim();
        if (id.Length == 0 || ep.Length == 0) throw new ComicSourceException("腾讯动漫 缺少漫画或章节 ID");
        if (ep.Contains(':', StringComparison.Ordinal)) ep = ep[(ep.LastIndexOf(':') + 1)..];
        var url = $"{BaseUrl}/chapter/index/id/{Uri.EscapeDataString(id)}/cid/{Uri.EscapeDataString(ep)}";
        var response = http.Get(url, "GET", Headers(BaseUrl + "/"), null, timeout: 25, retries: 2, group: SourceGroup);
        if (response.Status != 200) throw new ComicSourceException($"腾讯动漫 章节页获取失败 HTTP {response.Status}");
        var html = response.Text;

        var data = "";
        foreach (Match match in Regex.Matches(html, @"data:\s*'([^']+)'"))
        {
            var candidate = match.Groups[1].Value;
            if (candidate.Length < 80) continue;
            data = candidate;
            break;
        }
        if (data.Length == 0) throw new ComicSourceException("腾讯动漫 章节页缺少图片数据(可能已改版)");

        var nonceMatch = Regex.Match(html, @"<script>\s*window\[[^\]]*\]\s*=\s*(.*?)</script>", RegexOptions.Singleline);
        if (!nonceMatch.Success)
        {
            nonceMatch = Regex.Match(html, @"<script>window.*?=(.*?)</script>", RegexOptions.Singleline);
        }
        if (nonceMatch.Success)
        {
            var nonce = EvaluateNonce(nonceMatch.Groups[1].Value);
            var matches = Regex.Matches(nonce, @"\d+[a-zA-Z]+");
            for (var i = matches.Count - 1; i >= 0; i--)
            {
                var token = matches[i].Value;
                var digits = Regex.Match(token, @"^\d+").Value;
                var letters = Regex.Replace(token, @"\d+", "");
                int raw;
                if (!int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out raw)) continue;
                var pos = raw & 255;
                if (pos >= data.Length) continue;
                var len = Math.Min(letters.Length, data.Length - pos);
                data = data[..pos] + data[(pos + len)..];
            }
        }

        if (data.Length % 4 != 0) data += new string('=', (4 - data.Length % 4) % 4);
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(data.Replace('-', '+').Replace('_', '/'));
        }
        catch (FormatException)
        {
            throw new ComicSourceException("腾讯动漫 图片数据 Base64 解码失败");
        }
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(Encoding.UTF8.GetString(bytes));
        }
        catch (JsonException ex)
        {
            throw new ComicSourceException("腾讯动漫 图片数据非 JSON: " + ex.Message);
        }
        var picture = node?["picture"] as JsonArray;
        var output = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in picture ?? new JsonArray())
        {
            if (item is not JsonObject obj) continue;
            var link = JsonUtil.Str(obj["url"]).Trim();
            if (link.StartsWith("//", StringComparison.Ordinal)) link = "https:" + link;
            if (link.StartsWith("http", StringComparison.Ordinal) && seen.Add(link)) output.Add(link);
        }
        if (output.Count == 0) throw new ComicSourceException("腾讯动漫 未解析到章节图片");
        return output;
    }

    /// <summary>
    /// 求值页面 nonce 表达式：字符串字面量 + `(+eval("算术表达式")).toString()` 拼接。
    /// 仅支持 Cimoc 端使用的数字/字符串拼接场景，不执行任意脚本。
    /// </summary>
    private static string EvaluateNonce(string expression)
    {
        var builder = new StringBuilder();
        var i = 0;
        while (i < expression.Length)
        {
            var ch = expression[i];
            if (ch == '"' || ch == '\'')
            {
                var value = ReadJsString(expression, ref i);
                builder.Append(value);
                continue;
            }
            if (expression.AsSpan(i).StartsWith("eval(", StringComparison.Ordinal))
            {
                var j = expression.IndexOf('"', i);
                if (j < 0) j = expression.IndexOf('\'', i);
                if (j < 0)
                {
                    i += 5;
                    continue;
                }
                var probe = j;
                var inner = ReadJsString(expression, ref probe);
                var number = JsArithmetic.Evaluate(inner);
                builder.Append(FormatJsNumber(number));
                i = probe;
                continue;
            }
            i++;
        }
        return builder.ToString();
    }

    private static string ReadJsString(string text, ref int index)
    {
        var quote = text[index];
        index++;
        var builder = new StringBuilder();
        while (index < text.Length && text[index] != quote)
        {
            if (text[index] == '\\' && index + 1 < text.Length)
            {
                var next = text[index + 1];
                builder.Append(next switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    _ => next,
                });
                index += 2;
            }
            else
            {
                builder.Append(text[index]);
                index++;
            }
        }
        if (index < text.Length) index++;
        return builder.ToString();
    }

    private static string FormatJsNumber(double value)
    {
        if (Math.Abs(value - Math.Truncate(value)) < 1e-9 && Math.Abs(value) < 9e15)
        {
            return ((long)Math.Truncate(value)).ToString(CultureInfo.InvariantCulture);
        }
        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 极简 JS 数值表达式求值，仅供 nonce 的 eval("...") 使用：
    /// 支持算术/位运算/逻辑非/比较/三元、parseInt/Number、Math.* 与字符串 charCodeAt/substring/length。
    /// </summary>
    private static class JsArithmetic
    {
        private static readonly Regex CharCodePattern =
            new(@"'([^']*)'\s*\.\s*charCodeAt\(\s*(\d*)\s*\)", RegexOptions.Compiled);
        private static readonly Regex SubstringPattern =
            new(@"'([^']*)'\s*\.\s*substring\(\s*(\d+)\s*\)", RegexOptions.Compiled);
        private static readonly Regex LengthPattern =
            new(@"'([^']*)'\s*\.\s*length", RegexOptions.Compiled);

        private static string Preprocess(string expression)
        {
            // 挑战脚本里的环境探测（!!document.getElementsByTagName('html') 等）在浏览器恒为真
            if (expression.Contains("document.", StringComparison.Ordinal)) return "1";
            var text = expression;
            text = CharCodePattern.Replace(text, match =>
            {
                var str = match.Groups[1].Value;
                var index = 0;
                int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out index);
                return (index >= 0 && index < str.Length
                    ? (int)str[index]
                    : 0).ToString(CultureInfo.InvariantCulture);
            });
            text = SubstringPattern.Replace(text, match =>
            {
                var str = match.Groups[1].Value;
                var index = 0;
                int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out index);
                var sub = index >= 0 && index < str.Length ? str[index..] : "";
                return double.TryParse(sub, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    ? FormatJsNumber(number)
                    : "0";
            });
            text = LengthPattern.Replace(text,
                match => match.Groups[1].Value.Length.ToString(CultureInfo.InvariantCulture));
            return text;
        }

        private static List<string> Tokenize(string text)
        {
            var tokens = new List<string>();
            var i = 0;
            while (i < text.Length)
            {
                var ch = text[i];
                if (char.IsWhiteSpace(ch))
                {
                    i++;
                    continue;
                }
                if (char.IsDigit(ch) || (ch == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
                {
                    var start = i;
                    while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;
                    tokens.Add(text[start..i]);
                    continue;
                }
                if (char.IsLetter(ch) || ch is '_' or '$')
                {
                    var start = i;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '$')) i++;
                    tokens.Add(text[start..i]);
                    continue;
                }
                if (i + 1 < text.Length)
                {
                    var two = text.Substring(i, 2);
                    if (two is "&&" or "||" or "==" or "!=" or "<=" or ">=")
                    {
                        tokens.Add(two);
                        i += 2;
                        continue;
                    }
                }
                tokens.Add(ch.ToString());
                i++;
            }
            return tokens;
        }

        public static double Evaluate(string expression)
        {
            try
            {
                var tokens = Tokenize(Preprocess(expression));
                var pos = 0;
                return ParseTernary(tokens, ref pos);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static string? Peek(List<string> tokens, int pos) => pos < tokens.Count ? tokens[pos] : null;

        private static double ParseTernary(List<string> tokens, ref int pos)
        {
            var condition = ParseOr(tokens, ref pos);
            if (Peek(tokens, pos) != "?") return condition;
            pos++;
            var whenTrue = ParseTernary(tokens, ref pos);
            if (Peek(tokens, pos) == ":") pos++;
            var whenFalse = ParseTernary(tokens, ref pos);
            return condition != 0 ? whenTrue : whenFalse;
        }

        private static double ParseOr(List<string> tokens, ref int pos)
        {
            var value = ParseAnd(tokens, ref pos);
            while (Peek(tokens, pos) == "||")
            {
                pos++;
                var right = ParseAnd(tokens, ref pos);
                value = value != 0 || right != 0 ? 1 : 0;
            }
            return value;
        }

        private static double ParseAnd(List<string> tokens, ref int pos)
        {
            var value = ParseBitOr(tokens, ref pos);
            while (Peek(tokens, pos) == "&&")
            {
                pos++;
                var right = ParseBitOr(tokens, ref pos);
                value = value != 0 && right != 0 ? 1 : 0;
            }
            return value;
        }

        private static double ParseBitOr(List<string> tokens, ref int pos)
        {
            var value = ParseBitXor(tokens, ref pos);
            while (Peek(tokens, pos) == "|")
            {
                pos++;
                var right = ParseBitXor(tokens, ref pos);
                value = unchecked((long)value | (long)right);
            }
            return value;
        }

        private static double ParseBitXor(List<string> tokens, ref int pos)
        {
            var value = ParseBitAnd(tokens, ref pos);
            while (Peek(tokens, pos) == "^")
            {
                pos++;
                var right = ParseBitAnd(tokens, ref pos);
                value = unchecked((long)value ^ (long)right);
            }
            return value;
        }

        private static double ParseBitAnd(List<string> tokens, ref int pos)
        {
            var value = ParseEquality(tokens, ref pos);
            while (Peek(tokens, pos) == "&")
            {
                pos++;
                var right = ParseEquality(tokens, ref pos);
                value = unchecked((long)value & (long)right);
            }
            return value;
        }

        private static double ParseEquality(List<string> tokens, ref int pos)
        {
            var value = ParseRelational(tokens, ref pos);
            while (Peek(tokens, pos) is "==" or "!=")
            {
                var op = tokens[pos++];
                var right = ParseRelational(tokens, ref pos);
                var equals = Math.Abs(value - right) < 1e-9;
                value = (op == "==" ? equals : !equals) ? 1 : 0;
            }
            return value;
        }

        private static double ParseRelational(List<string> tokens, ref int pos)
        {
            var value = ParseAdditive(tokens, ref pos);
            while (Peek(tokens, pos) is "<" or ">" or "<=" or ">=")
            {
                var op = tokens[pos++];
                var right = ParseAdditive(tokens, ref pos);
                value = op switch
                {
                    "<" => value < right ? 1 : 0,
                    ">" => value > right ? 1 : 0,
                    "<=" => value <= right ? 1 : 0,
                    _ => value >= right ? 1 : 0,
                };
            }
            return value;
        }

        private static double ParseAdditive(List<string> tokens, ref int pos)
        {
            var value = ParseMultiplicative(tokens, ref pos);
            while (Peek(tokens, pos) is "+" or "-")
            {
                var op = tokens[pos++];
                var right = ParseMultiplicative(tokens, ref pos);
                value = op == "+" ? value + right : value - right;
            }
            return value;
        }

        private static double ParseMultiplicative(List<string> tokens, ref int pos)
        {
            var value = ParseUnary(tokens, ref pos);
            while (Peek(tokens, pos) is "*" or "/" or "%")
            {
                var op = tokens[pos++];
                var right = ParseUnary(tokens, ref pos);
                value = op switch
                {
                    "*" => value * right,
                    "/" => Math.Abs(right) < 1e-12 ? 0 : value / right,
                    _ => Math.Abs(right) < 1e-12 ? 0 : value % right,
                };
            }
            return value;
        }

        private static double ParseUnary(List<string> tokens, ref int pos)
        {
            var token = Peek(tokens, pos);
            if (token == "!")
            {
                pos++;
                return ParseUnary(tokens, ref pos) != 0 ? 0 : 1;
            }
            if (token == "-")
            {
                pos++;
                return -ParseUnary(tokens, ref pos);
            }
            if (token == "+")
            {
                pos++;
                return ParseUnary(tokens, ref pos);
            }
            if (token == "~")
            {
                pos++;
                return ~(long)ParseUnary(tokens, ref pos);
            }
            if (token == "(")
            {
                pos++;
                var value = ParseTernary(tokens, ref pos);
                if (Peek(tokens, pos) == ")") pos++;
                return value;
            }
            if (token is not null && char.IsLetter(token[0]))
            {
                return ParseIdentifier(tokens, ref pos);
            }
            if (token is not null)
            {
                pos++;
                double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number);
                return number;
            }
            return 0;
        }

        private static double ParseIdentifier(List<string> tokens, ref int pos)
        {
            var name = tokens[pos++];
            if (Peek(tokens, pos) == ".")
            {
                // Math.pow(...) 这类命名空间调用
                pos++;
                var member = Peek(tokens, pos) ?? "";
                pos++;
                var args = ParseCallArgs(tokens, ref pos);
                return InvokeMath(member, args);
            }
            if (Peek(tokens, pos) == "(")
            {
                var args = ParseCallArgs(tokens, ref pos);
                return name switch
                {
                    "parseInt" => args.Count > 0 ? Math.Truncate(args[0]) : 0,
                    "Number" => args.Count > 0 ? args[0] : 0,
                    "Boolean" => args.Count > 0 && args[0] != 0 ? 1 : 0,
                    _ => args.Count > 0 ? args[0] : 0,
                };
            }
            return name switch
            {
                "true" => 1,
                "false" => 0,
                _ => 0,
            };
        }

        private static List<double> ParseCallArgs(List<string> tokens, ref int pos)
        {
            var args = new List<double>();
            if (Peek(tokens, pos) != "(") return args;
            pos++;
            while (Peek(tokens, pos) is not null and not ")")
            {
                args.Add(ParseTernary(tokens, ref pos));
                if (Peek(tokens, pos) == ",") pos++;
            }
            if (Peek(tokens, pos) == ")") pos++;
            return args;
        }

        private static double InvokeMath(string name, List<double> args)
        {
            var first = args.Count > 0 ? args[0] : 0;
            var second = args.Count > 1 ? args[1] : 0;
            return name switch
            {
                "pow" => Math.Pow(first, second),
                "round" => Math.Floor(first + 0.5),
                "floor" => Math.Floor(first),
                "ceil" => Math.Ceiling(first),
                "abs" => Math.Abs(first),
                "sqrt" => first < 0 ? 0 : Math.Sqrt(first),
                "trunc" => Math.Truncate(first),
                "min" => args.Count > 0 ? args.Min() : 0,
                "max" => args.Count > 0 ? args.Max() : 0,
                _ => first,
            };
        }
    }
}
