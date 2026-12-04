use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::atomic::{AtomicBool, Ordering};
use std::thread;
use std::time::Duration;

use tauri::{AppHandle, Emitter, Manager, WindowEvent};
use tauri_plugin_dialog::DialogExt;
use winreg::enums::{
    HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_32KEY,
};
use winreg::RegKey;

const SETUP_BYTES: &[u8] = include_bytes!("../resources/setup-embedded.exe");
const APP_EXE: &str = "NovelCrawler.exe";
const UNINST_EXE: &str = "Uninstall NovelCrawler.exe";
const DRY_RUN_ENV: &str = "NOVELCRAWLER_INSTALLER_DRY_RUN";
const WEBVIEW2_CLIENT: &str =
    r"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

// 安装期间截住 Alt+F4 等系统关闭请求，避免只关窗口、后台仍在写盘。
static INSTALLING: AtomicBool = AtomicBool::new(false);

struct Flavor {
    id: &'static str,
    guid: &'static str,
}

const REAL_FLAVOR: Flavor = Flavor {
    id: "NovelCrawler",
    guid: "51d5281e-8853-5f8a-b570-457f69f3bcdf",
};

const SMOKE_FLAVOR: Flavor = Flavor {
    id: "NovelCrawlerSmoke",
    guid: "51d5281e-8853-5f8a-b570-000000000001",
};

fn flavor() -> &'static Flavor {
    if option_env!("NC_WIZARD_SMOKE").is_some() {
        &SMOKE_FLAVOR
    } else {
        &REAL_FLAVOR
    }
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct AppInfo {
    version: String,
    default_path: String,
    dry_run: bool,
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct InstallOptions {
    path: String,
    create_shortcut: bool,
    create_start_menu: bool,
    launch_after: bool,
}

fn emit_status(app: &AppHandle, stage: &str, message: &str, percent: Option<u32>) {
    let mut payload = serde_json::json!({ "stage": stage, "message": message });
    if let Some(value) = percent {
        payload["percent"] = serde_json::json!(value);
    }
    let _ = app.emit("install:status", payload);
}

fn stage_message(stage: &str) -> Option<&'static str> {
    match stage {
        "stopping" => Some("正在关闭正在运行的旧版本…"),
        "uninstalling" => Some("正在清理旧版本…"),
        "installing" => Some("正在安装文件…"),
        "configuring" => Some("正在创建快捷方式…"),
        "done" => Some("正在完成安装…"),
        _ => None,
    }
}

fn reg_string(hive: winreg::HKEY, subkey: &str, name: &str, flags: u32) -> Option<String> {
    let key = RegKey::predef(hive)
        .open_subkey_with_flags(subkey, flags)
        .ok()?;
    let value: String = key.get_value(name).ok()?;
    let value = value.trim().to_string();
    if value.is_empty() {
        None
    } else {
        Some(value)
    }
}

/// 旧版可能只写 UninstallString；按命令行的第一个路径反推安装目录。
fn uninstall_dir_from_command(value: &str) -> Option<PathBuf> {
    let value = value.trim();
    let exe = if let Some(rest) = value.strip_prefix('"') {
        rest.split('"').next()?
    } else {
        value.split_whitespace().next()?
    };
    let path = PathBuf::from(exe);
    if !path.is_absolute() {
        return None;
    }
    if !path
        .file_name()?
        .to_string_lossy()
        .eq_ignore_ascii_case(UNINST_EXE)
    {
        return None;
    }
    path.parent().map(PathBuf::from)
}

/// 旧安装目录：只认卸载器确实存在的记录，和 NSIS 的探测规则一致。
fn old_install_dir() -> Option<PathBuf> {
    let key = format!(
        r"Software\Microsoft\Windows\CurrentVersion\Uninstall\{}",
        flavor().guid
    );
    for hive in [HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE] {
        for flags in [KEY_READ, KEY_READ | KEY_WOW64_32KEY] {
            let mut candidates = Vec::new();
            if let Some(value) = reg_string(hive, &key, "InstallLocation", flags) {
                candidates.push(PathBuf::from(value));
            }
            if let Some(value) = reg_string(hive, &key, "UninstallString", flags) {
                if let Some(dir) = uninstall_dir_from_command(&value) {
                    candidates.push(dir);
                }
            }
            for path in candidates {
                if path.join(UNINST_EXE).is_file() {
                    return Some(path);
                }
            }
        }
    }
    None
}

