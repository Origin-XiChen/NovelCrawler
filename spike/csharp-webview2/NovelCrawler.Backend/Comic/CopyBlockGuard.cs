using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Comic;

/// <summary>
/// 拷贝漫画站级封禁冷却闸门：210 命中「需正版 APP / 封禁 1 小时」后，
/// 在冷却期内所有拷贝漫画请求直接快速失败（不再触网、避免加重封禁），并持久化到数据目录。
/// </summary>
public sealed class CopyBlockGuard
{
    public const double DefaultCooldownSeconds = 3600;

    private readonly object _gate = new();
    private readonly string _path;
    private double _until;
    private double _since;
    private string _reason = "";

    public CopyBlockGuard(string path)
    {
        _path = path ?? "";
        Load();
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static string Shorten(string text, int length) =>
        string.IsNullOrEmpty(text) ? "" : text.Length > length ? text[..length] : text;

    private void Load()
    {
        if (_path.Length == 0) return;
        try
        {
            if (!File.Exists(_path)) return;
            if (JsonNode.Parse(File.ReadAllText(_path)) is not JsonObject data) return;
            var until = JsonUtil.Double(data["until"]);
            if (until <= Now()) return;
            _until = until;
            _since = JsonUtil.Double(data["since"]);
            _reason = JsonUtil.Str(data["reason"]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 冷却文件损坏时按未封禁处理
        }
    }

    private void Save()
    {
        if (_path.Length == 0) return;
        try
        {
            JsonFiles.Write(_path, new JsonObject
            {
                ["until"] = _until,
                ["since"] = _since,
                ["reason"] = _reason,
            }, indented: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 持久化失败仍保留内存冷却
        }
    }

    public JsonObject Status()
    {
        lock (_gate)
        {
            var now = Now();
            var remaining = Math.Max(0, _until - now);
            var blocked = remaining > 0;
            return new JsonObject
            {
                ["blocked"] = blocked,
                ["remaining_seconds"] = (int)Math.Ceiling(remaining),
                ["remaining_minutes"] = blocked ? (int)Math.Ceiling(remaining / 60.0) : 0,
                ["until"] = _until > 0 ? _until : 0,
                ["since"] = _since,
                ["reason"] = blocked ? _reason : "",
            };
        }
    }

    public void MarkBlocked(double seconds, string reason)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) seconds = DefaultCooldownSeconds;
        lock (_gate)
        {
            var now = Now();
            if (_until < now) _since = now;
            _until = Math.Max(_until, now + seconds);
            if (!string.IsNullOrWhiteSpace(reason)) _reason = reason.Trim();
            Save();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _until = 0;
            _since = 0;
            _reason = "";
            if (_path.Length > 0)
            {
                try
                {
                    if (File.Exists(_path)) File.Delete(_path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 删除失败时内存中已清除，下次写入会覆盖
                }
            }
        }
    }

    /// <summary>冷却期内快速失败（不触网），异常文案包含剩余时间与解除方式。</summary>
    public void EnsureAvailable()
    {
        if (_path.Length > 0 && _until <= Now()) Load();
        var status = Status();
        if (!JsonUtil.Truthy(status["blocked"])) return;
        var minutes = JsonUtil.Int(status["remaining_minutes"]);
        var reason = JsonUtil.Str(status["reason"]);
        throw new CopyBlockedException(BuildBlockedMessage(minutes, reason));
    }

    public string BuildBlockedMessage(int remainingMinutes, string siteMessage)
    {
        var wait = Math.Max(1, remainingMinutes);
        var line = siteMessage.Length > 0
            ? $"  站点原话:{Shorten(siteMessage, 220)}\n"
            : "";
        return "拷贝漫画当前触发站点风控/限流,本机已暂停拷贝漫画请求 " +
               $"{wait} 分钟,避免继续触网加重限制(到期后自动恢复):\n{line}" +
               "  建议:① 先换用其它源(如 MangaDex/Bun漫画/好多漫)继续;" +
               "② 在设置里配置或更换代理出口 IP(保存代理后自动解除冷却);" +
               "③ 确认已换 IP 后也可在漫画页点「清除冷却」再试。";
    }
}
