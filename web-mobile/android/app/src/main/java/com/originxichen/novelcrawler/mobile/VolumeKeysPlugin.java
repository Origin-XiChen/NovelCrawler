package com.originxichen.novelcrawler.mobile;

import android.view.KeyEvent;

import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;

/**
 * 音量键翻页:阅读器开启时由 MainActivity.dispatchKeyEvent 转发,
 * 拦截音量键并通知 Web 层,避免同时触发系统音量条。
 */
@CapacitorPlugin(name = "VolumeKeys")
public class VolumeKeysPlugin extends Plugin {

    private static volatile VolumeKeysPlugin instance;
    private volatile boolean enabled = false;

    @Override
    public void load() {
        instance = this;
    }

    @PluginMethod
    public void setEnabled(PluginCall call) {
        enabled = Boolean.TRUE.equals(call.getBoolean("enabled", false));
        call.resolve();
    }

    /** 返回 true 表示这次按键已被阅读器消费,不再传给系统。 */
    public static boolean handleKey(int keyCode, int action, int repeatCount) {
        VolumeKeysPlugin plugin = instance;
        if (plugin == null || !plugin.enabled) return false;
        if (keyCode != KeyEvent.KEYCODE_VOLUME_UP && keyCode != KeyEvent.KEYCODE_VOLUME_DOWN) {
            return false;
        }
        if (action == KeyEvent.ACTION_DOWN && repeatCount == 0) {
            JSObject data = new JSObject();
            data.put("direction", keyCode == KeyEvent.KEYCODE_VOLUME_UP ? "up" : "down");
            plugin.notifyListeners("volumeKey", data);
        }
        return true;
    }
}
