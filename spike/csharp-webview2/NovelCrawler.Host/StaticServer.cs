using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace NovelCrawler.Host;

internal sealed class StaticServer : IDisposable
{
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Expect",
    };

    private static readonly HttpClient ProxyClient = CreateProxyClient();

    private readonly WebApplication _app;
    private bool _disposed;

    public string Url { get; }

    private StaticServer(WebApplication app, string url)
    {
        _app = app;
        Url = url;
    }

    public static StaticServer Start(string webRoot, Uri? backend, string version, bool packaged)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        var indexPath = Path.Combine(webRoot, "index.html");
        var fileProvider = new PhysicalFileProvider(webRoot);

        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/")
            {
                context.Response.Redirect("/app/");
                return;
            }

            if (context.Request.Path == "/app")
            {
                context.Response.Redirect("/app/");
                return;
            }

            if (context.Request.Path == "/app/__host_shim.js")
            {
                var origin = $"{context.Request.Scheme}://{context.Request.Host}";
                context.Response.ContentType = "application/javascript; charset=utf-8";
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.WriteAsync(ShimScript.Build(origin, version, packaged), context.RequestAborted);
                return;
            }

            if (context.Request.Path == "/app/" || context.Request.Path == "/app/index.html")
            {
                var html = await File.ReadAllTextAsync(indexPath, context.RequestAborted);
                html = html.Replace(
                    "<head>",
                    "<head><script src=\"/app/__host_shim.js\"></script>",
                    StringComparison.OrdinalIgnoreCase);
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.WriteAsync(html, context.RequestAborted);
                return;
            }

            if (context.Request.Path.StartsWithSegments("/app"))
            {
                await next();
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                }
                return;
            }

            await ProxyAsync(context, backend);
        });

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = fileProvider,
            RequestPath = "/app",
            ServeUnknownFileTypes = true,
        });

        app.StartAsync().GetAwaiter().GetResult();
        return new StaticServer(app, GetAddress(app));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 关闭时通常是在 UI 线程调用；Kestrel 的 async 停止若在带 WinForms
        // 同步上下文的线程上同步等待会死锁，放到线程池执行并加兜底超时。
        _ = Task.Run(() =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                _app.StopAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch
            {
            }

            try
            {
                _app.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
            }
        }).Wait(TimeSpan.FromSeconds(6));
    }

    private static string GetAddress(WebApplication app)
    {
        var server = app.Services.GetRequiredService<IServer>();
        var address = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(address))
        {
            throw new InvalidOperationException("无法确定监听地址");
        }

        return address.TrimEnd('/');
    }

    private static HttpClient CreateProxyClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static async Task ProxyAsync(HttpContext context, Uri? backend)
    {
        if (backend is null)
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            if (context.Request.Path == "/api/ping")
            {
                await context.Response.WriteAsync("{\"ok\":true,\"app\":\"csharp-spike\"}", context.RequestAborted);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsync("{\"ok\":false,\"error\":\"backend not started\"}", context.RequestAborted);
            return;
        }

        var target = new Uri(backend, context.Request.Path + context.Request.QueryString);
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
        var hasBody = context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0;
        if (hasBody)
        {
            request.Content = new StreamContent(context.Request.Body);
        }

        foreach (var header in context.Request.Headers)
        {
            if (HopByHop.Contains(header.Key)) continue;
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
            {
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }

        try
        {
            using var response = await ProxyClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                context.RequestAborted);

            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers)
            {
                if (header.Key.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase)) continue;
                context.Response.Headers[header.Key] = header.Value.ToArray();
            }

            foreach (var header in response.Content.Headers)
            {
                if (header.Key.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase)) continue;
                context.Response.Headers[header.Key] = header.Value.ToArray();
            }

            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
        catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
        {
            if (context.Response.HasStarted) throw;
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(
                JsonSerializer.Serialize(new { ok = false, error = ex.Message }),
                context.RequestAborted);
        }
    }
}
