using System.Text;

namespace NovelCrawler.Backend.Reading;

/// <summary>与 urllib.parse.quote / posixpath 语义一致的小工具（EPUB 内部路径与资源地址依赖它们）。</summary>
public static class PyPath
{
    /// <summary>urllib.parse.quote(value)：保留字母数字与 -_.~，'/' 属默认 safe 不转义。</summary>
    public static string Quote(string value) => Quote(value, "/");

    /// <summary>urllib.parse.quote(value, safe)：字母数字与 -_.~ 永远保留，其余按 UTF-8 百分号编码。</summary>
    public static string Quote(string value, string safe)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            var keep = (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9') ||
                       b == '-' || b == '_' || b == '.' || b == '~' ||
                       (b < 0x80 && safe.IndexOf((char)b) >= 0);
            if (keep)
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2"));
            }
        }
        return sb.ToString();
    }

    public static string BaseName(string path)
    {
        var index = path.LastIndexOf('/');
        return index < 0 ? path : path[(index + 1)..];
    }

    public static string DirName(string path)
    {
        var trimmed = path.TrimEnd('/');
        if (trimmed.Length == 0) return path.Length > 0 ? "/" : "";
        var index = trimmed.LastIndexOf('/');
        if (index < 0) return "";
        return index == 0 ? "/" : trimmed[..index];
    }

    public static string Join(string left, string right)
    {
        if (right.StartsWith('/')) return right;
        if (left.Length == 0) return right;
        return left.EndsWith('/') ? left + right : left + "/" + right;
    }

    /// <summary>posixpath.normpath：折叠 ".", "..", 重复斜杠，保留前导斜杠，空结果为 "."。</summary>
    public static string NormPath(string path)
    {
        if (path.Length == 0) return ".";
        var initial = 0;
        if (path.StartsWith('/')) initial = 1;
        if (path.StartsWith("//") && !path.StartsWith("///")) initial = 2;
        var comps = new List<string>();
        foreach (var comp in path.Split('/'))
        {
            if (comp.Length == 0 || comp == ".") continue;
            if (comp != ".." || (initial == 0 && comps.Count == 0) || (comps.Count > 0 && comps[^1] == ".."))
            {
                comps.Add(comp);
            }
            else if (comps.Count > 0)
            {
                comps.RemoveAt(comps.Count - 1);
            }
        }
        var joined = string.Join("/", comps);
        if (initial > 0) joined = new string('/', initial) + joined;
        return joined.Length == 0 ? "." : joined;
    }

    /// <summary>read_asset 的路径校验：反斜杠归一、去前导斜杠，任一 ".." 段即非法。</summary>
    public static bool HasParentSegment(string assetPath)
    {
        var normalized = assetPath.Replace('\\', '/').TrimStart('/');
        return normalized.Split('/').Contains("..");
    }

    public static string NormalizeAssetPath(string assetPath) => assetPath.Replace('\\', '/').TrimStart('/');
}