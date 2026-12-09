package com.originxichen.novelcrawler.mobile;

import android.os.Bundle;
import android.view.KeyEvent;

import com.getcapacitor.BridgeActivity;

public class MainActivity extends BridgeActivity {
    @Override
    public void onCreate(Bundle savedInstanceState) {
        // App 内自定义插件必须先注册,再交给 Bridge 初始化
        registerPlugin(PinnedHttpsPlugin.class);
        registerPlugin(SshTunnelPlugin.class);
        registerPlugin(BackgroundDownloadPlugin.class);
        registerPlugin(ApkInstallerPlugin.class);
        registerPlugin(VolumeKeysPlugin.class);
        registerPlugin(SystemBarsPlugin.class);
        super.onCreate(savedInstanceState);
    }

    @Override
    public boolean dispatchKeyEvent(KeyEvent event) {
        // 阅读器开着音量键翻页时,音量键只翻页、不调音量
        if (VolumeKeysPlugin.handleKey(
                event.getKeyCode(), event.getAction(), event.getRepeatCount())) {
            return true;
        }
        return super.dispatchKeyEvent(event);
    }
}
