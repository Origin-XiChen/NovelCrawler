using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NovelCrawler.Backend.Runtime;

namespace NovelCrawler.Backend;

public sealed class ApiServer : IAsyncDisposable
{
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

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await _app.StopAsync(timeout.Token);
        await _app.DisposeAsync();
        await _runtime.DisposeAsync();
    }
}