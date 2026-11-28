using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace NovelCrawler.Backend.Mobile;

/// <summary>手机同步会话追踪（与 gui_server 的 _sync_touch / /api/sync_status 同语义）。</summary>
public sealed class SyncSessions
{
    private sealed class SyncTask
    {
        public string Name = "";
        public long Size;
        public long Sent;
        public string Status = "waiting";
        public double T0;
        public double T1;
    }

    private sealed class SyncSession
    {
        public string Ip = "";
        public string Ua = "";
        public double FirstSeen;
        public double LastSeen;
        public Dictionary<string, SyncTask> Tasks = new(StringComparer.Ordinal);
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, SyncSession> _sessions = new(StringComparer.Ordinal);

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public void Touch(HttpContext context, string sid, string task = "", long size = 0, long sent = -1,
        string status = "")
    {
        if (string.IsNullOrEmpty(sid) || sid.Length > 64) return;
        var now = NowSeconds();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sid, out var session))
            {
                session = new SyncSession
                {
                    FirstSeen = now,
                    LastSeen = now,
                    Ip = context.Connection.RemoteIpAddress?.ToString() ?? "",
                    Ua = Truncate(context.Request.Headers.UserAgent.ToString(), 120),
                };
                _sessions[sid] = session;
            }
            session.LastSeen = now;
            if (string.IsNullOrEmpty(task)) return;
            if (!session.Tasks.TryGetValue(task, out var item))
            {
                item = new SyncTask { Name = task, T0 = now };
                session.Tasks[task] = item;
            }
            if (size != 0) item.Size = size;
            if (sent >= 0) item.Sent = sent;
            if (!string.IsNullOrEmpty(status))
            {
                item.Status = status;
                if (status == "done") item.T1 = now;
            }
        }
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];

    private static JsonArray TaskList(SyncSession session)
    {
        var result = new JsonArray();
        foreach (var task in session.Tasks.Values
                     .Select((item, index) => (item, index))
                     .OrderBy(pair => pair.item.T0)
                     .ThenBy(pair => pair.index)
                     .Select(pair => pair.item))
        {
            result.Add(new JsonObject
            {
                ["name"] = task.Name,
                ["size"] = task.Size,
                ["sent"] = task.Sent,
                ["status"] = task.Status,
                ["t0"] = task.T0,
                ["t1"] = task.T1,
            });
        }
        return result;
    }

    /// <summary>带 sid：返回该会话（可先 touch 心跳）；不带 sid：返回电脑端会话总表。</summary>
    public JsonObject Status(string sid, bool hello, HttpContext context)
    {
        sid = (sid ?? "").Trim();
        var now = NowSeconds();
        lock (_gate)
        {
            var stale = _sessions.Where(pair => now - pair.Value.LastSeen > 86400)
                .Select(pair => pair.Key)
                .ToList();
            foreach (var key in stale) _sessions.Remove(key);

            if (sid.Length > 0)
            {
                if (hello) Touch(context, sid);
                if (_sessions.TryGetValue(sid, out var session))
                {
                    return new JsonObject
                    {
                        ["sid"] = sid,
                        ["session"] = new JsonObject
                        {
                            ["ip"] = session.Ip,
                            ["ua"] = session.Ua,
                            ["first_seen"] = session.FirstSeen,
                            ["last_seen"] = session.LastSeen,
                            ["tasks"] = TaskList(session),
                        },
                    };
                }
                return new JsonObject { ["sid"] = sid, ["session"] = null };
            }

            var items = new JsonArray();
            foreach (var (key, session) in _sessions.ToList())
            {
                items.Add(new JsonObject
                {
                    ["sid"] = key,
                    ["ip"] = session.Ip,
                    ["ua"] = session.Ua,
                    ["first_seen"] = session.FirstSeen,
                    ["last_seen"] = session.LastSeen,
                    ["online"] = now - session.LastSeen < 300,
                    ["tasks"] = TaskList(session),
                });
            }
            return new JsonObject
            {
                ["running"] = false,
                ["sessions"] = items,
            };
        }
    }
}