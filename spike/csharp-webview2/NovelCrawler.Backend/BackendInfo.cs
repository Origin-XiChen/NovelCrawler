using Microsoft.AspNetCore.Http;

namespace NovelCrawler.Backend;

/// <summary>宿主注入的运行时信息：版本号、静态资源根目录与宿主前端注入钩子。</summary>
public sealed class BackendInfo
{
    public string AppVersion { get; init; } = "";

    /// <summary>static 根目录（含 app/、mobile-app/ 与经典页面）。</summary>
    public string WebRoot { get; init; } = "";

    /// <summary>用户可替换图标目录（/icon/*）。</summary>
    public string IconRoot { get; init; } = "";

    /// <summary>宿主 shim 脚本；为空时不提供 /app/__host_shim.js。</summary>
    public Func<HttpContext, string>? HostShim { get; init; }

    /// <summary>对 /app/index.html 的最终改写（注入 shim 等）。</summary>
    public Func<HttpContext, string, string>? TransformAppHtml { get; init; }
}
