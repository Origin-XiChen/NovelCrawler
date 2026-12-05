package com.originxichen.novelcrawler.mobile;

import android.graphics.Color;
import android.os.Build;
import android.view.View;
import android.view.Window;

import androidx.core.view.WindowCompat;
import androidx.core.view.WindowInsetsControllerCompat;

import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;

/**
 * 阅读器主题联动系统状态栏/导航栏。
 * Android 15 起系统栏强制透明,setStatusBarColor 不再生效,
 * 状态栏背后的颜色就是窗口背景色,所以统一改窗口背景;旧版本同时设系统栏颜色。
 */
@CapacitorPlugin(name = "SystemBars")
public class SystemBarsPlugin extends Plugin {

    @PluginMethod
    public void setTheme(PluginCall call) {
        String color = call.getString("color", "#f5f3ee");
        boolean dark = Boolean.TRUE.equals(call.getBoolean("dark", false));
        getActivity().runOnUiThread(() -> {
            Window window = getActivity().getWindow();
            View decor = window.getDecorView();
            int parsed;
            try {
                parsed = Color.parseColor(color);
            } catch (IllegalArgumentException error) {
                parsed = Color.parseColor("#f5f3ee");
            }
            WindowInsetsControllerCompat controller =
                    WindowCompat.getInsetsController(window, decor);
            controller.setAppearanceLightStatusBars(!dark);
            controller.setAppearanceLightNavigationBars(!dark);
            decor.setBackgroundColor(parsed);
            if (Build.VERSION.SDK_INT >= 29) {
                // 关掉系统给导航栏叠的半透明对比度遮罩,否则深色栏会被洗成灰白
                window.setNavigationBarContrastEnforced(false);
            }
            if (Build.VERSION.SDK_INT < 35) {
                window.setStatusBarColor(parsed);
                window.setNavigationBarColor(parsed);
            }
        });
        call.resolve();
    }
}