fn default_install_dir() -> PathBuf {
    old_install_dir().unwrap_or_else(|| {
        dirs::data_local_dir()
            .unwrap_or_else(|| PathBuf::from(r"C:\"))
            .join("Programs")
            .join(flavor().id)
    })
}

fn webview2_installed() -> bool {
    for hive in [HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE] {
        for flags in [KEY_READ, KEY_READ | KEY_WOW64_32KEY] {
            if reg_string(hive, WEBVIEW2_CLIENT, "pv", flags).is_some() {
                return true;
            }
        }
    }
    false
}

fn dry_run() -> bool {
    std::env::var_os(DRY_RUN_ENV).is_some()
}

fn extract_setup() -> Result<PathBuf, String> {
    let stamp = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|value| value.as_millis())
        .unwrap_or(0);
    let work = std::env::temp_dir().join(format!(
        "NovelCrawlerSetup-{}-{stamp}",
        std::process::id()
    ));
    if work.exists() {
        let _ = fs::remove_dir_all(&work);
    }
    fs::create_dir_all(&work).map_err(|error| format!("无法创建临时目录：{error}"))?;
    fs::write(work.join("setup.exe"), SETUP_BYTES)
        .map_err(|error| format!("无法释放安装包：{error}"))?;
    Ok(work)
}

fn normalize_install_dir(raw: &str) -> String {
    let mut value = raw.trim().replace('/', "\\");
    if value.len() > 3 {
        value = value
            .trim_end_matches(|character| character == '\\' || character == '/')
            .to_string();
    }
    value
}

fn starts_with_ignore_case(path: &Path, prefix: &Path) -> bool {
    let mut path_components = path.components();
    for prefix_component in prefix.components() {
        let Some(component) = path_components.next() else {
            return false;
        };
        if !component
            .as_os_str()
            .to_string_lossy()
            .eq_ignore_ascii_case(&prefix_component.as_os_str().to_string_lossy())
        {
            return false;
        }
    }
    true
}

/// 解析到真实路径：目标还不存在时至少把父目录的 junction / 符号链接解开。
fn comparable_path(path: &Path) -> PathBuf {
    if let Ok(resolved) = path.canonicalize() {
        return resolved;
    }
    let absolute = std::path::absolute(path).unwrap_or_else(|_| path.to_path_buf());
    match (absolute.parent(), absolute.file_name()) {
        (Some(parent), Some(name)) => parent
            .canonicalize()
            .map(|resolved| resolved.join(name))
            .unwrap_or(absolute),
        _ => absolute,
    }
}

fn protected_paths() -> Vec<PathBuf> {
    let mut paths = Vec::new();
    for key in [
        "SystemRoot",
        "ProgramFiles",
        "ProgramFiles(x86)",
        "ProgramData",
        "USERPROFILE",
        "LOCALAPPDATA",
        "APPDATA",
        "PUBLIC",
    ] {
        if let Some(value) = std::env::var_os(key) {
            if !value.is_empty() {
                paths.push(PathBuf::from(value));
            }
        }
    }
    for value in [
        dirs::home_dir(),
        dirs::desktop_dir(),
        dirs::document_dir(),
        dirs::download_dir(),
        dirs::data_dir(),
        dirs::data_local_dir(),
        dirs::config_dir(),
    ]
    .into_iter()
    .flatten()
    {
        paths.push(value);
    }
    if let Some(home) = dirs::home_dir() {
        paths.push(home.join("AppData"));
        paths.push(home.join("AppData").join("LocalLow"));
    }
    if let Some(local) = dirs::data_local_dir() {
        paths.push(local.join("Programs"));
    }
    paths.into_iter().map(|path| comparable_path(&path)).collect()
}

fn validate_path(value: &str) -> Result<(), String> {
    let path = Path::new(value);
    if value.is_empty() || !path.is_absolute() {
        return Err("安装路径必须是绝对路径".into());
    }
    if path.parent().is_none() {
        return Err("不能直接安装到磁盘或共享的根目录".into());
    }
    let rest = if value.len() >= 2 && value.as_bytes()[1] == b':' {
        &value[2..]
    } else {
        value
    };
    if rest.contains(':')
        || rest
            .chars()
            .any(|character| matches!(character, '<' | '>' | '"' | '|' | '?' | '*') || character.is_control())
    {
        return Err("安装路径包含无效字符".into());
    }
    // 卸载器带标记时整目录删除：目标若是系统/个人目录或其上级，必须拒绝。
    let resolved = comparable_path(path);
    for protected in protected_paths() {
        if starts_with_ignore_case(&protected, &resolved) {
            return Err("不能安装到系统目录或个人目录，请选择单独的子目录".into());
        }
    }
    for key in ["SystemRoot", "PUBLIC"] {
        if let Some(root) = std::env::var_os(key) {
            if starts_with_ignore_case(&resolved, &comparable_path(Path::new(&root))) {
                return Err("不能安装到 Windows 系统或公共目录".into());
            }
        }
    }
    Ok(())
}

#[tauri::command]
fn app_info(app: AppHandle) -> AppInfo {
    let version = option_env!("NC_WIZARD_VERSION")
        .map(str::to_string)
        .unwrap_or_else(|| app.package_info().version.to_string());
    AppInfo {
        version,
        default_path: default_install_dir().display().to_string(),
        dry_run: dry_run(),
    }
}

#[tauri::command]
fn pick_folder(app: AppHandle) -> Option<String> {
    let mut dialog = app.dialog().file();
    if let Some(window) = app.get_webview_window("main") {
        dialog = dialog.set_parent(&window);
    }
    dialog
        .blocking_pick_folder()
        .and_then(|path| path.into_path().ok())
        .map(|path| path.display().to_string())
}

#[tauri::command]
fn minimize(app: AppHandle) {
    if let Some(window) = app.get_webview_window("main") {
        let _ = window.minimize();
    }
}

#[tauri::command]
fn quit(app: AppHandle) {
    app.exit(0);
}

#[tauri::command]
async fn install(app: AppHandle, options: InstallOptions) -> Result<(), String> {
    INSTALLING.store(true, Ordering::SeqCst);
    let joined = tauri::async_runtime::spawn_blocking(move || run_install(&app, options)).await;
    INSTALLING.store(false, Ordering::SeqCst);
    joined.map_err(|error| format!("安装线程异常：{error}"))?
}

fn run_install(app: &AppHandle, options: InstallOptions) -> Result<(), String> {
    let target_text = normalize_install_dir(&options.path);
    validate_path(&target_text)?;
    let target = PathBuf::from(&target_text);
    let old_dir = old_install_dir();

    if dry_run() {
        emit_status(app, "preparing", "正在准备安装包…", Some(2));
        for (stage, message, percent, delay) in [
            ("stopping", "正在关闭正在运行的旧版本…", 4, 600),
            ("uninstalling", "正在清理旧版本…", 8, 700),
            ("installing", "正在安装文件…", 60, 1000),
            ("configuring", "正在创建快捷方式…", 94, 500),
            ("done", "正在完成安装…", 100, 300),
        ] {
            emit_status(app, stage, message, Some(percent));
            thread::sleep(Duration::from_millis(delay));
        }
        return Ok(());
    }

    fs::create_dir_all(&target).map_err(|error| format!("无法创建安装目录：{error}"))?;
    emit_status(app, "preparing", "正在准备安装包…", Some(2));

    let work = extract_setup()?;
    let result = install_from(app, &work, &target, old_dir.as_deref(), &options);
    let _ = fs::remove_dir_all(&work);
    result
}

fn install_from(
    app: &AppHandle,
    work: &Path,
    target: &Path,
    old_dir: Option<&Path>,
    options: &InstallOptions,
) -> Result<(), String> {
    let setup = work.join("setup.exe");
    let stage_file = work.join("stage.txt");
    let install_dir = target.display().to_string();

    emit_status(app, "stopping", "正在关闭正在运行的旧版本…", Some(4));

    let mut command = Command::new(&setup);
    command
        .arg("/S")
        .env("NOVELCRAWLER_INSTALL_DIR", &install_dir)
        .env("NOVELCRAWLER_STAGE_FILE", &stage_file)
        .env(
            "NOVELCRAWLER_SKIP_DESKTOP",
            if options.create_shortcut { "0" } else { "1" },
        )
        .env(
            "NOVELCRAWLER_SKIP_STARTMENU",
            if options.create_start_menu { "0" } else { "1" },
        )
        .current_dir(work);

    let mut child = command
        .spawn()
        .map_err(|error| format!("无法启动安装程序：{error}"))?;

    let mut last_stage = String::from("stopping");
    let status = loop {
        if let Ok(stage) = fs::read_to_string(&stage_file) {
            let stage = stage.trim().to_string();
            if !stage.is_empty() && stage != last_stage {
                // NSIS 侧写 "installing:60" 这种带百分比的阶段，其余阶段只有名字。
                let (name, percent) = match stage.split_once(':') {
                    Some((name, value)) => (
                        name.trim().to_string(),
                        value.trim().parse::<u32>().ok().map(|v| v.min(100)),
                    ),
                    None => (stage.clone(), None),
                };
                if let Some(message) = stage_message(&name) {
                    emit_status(app, &name, message, percent);
                }
                last_stage = stage;
            }
        }
        match child.try_wait() {
            Ok(Some(status)) => break status,
            Ok(None) => thread::sleep(Duration::from_millis(150)),
            Err(error) => return Err(format!("等待安装程序失败：{error}")),
        }
    };

    if !status.success() {
        return Err(format!(
            "安装程序退出码 {}，请重试安装",
            status.code().unwrap_or(-1)
        ));
    }

    let app_exe = target.join(APP_EXE);
    if !app_exe.is_file() {
        return Err("安装结束后未找到 NovelCrawler.exe，安装可能未完成".into());
    }

    if let Some(old) = old_dir {
        let same = match (old.canonicalize(), target.canonicalize()) {
            (Ok(left), Ok(right)) => left == right,
            _ => false,
        };
        if !same && old.is_dir() {
            let empty = fs::read_dir(old)
                .map(|mut entries| entries.next().is_none())
                .unwrap_or(false);
            if empty {
                let _ = fs::remove_dir(old);
            }
        }
    }

    if options.launch_after {
        let _ = Command::new(&app_exe).current_dir(target).spawn();
    }

    Ok(())
}

/// NSIS `/S` 直通：向导本身不显示界面，直接把参数交给内嵌安装包。
/// `/D=` 在这里解析成环境变量，避免带空格路径被 Windows 参数引号破坏。
fn handle_silent() -> Option<i32> {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let silent = args.iter().any(|arg| {
        arg.eq_ignore_ascii_case("/s") || arg.eq_ignore_ascii_case("--silent")
    });
    if !silent {
        return None;
    }
    // 没有 WebView2 时向导界面起不来：改走经典向导，让用户先看到运行库提示。
    if !webview2_installed() {
        return None;
    }

    let mut install_dir: Option<String> = None;
    let mut launch_after = false;
    let mut forward: Vec<String> = Vec::new();
    for arg in args {
        if let Some(rest) = arg.strip_prefix("/D=").or_else(|| arg.strip_prefix("/d=")) {
            let value = rest.trim_matches('"').trim();
            if !value.is_empty() {
                install_dir = Some(normalize_install_dir(value));
            }
        } else if arg.eq_ignore_ascii_case("--silent") {
            continue;
        } else if arg.eq_ignore_ascii_case("--force-run") {
            launch_after = true;
        } else {
            forward.push(arg);
        }
    }
    if !forward
        .iter()
        .any(|arg| arg.eq_ignore_ascii_case("/s"))
    {
        forward.push("/S".into());
    }

    // 静默安装同样不能指向磁盘根或系统/个人目录：内层卸载器按接管标记整目录删除。
    let effective_dir = install_dir
        .clone()
        .or_else(|| std::env::var("NOVELCRAWLER_INSTALL_DIR").ok())
        .map(|value| normalize_install_dir(value.trim_matches('"')))
        .filter(|value| !value.is_empty());
    if let Some(dir) = effective_dir.as_deref() {
        if let Err(error) = validate_path(dir) {
            eprintln!("拒绝静默安装目录 {dir}：{error}");
            return Some(1);
        }
    }
    install_dir = effective_dir;

    let work = match extract_setup() {
        Ok(work) => work,
        Err(error) => {
            eprintln!("{error}");
            return Some(1);
        }
    };

    let mut command = Command::new(work.join("setup.exe"));
    command.args(&forward).current_dir(&work);
    if let Some(dir) = install_dir {
        command.env("NOVELCRAWLER_INSTALL_DIR", dir);
    }
    if launch_after {
        command.env("NOVELCRAWLER_LAUNCH_AFTER", "1");
    }
    let code = command
        .status()
        .ok()
        .and_then(|status| status.code())
        .unwrap_or(1);
    let _ = fs::remove_dir_all(&work);
    Some(code)
}

/// 没有 WebView2 Runtime 时退回经典 NSIS 向导（App 本身也依赖它，内层会提示）。
fn run_classic() -> ! {
    let code = match extract_setup() {
        Ok(work) => {
            let status = Command::new(work.join("setup.exe"))
                .current_dir(&work)
                .status();
            let _ = fs::remove_dir_all(&work);
            status.ok().and_then(|status| status.code()).unwrap_or(1)
        }
        Err(_) => 1,
    };
    std::process::exit(code)
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    // 避免继承旧安装目录作为工作目录，导致安装期间该目录被占用。
    let _ = std::env::set_current_dir(std::env::temp_dir());

    if let Some(code) = handle_silent() {
        std::process::exit(code);
    }

    if !webview2_installed() {
        run_classic();
    }

    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .on_window_event(|_window, event| {
            if let WindowEvent::CloseRequested { api, .. } = event {
                if INSTALLING.load(Ordering::SeqCst) {
                    api.prevent_close();
                }
            }
        })
        .invoke_handler(tauri::generate_handler![
            app_info,
            pick_folder,
            minimize,
            quit,
            install
        ])
        .run(tauri::generate_context!())
        .expect("error while running NovelCrawler installer");
}