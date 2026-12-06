using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Search;

/// <summary>
/// 关键词归一化与候选词扩展，逐条对齐 novel/fuzzy.py。
/// 拼音反查使用内置索引 <c>Resources/pinyin_index.json</c>（由 pypinyin 一次性生成，
/// 见 archive/python-legacy/tools/gen_pinyin_index.py），运行期不依赖 Python。
/// 扩充 ALIAS_MAP 后若新增了全新汉字，需要重新生成该索引，否则这些书名只能靠英文别名命中。
/// </summary>
public static class Fuzzy
{
    private static readonly Regex CnChars = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);
    private static readonly Regex CnNumFrag = new(@"[零一二两三四五六七八九十百千]+", RegexOptions.Compiled);
    private static readonly Regex DigitFrag = new(@"\d+", RegexOptions.Compiled);
    private static readonly Regex EnOnly = new(@"^[a-z0-9]+$", RegexOptions.Compiled);

    private const string NormalizePunct = "-_.·•,:;!?()[]{}" + "\"'`~@#$%^&*+=|\\/<>、。，；：！？（）【】《》「」『』";
    private const string StripPunctChars = "-_.·•,:;!?()[]{}" + "\"'`~@#$%^&*+=|\\/<>、。，；：！？（）【】《》「」『』";

    private static readonly Dictionary<string, (string Cn, string[] Aliases)> AliasMap = new()
    {
        ["harrypotter"] = ("哈利波特", new[] { "哈利·波特", "哈利.波特", "哈利 波特", "哈利波特全集", "哈利波特与魔法石" }),
        ["harrypotterandthephilosophersstone"] = ("哈利波特与魔法石", new[] { "哈利波特与魔法石", "哈利波特1" }),
        ["harrypotterandthedeathlyhallows"] = ("哈利波特与死亡圣器", new[] { "哈利波特与死亡圣器", "哈利波特7" }),
        ["lordoftherings"] = ("指环王", new[] { "魔戒", "指环王", "魔戒之王" }),
        ["thehobbit"] = ("霍比特人", new[] { "霍比特人", "魔戒前传" }),
        ["thehobbits"] = ("霍比特人", new[] { "霍比特人", "魔戒前传" }),
        ["gameofthrones"] = ("冰与火之歌", new[] { "冰与火之歌", "权力的游戏" }),
        ["asongoficeandfire"] = ("冰与火之歌", new[] { "冰与火之歌", "权力的游戏" }),
        ["throneofglass"] = ("玻璃王座", new[] { "玻璃王座" }),
        ["thedaodeof"] = ("道", new[] { "道" }),
        ["thethreebodyproblem"] = ("三体", new[] { "三体", "三体全集" }),
        ["threebody"] = ("三体", new[] { "三体", "三体全集" }),
        ["threebodyproblem"] = ("三体", new[] { "三体", "三体全集" }),
        ["thethreebody"] = ("三体", new[] { "三体", "三体全集" }),
        ["deathnote"] = ("死亡笔记", new[] { "死亡笔记" }),
        ["sherlockholmes"] = ("福尔摩斯探案全集", new[] { "福尔摩斯", "福尔摩斯探案集", "福尔摩斯探案全集" }),
        ["theadventuresofsherlockholmes"] = ("福尔摩斯探案集", new[] { "福尔摩斯探案集", "福尔摩斯" }),
        ["thelittleprince"] = ("小王子", new[] { "小王子" }),
        ["theoldmanandthesea"] = ("老人与海", new[] { "老人与海" }),
        ["onehundredyearsofsolitude"] = ("百年孤独", new[] { "百年孤独" }),
        ["cienanosdesoledad"] = ("百年孤独", new[] { "百年孤独" }),
        ["twentythousandleaguesunderthesea"] = ("海底两万里", new[] { "海底两万里" }),
        ["journeytothewest"] = ("西游记", new[] { "西游记" }),
        ["romanceofthethreekingdoms"] = ("三国演义", new[] { "三国演义" }),
        ["watermargin"] = ("水浒传", new[] { "水浒传" }),
        ["thedreamoftheredchamber"] = ("红楼梦", new[] { "红楼梦" }),
        ["dreamoftheredchamber"] = ("红楼梦", new[] { "红楼梦" }),
        ["theromanceofthethreekingdoms"] = ("三国演义", new[] { "三国演义" }),
        ["thecountofmontecristo"] = ("基督山伯爵", new[] { "基督山伯爵", "基督山恩仇记" }),
        ["lesmiserables"] = ("悲惨世界", new[] { "悲惨世界" }),
        ["notredamedeparis"] = ("巴黎圣母院", new[] { "巴黎圣母院" }),
        ["thehunchbackofnotredame"] = ("巴黎圣母院", new[] { "巴黎圣母院" }),
        ["warday"] = ("庆余年", new[] { "庆余年" }),
        ["joyoflife"] = ("庆余年", new[] { "庆余年" }),
        ["joyoflife2"] = ("庆余年", new[] { "庆余年" }),
        ["swordsofwandering"] = ("雪中悍刀行", new[] { "雪中悍刀行" }),
        ["thekingsofshangri"] = ("雪中悍刀行", new[] { "雪中悍刀行" }),
        ["lordofthemysteries"] = ("诡秘之主", new[] { "诡秘之主" }),
        ["circular"] = ("轮回乐园", new[] { "轮回乐园" }),
        ["paradiseofdemonsandgods"] = ("神墓", new[] { "神墓" }),
        ["perfectworld"] = ("完美世界", new[] { "完美世界" }),
        ["shroudingtheheavens"] = ("遮天", new[] { "遮天" }),
        ["battlethroughtheheavens"] = ("斗破苍穹", new[] { "斗破苍穹" }),
        ["martialuniverse"] = ("武动乾坤", new[] { "武动乾坤" }),
        ["wudongqiankun"] = ("武动乾坤", new[] { "武动乾坤" }),
        ["thegreatruler"] = ("大主宰", new[] { "大主宰" }),
        ["thelegendofmortalcultivation"] = ("凡人修仙传", new[] { "凡人修仙传" }),
        ["mortalcultivation"] = ("凡人修仙传", new[] { "凡人修仙传" }),
        ["wayofchoices"] = ("大道朝天", new[] { "大道朝天" }),
        ["nightfall"] = ("将夜", new[] { "将夜" }),
        ["eternalreverence"] = ("一念永恒", new[] { "一念永恒" }),
        ["revolutionofthefangirl"] = ("修真聊天群", new[] { "修真聊天群" }),
        ["thenovelisextra"] = ("小说家", new[] { "小说家" }),
        ["iampickingupthegirl"] = ("老婆", new[] { "老婆" }),
        ["deliberatelywrong"] = ("故意的", new[] { "故意的" }),
        ["reborn"] = ("重生", new[] { "重生" }),
        ["peerless"] = ("无敌", new[] { "无敌" }),
        ["throneofseal"] = ("神印王座", new[] { "神印王座" }),
        ["douluodalu"] = ("斗罗大陆", new[] { "斗罗大陆" }),
        ["soulland"] = ("斗罗大陆", new[] { "斗罗大陆" }),
        ["swordartonline"] = ("刀剑神域", new[] { "刀剑神域" }),
        ["overlord"] = ("不死者之王", new[] { "不死者之王", "overlord" }),
        ["thattimeigotreincarnatedasaslime"] = ("关于我转生变成史莱姆这档事", new[] { "转生史莱姆", "史莱姆" }),
        ["reincarnatedasaslime"] = ("转生史莱姆", new[] { "关于我转生变成史莱姆这档事", "史莱姆" }),
        ["fullmetal"] = ("钢之炼金术师", new[] { "钢之炼金术师" }),
        ["battleof"] = ("战争", new[] { "战争" }),
        ["mushroom"] = ("蘑菇", new[] { "蘑菇" }),
        ["allthingsgrow"] = ("万物", new[] { "万物" }),
        ["theshoreofdreams"] = ("沧海", new[] { "沧海" }),
        ["wuxia"] = ("武侠", new[] { "武侠" }),
        ["xiuxian"] = ("修仙", new[] { "修仙" }),
        ["fantasy"] = ("玄幻", new[] { "玄幻" }),
        ["urban"] = ("都市", new[] { "都市" }),
        ["military"] = ("军事", new[] { "军事" }),
        ["sciencefiction"] = ("科幻", new[] { "科幻" }),
        ["scifi"] = ("科幻", new[] { "科幻" }),
        ["horror"] = ("恐怖", new[] { "恐怖" }),
        ["mystery"] = ("悬疑", new[] { "悬疑" }),
        ["romance"] = ("言情", new[] { "言情" }),
        ["历史"] = ("历史", new[] { "历史" }),
    };

    public static bool IsChinese(string value) => CnChars.IsMatch(value);

    private static Dictionary<string, string[]>? _pinyinIndex;

    /// <summary>全拼(去空格) → 中文名/别名列表，保持生成时的顺序（与 Python 字典插入序一致）。</summary>
    private static Dictionary<string, string[]> PinyinIndex => _pinyinIndex ??= LoadPinyinIndex();

    private static Dictionary<string, string[]> LoadPinyinIndex()
    {
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        try
        {
            using var stream = typeof(Fuzzy).Assembly
                .GetManifestResourceStream("NovelCrawler.Backend.Resources.pinyin_index.json");
            if (stream is null) return result;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string[]>>(reader.ReadToEnd());
            if (parsed is null) return result;
            foreach (var (key, value) in parsed) result[key] = value;
        }
        catch (Exception)
        {
            // 索引缺失或损坏只影响拼音反查，其余搜索不受影响
        }
        return result;
    }

    /// <summary>等价 Python <c>_looks_like_pinyin</c>：不含中文、去空格/连字符后为纯 ASCII 字母。</summary>
    private static bool LooksLikePinyin(string value)
    {
        if (IsChinese(value)) return false;
        var trimmed = Regex.Replace(value, @"[\s\-]", "");
        if (trimmed.Length == 0) return false;
        foreach (var ch in trimmed)
        {
            if (ch > 0x7F || !char.IsLetter(ch)) return false;
        }
        return true;
    }

    public static string Normalize(string value)
    {
        var s = value.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch) || NormalizePunct.IndexOf(ch) >= 0) continue;
            builder.Append(ch);
        }
        return builder.ToString().ToLowerInvariant();
    }

    public static string StripPunct(string value)
    {
        var s = value.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            builder.Append(StripPunctChars.IndexOf(ch) >= 0 ? ' ' : ch);
        }
        return builder.ToString();
    }

    private static List<string> Candidates(string keyword)
    {
        var cands = new List<string>();
        var kw = keyword.Trim();
        var norm = Normalize(kw);
        if (norm.Length == 0) return cands;

        cands.Add(kw);
        cands.Add(norm);

        (string Cn, string[] Aliases)? hit = AliasMap.TryGetValue(norm, out var direct) ? direct : null;
        if (hit is null)
        {
            var words = StripPunct(kw).ToLowerInvariant()
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .ToList();
            var enWords = words.Where(w => !CnChars.IsMatch(w)).ToList();
            if (enWords.Count > 0)
            {
                var joined = string.Concat(enWords);
                if (AliasMap.TryGetValue(joined, out var joinedHit)) hit = joinedHit;
                else
                {
                    foreach (var (key, value) in AliasMap)
                    {
                        if (!EnOnly.IsMatch(key)) continue;
                        if (key.Length >= 5 && joined.Contains(key, StringComparison.Ordinal))
                        {
                            hit = value;
                            break;
                        }
                    }
                }
            }
        }

        if (hit is not null)
        {
            cands.Add(hit.Value.Cn);
            cands.AddRange(hit.Value.Aliases);
        }

        foreach (var c in cands.ToList())
        {
            if (!CnChars.IsMatch(c)) continue;
            cands.Add(Regex.Replace(c, @"[\s·.．]", ""));
            cands.Add(Regex.Replace(c, @"[\s·.．]", " ").Trim());
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>();
        foreach (var c in cands)
        {
            if (c.Length == 0 || !seen.Add(c)) continue;
            output.Add(c);
        }
        return output;
    }

    public static List<string> BuildSearchQueries(string keyword, IEnumerable<string>? extra = null)
    {
        var queries = Candidates(keyword);
        queries.AddRange(DigitVariants(keyword));
        if (extra is not null) queries.AddRange(extra);

        // 拼音反查：输入像拼音且未命中英文别名表时，用内置索引补中文书名（对齐 novel/fuzzy.py）
        if (LooksLikePinyin(keyword) && !AliasMap.ContainsKey(Normalize(keyword)))
        {
            var pyn = Regex.Replace(keyword.ToLowerInvariant(), @"[\s\-]", "");
            foreach (var (pyKey, names) in PinyinIndex)
            {
                if (pyKey == pyn
                    || pyKey.StartsWith(pyn, StringComparison.Ordinal)
                    || pyn.StartsWith(pyKey, StringComparison.Ordinal))
                {
                    queries.AddRange(names);
                }
            }
        }

        queries = queries.Where(IsChinese).Concat(queries.Where(q => !IsChinese(q))).ToList();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>();
        foreach (var q in queries)
        {
            var nq = Normalize(q);
            if (nq.Length == 0 || !seen.Add(nq)) continue;
            output.Add(q);
        }
        return output;
    }

    private static readonly Dictionary<char, int> CnDigits = new()
    {
        ['零'] = 0, ['一'] = 1, ['二'] = 2, ['两'] = 2, ['三'] = 3, ['四'] = 4,
        ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9,
    };

    private static readonly Dictionary<char, int> CnUnits = new()
    {
        ['十'] = 10, ['百'] = 100, ['千'] = 1000,
    };

    private static string? CnNumToArabic(string s)
    {
        long total = 0, section = 0;
        foreach (var ch in s)
        {
            if (CnDigits.TryGetValue(ch, out var digit))
            {
                section = section * 10 + digit;
            }
            else if (CnUnits.TryGetValue(ch, out var unit))
            {
                if (section == 0) section = 1;
                total += section * unit;
                section = 0;
            }
            else
            {
                return null;
            }
        }
        total += section;
        return total > 0 ? total.ToString(CultureInfo.InvariantCulture) : null;
    }

    private static string? ArabicToCn(string numStr)
    {
        if (!int.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return null;
        if (n <= 0 || n > 9999) return null;
        const string digits = "零一二三四五六七八九";
        if (n < 10) return digits[n].ToString();
        if (n < 100)
        {
            var (ten, one) = (n / 10, n % 10);
            var s = (ten > 1 ? digits[ten].ToString() : "") + "十";
            if (one > 0) s += digits[one];
            return s;
        }
        if (n < 1000)
        {
            var (hun, rest) = (n / 100, n % 100);
            var s = digits[hun] + "百";
            if (rest > 0) s += ArabicToCn(rest.ToString(CultureInfo.InvariantCulture));
            return s;
        }
        var (tho, rem) = (n / 1000, n % 1000);
        var head = digits[tho] + "千";
        if (rem > 0) head += ArabicToCn(rem.ToString(CultureInfo.InvariantCulture));
        return head;
    }

    private static List<string> DigitVariants(string keyword)
    {
        var variants = new List<string>();
        foreach (Match match in CnNumFrag.Matches(keyword))
        {
            var arab = CnNumToArabic(match.Value);
            if (arab is not null) variants.Add(ReplaceFirst(keyword, match.Value, arab));
        }
        foreach (Match match in DigitFrag.Matches(keyword))
        {
            var cn = ArabicToCn(match.Value);
            if (cn is not null) variants.Add(ReplaceFirst(keyword, match.Value, cn));
        }
        return variants;
    }

    private static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        var index = text.IndexOf(oldValue, StringComparison.Ordinal);
        return index < 0 ? text : text[..index] + newValue + text[(index + oldValue.Length)..];
    }
}