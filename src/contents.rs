//! Files with words in their text (Word, Excel, PDF, plain text...), from Windows' own search index.
use std::{mem::size_of_val, path::PathBuf};
use windows::{
    core::*,
    Win32::System::{Com::*, Search::*},
};

const DBGUID_DEFAULT: GUID = GUID::from_u128(0xc8b521fb_5cf3_11ce_ade5_00aa0044773d);

/// The newest files that have every word, or its beginning. deep: also in the folders inside dirs. Takes a while: not for the window's thread.
pub fn find(dirs: &[PathBuf], words: &[String], deep: bool, most: usize) -> Result<Vec<PathBuf>> {
    let words: Vec<String> = words.iter().map(|w| w.replace('"', "").replace('\'', "''")).filter(|w| !w.is_empty()).map(|w| format!("\"{w}*\"")).collect();
    if words.is_empty() || dirs.is_empty() {
        return Ok(vec![]);
    }
    let of = if deep { "SCOPE" } else { "DIRECTORY" };
    let places: Vec<String> = dirs.iter().map(|d| format!("{of}='file:{}'", d.display().to_string().replace('\\', "/").replace('\'', "''"))).collect();
    let sql = format!("SELECT TOP {most} System.ItemUrl FROM SystemIndex WHERE ({}) AND CONTAINS(System.Search.Contents,'{}') ORDER BY System.DateModified DESC", places.join(" OR "), words.join(" AND "));
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
        let found = ask(&sql);
        CoUninitialize();
        found
    }
}

unsafe fn ask(sql: &str) -> Result<Vec<PathBuf>> {
    let maker: IDataInitialize = CoCreateInstance(&MSDAINITIALIZE, None, CLSCTX_INPROC_SERVER)?;
    let mut source = None;
    maker.GetDataSource(None, CLSCTX_INPROC_SERVER.0, w!("Provider=Search.CollatorDSO;Extended Properties=\"Application=Windows\""), &IDBInitialize::IID, &mut source)?;
    let source: IDBInitialize = source.ok_or(Error::empty())?.cast()?;
    source.Initialize()?;
    let command: IDBCreateCommand = source.cast::<IDBCreateSession>()?.CreateSession(None, &IDBCreateCommand::IID)?.cast()?;
    let command: ICommandText = command.CreateCommand(None, &ICommandText::IID)?.cast()?;
    command.SetCommandText(&DBGUID_DEFAULT, &HSTRING::from(sql))?;
    let mut rows = None;
    command.Execute(None, &IRowset::IID, None, None, Some(&mut rows))?;
    let rows: IRowset = rows.ok_or(Error::empty())?.cast()?;

    let mut text = [0u16; 2048];
    let column = DBBINDING { iOrdinal: 1, dwPart: DBPART_VALUE.0 as u32, cbMaxLen: size_of_val(&text), wType: DBTYPE_WSTR.0 as u16, ..Default::default() };
    let accessor: IAccessor = rows.cast()?;
    let mut handle = HACCESSOR::default();
    accessor.CreateAccessor(DBACCESSOR_ROWDATA.0 as u32, 1, &column, 0, &mut handle, None)?;
    let mut found = Vec::new();
    loop {
        let (mut row, mut got) = (0usize, 0usize);
        rows.GetNextRows(0, 0, &mut got, &mut [&mut row as *mut usize])?;
        if got == 0 {
            break;
        }
        text[0] = 0;
        let read = rows.GetData(row, handle, text.as_mut_ptr() as _);
        let _ = rows.ReleaseRows(1, &row, std::ptr::null(), std::ptr::null_mut(), std::ptr::null_mut());
        read?;
        let end = text.iter().position(|&c| c == 0).unwrap_or(0);
        if let Some(p) = String::from_utf16_lossy(&text[..end]).strip_prefix("file:") {
            found.push(PathBuf::from(p.replace('/', "\\")));
        }
    }
    let _ = accessor.ReleaseAccessor(handle, None);
    Ok(found)
}

#[cfg(test)]
mod tests {
    /// By hand: needs an indexed folder. cargo test -- --ignored --nocapture
    #[test]
    #[ignore]
    fn asks_windows() {
        let dirs = [std::path::PathBuf::from(std::env::var("USERPROFILE").unwrap()).join("Desktop")];
        for (words, deep) in [(vec!["báo"], true), (vec!["bao"], true), (vec!["báo"], false), (vec!["báo", "tài"], true), (vec!["it's \"x"], true), (vec!["zzqqxy"], true)] {
            let t = std::time::Instant::now();
            let words: Vec<String> = words.into_iter().map(String::from).collect();
            let found = super::find(&dirs, &words, deep, 100).unwrap();
            println!("{words:?} deep {deep}: {} files, {} there, {} ms", found.len(), found.iter().filter(|p| p.exists()).count(), t.elapsed().as_millis());
        }
    }
}
