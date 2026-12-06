using System.Text.Json.Nodes;
using OpenCvSharp;

namespace NovelCrawler.Backend.Network;

/// <summary>PC 摄像头扫码：识别手机端 answer 二维码（对应 novel/camscan.py）。</summary>
public sealed class CamScanner
{
    public const string DefaultPrefix = "novelist-wrtc://";

    private readonly object _gate = new();
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _thread;
    private Action<string>? _onQr;
    private string _prefix = DefaultPrefix;
    private int _frames;
    private volatile string _error = "";
    private int _fail;

    public static bool Available => true;

    public JsonObject Start(Action<string> onQr, string prefix = DefaultPrefix)
    {
        lock (_gate)
        {
            if (_thread is { IsAlive: true }) return new JsonObject { ["ok"] = true, ["running"] = true };
            _stop.Reset();
            _error = "";
            _onQr = onQr;
            _prefix = prefix;
            _frames = 0;
            _fail = 0;
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "cam-scan",
            };
            _thread.Start();
            return new JsonObject { ["ok"] = true, ["running"] = true };
        }
    }

    public JsonObject Stop()
    {
        _stop.Set();
        Thread? thread;
        lock (_gate)
        {
            thread = _thread;
            _thread = null;
        }
        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(3));
        }
        return new JsonObject { ["ok"] = true, ["running"] = false };
    }

    public JsonObject Status()
    {
        bool alive;
        lock (_gate) alive = _thread is { IsAlive: true };
        return new JsonObject
        {
            ["available"] = Available,
            ["running"] = alive,
            ["frames"] = _frames,
            ["error"] = _error,
        };
    }

    private void Run()
    {
        VideoCapture? capture = null;
        try
        {
            try
            {
                capture = new VideoCapture(0, VideoCaptureAPIs.DSHOW);
            }
            catch (Exception)
            {
                capture = null;
            }
            if (capture is null || !capture.IsOpened())
            {
                capture?.Dispose();
                capture = new VideoCapture(0);
            }
            if (!capture.IsOpened())
            {
                _error = "无法打开摄像头(设备不存在、被其他程序占用,或无相机权限)";
                return;
            }
            var detector = new QRCodeDetector();
            while (!_stop.IsSet)
            {
                using var frame = new Mat();
                if (!capture.Read(frame) || frame.Empty())
                {
                    _fail++;
                    if (_fail >= 10)
                    {
                        _error = "摄像头取流失败:可能已被其他程序独占占用";
                        break;
                    }
                    _stop.Wait(TimeSpan.FromMilliseconds(300));
                    continue;
                }
                _fail = 0;
                _frames++;
                var data = detector.DetectAndDecode(frame, out _);
                if (!string.IsNullOrEmpty(data))
                {
                    data = data.Trim();
                    if (data.StartsWith(_prefix, StringComparison.Ordinal))
                    {
                        var callback = _onQr;
                        _stop.Set();
                        try
                        {
                            callback?.Invoke(data);
                        }
                        catch (Exception)
                        {
                            // ignore
                        }
                        break;
                    }
                }
                _stop.Wait(TimeSpan.FromMilliseconds(120));
            }
        }
        catch (DllNotFoundException)
        {
            // OpenCvSharp 的原生库（OpenCvSharpExtern.dll）缺失：正常安装包一定自带，
            // 出现说明安装不完整或被安全软件隔离，与 Python/pip 无关。
            _error = "摄像头扫码组件缺失（OpenCvSharp 原生库未加载），请重新安装程序";
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            try
            {
                capture?.Release();
                capture?.Dispose();
            }
            catch (Exception)
            {
                // ignore
            }
        }
    }
}