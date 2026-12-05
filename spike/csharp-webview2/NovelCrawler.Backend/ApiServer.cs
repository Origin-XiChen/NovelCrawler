using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NovelCrawler.Backend.Runtime;

namespace NovelCrawler.Backend;

public sealed class ApiServer : IAsyncDisposable
{
    // 与 gui_server 的 _cors_origin 保持一致:只放行 App WebView 与本机页面,
    // 手机端源是 https://localhost(androidScheme),没有它所有 fetch 都会被浏览器按 CORS 拦掉。
    private static readonly Regex CorsOriginPattern =
        new(@"^https?://(localhost|127\.0\.0\.1|\[::1\])(:\d{1,5})?$", RegexOptions.Compiled);

    private readonly WebApplication _app;
    private readonly BackendRuntime _runtime;

    private ApiServer(WebApplication app, BackendRuntime runtime)
    {
        _app = app;
        _runtime = runtime;
    }

    public static async Task<ApiServer> StartAsync(string dataDir, int port, bool loopbackOnly = true,
        BackendInfo? info = null, string httpBindHost = "127.0.0.1")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://{httpBindHost}:{port}");
        var app = builder.Build();
        var paths = new BackendPaths(dataDir);
        var runtime = new BackendRuntime(paths, port, httpBindHost);
        var router = new ApiRouter(paths, runtime, loopbackOnly, info);
        app.Use(async (context, next) =>
        {
            var origin = context.Request.Headers.Origin.ToString().Trim();
            if (IsAllowedCorsOrigin(origin))
            {
                var headers = context.Response.Headers;
                headers["Access-Control-Allow-Origin"] = origin;
                headers.Append("Vary", "Origin");
                headers["Access-Control-Allow-Headers"] = "Authorization, Content-Type, X-NC-Token, X-NC-API";
                headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS";
                headers["Access-Control-Max-Age"] = "86400";
            }
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                // 预检直接放行,不进路由(路由不认 OPTIONS)
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            await next();
        });
        app.Run(async context =>
        {
            if (await router.HandleAsync(context)) return;
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync("{\"error\":\"not found\"}");
        });
        await app.StartAsync();
        try
        {
            await runtime.ApplyTlsRuntimeAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  HTTPS 启动失败: {ex.Message}");
        }
        try
        {
            runtime.ApplySshdRuntime();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  内建 SSH 启动失败: {ex.Message}");
        }
        try
        {
            runtime.StartTunnelAutostart();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  隧道自启失败: {ex.Message}");
        }
        try
        {
            runtime.Wrtc.SetPort(port);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  WebRTC 初始化失败: {ex.Message}");
        }
        return new ApiServer(app, runtime);
    }

    private static bool IsAllowedCorsOrigin(string origin) =>
        origin is "capacitor://localhost" or "ionic://localhost" || CorsOriginPattern.IsMatch(origin);

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await _app.StopAsync(timeout.Token);
        await _app.DisposeAsync();
        await _runtime.DisposeAsync();
    }
}