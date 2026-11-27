using System.Drawing;
using System.Windows.Forms;

namespace NovelCrawler.Host;

internal static class AppIcon
{
    private static Icon? _icon;

    public static Icon Value
    {
        get
        {
            if (_icon is null)
            {
                try
                {
                    _icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
                }
                catch
                {
                    _icon = SystemIcons.Application;
                }
            }

            return _icon;
        }
    }
}