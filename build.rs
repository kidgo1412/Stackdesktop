// The manifest: Windows 10/11 behaviour (the count badge is a see-through child window) and today's controls.
// The version and icon Explorer shows for the exe files come from Cargo.toml and app.ico, through rc.exe of the Windows SDK.
use std::path::{Path, PathBuf};

fn main() {
    let var = |n: &str| std::env::var(n).unwrap();
    let dir = PathBuf::from(var("CARGO_MANIFEST_DIR"));
    println!("cargo:rerun-if-changed=app.manifest");
    println!("cargo:rerun-if-changed=app.ico");
    println!("cargo:rustc-link-arg-bins=/MANIFEST:EMBED");
    println!("cargo:rustc-link-arg-bins=/MANIFESTINPUT:{}", dir.join("app.manifest").display());

    let kits = Path::new("C:\\Program Files (x86)\\Windows Kits\\10\\bin");
    let rc = std::fs::read_dir(kits).into_iter().flatten().flatten().map(|e| e.path().join("x64\\rc.exe")).filter(|p| p.exists()).max();
    let Some(rc) = rc else {
        println!("cargo:warning=rc.exe not found: the exe files get no version and icon");
        return;
    };
    let v = var("CARGO_PKG_VERSION");
    let text = format!(r#"1 ICON "{}"
1 VERSIONINFO FILEVERSION {n},0 PRODUCTVERSION {n},0
{{ BLOCK "StringFileInfo" {{ BLOCK "040904B0" {{
  VALUE "ProductName", "Desktop Stacks Rust"
  VALUE "FileDescription", "Desktop Stacks Rust"
  VALUE "FileVersion", "{v}"
  VALUE "ProductVersion", "{v}"
  VALUE "CompanyName", "Nguyen Duc"
  VALUE "LegalCopyright", "Copyright (c) 2026 Nguyen Duc"
}} }} BLOCK "VarFileInfo" {{ VALUE "Translation", 0x409, 1200 }} }}
"#, dir.join("app.ico").display().to_string().replace('\\', "\\\\"), n = v.replace('.', ","));
    let out = PathBuf::from(var("OUT_DIR"));
    std::fs::write(out.join("app.rc"), text).unwrap();
    let done = std::process::Command::new(rc).arg("/nologo").arg("/fo").arg(out.join("app.res")).arg(out.join("app.rc")).status().unwrap();
    assert!(done.success(), "rc.exe failed");
    println!("cargo:rustc-link-arg-bins={}", out.join("app.res").display());
}
