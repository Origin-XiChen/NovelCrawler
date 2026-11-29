fn main() {
    let setup = std::path::Path::new("resources/setup-embedded.exe");
    if !setup.exists() {
        panic!("缺少 resources/setup-embedded.exe，请先运行 installer/build-installer.ps1");
    }
    println!("cargo:rerun-if-changed=resources/setup-embedded.exe");
    println!("cargo:rerun-if-env-changed=NC_WIZARD_SMOKE");
    if std::env::var_os("NC_WIZARD_SMOKE").is_some() {
        println!("cargo:rustc-env=NC_WIZARD_SMOKE=1");
    }
    println!("cargo:rerun-if-env-changed=NC_WIZARD_VERSION");
    if let Ok(version) = std::env::var("NC_WIZARD_VERSION") {
        println!("cargo:rustc-env=NC_WIZARD_VERSION={version}");
    }
    tauri_build::build()
}