using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Mobile;

/// <summary>漫画 PDF 页数统计。pypdf 未迁移前按页对象字面量计数（img2pdf 产出的 PDF 一页一对象）。</summary>
public static class PdfPageCounter
{
    private static readonly Regex PageObject = new(@"/Type\s*/Page(?![A-Za-z0-9])", RegexOptions.Compiled);

    public static int Count(string path)
    {
        try
        {
            var raw = File.ReadAllBytes(path);
            var text = System.Text.Encoding.Latin1.GetString(raw);
            return PageObject.Matches(text).Count;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }
}