//! The local server's database tool (`/dbtool/` on its HTTP port).
//!
//! The server writes `<tool dir>/dbtool-token` when it starts (line 1: a 64-hex bearer token made for that run,
//! line 2: its HTTP port) and deletes it on a clean stop; see `AscNet.Common/Database/Transfer/DbToolAccess.cs`.
//! The tool dir is `ASCNET_DB_TOOL_DIR`, which the launcher sets to [`directory`] for every server it starts, so
//! the launcher and the server agree on it whatever the platform's application-data folder is. The page reads the
//! token from the URL fragment, which the browser never sends to the server, and clears it from the address bar.
//!
//! The token grants full read/write access to the local database, so it is never logged or shown; only the URL
//! handed to the default browser carries it.

use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

pub const TOKEN_FILE: &str = "dbtool-token";
/// The server's environment variable for the tool dir (token file and database backups).
pub const DIRECTORY_ENV: &str = "ASCNET_DB_TOOL_DIR";
/// The persistent `config.json` the launcher installs over the server's own before every start; the tool's
/// settings page writes both, so a change survives the next start.
pub const PERSISTENT_CONFIG_ENV: &str = "ASCNET_PERSISTENT_CONFIG";
const TOKEN_LEN: usize = 64;
/// More than any valid file (64 + 1 + 5 + 1 bytes); a bigger file is not the server's.
const FILE_LIMIT: u64 = 256;
/// File times can be coarser than the clock the launcher read before starting the server.
const CLOCK_SLACK: Duration = Duration::from_secs(2);

/// Where the servers the launcher starts keep the token file and their database backups.
pub fn directory(root: &Path) -> PathBuf {
    root.join("data").join("dbtool")
}

/// What the server wrote. `Debug` leaves the token out.
#[derive(Clone, PartialEq, Eq)]
pub struct Access {
    token: String,
    port: u16,
}

impl std::fmt::Debug for Access {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Access").field("token", &"<redacted>").field("port", &self.port).finish()
    }
}

impl Access {
    pub fn port(&self) -> u16 {
        self.port
    }

    /// The tool's address with the token in the fragment.
    pub fn url(&self) -> String {
        format!("http://127.0.0.1:{}/dbtool/#t={}", self.port, self.token)
    }
}

/// Why the tool can't be opened. Each has its own sentence in the launcher's languages.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Unavailable {
    /// No local server is running.
    NotRunning,
    /// The server is up but its token file is missing, stale, unreadable or for another port: it is still
    /// starting, or it is a server another program started.
    NotReady,
}

/// The token file's contents, or `None` when they are not exactly what the server writes.
pub fn parse(text: &str) -> Option<Access> {
    let mut lines = text.strip_suffix('\n').unwrap_or(text).split('\n');
    let token = lines.next()?.trim_end_matches('\r');
    let port = lines.next()?.trim_end_matches('\r');
    if lines.next().is_some() {
        return None;
    }
    if token.len() != TOKEN_LEN || !token.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b)) {
        return None;
    }
    if port.is_empty() || port.len() > 5 || !port.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    let port: u16 = port.parse().ok().filter(|p| *p != 0)?;
    Some(Access { token: token.to_owned(), port })
}

/// Reads the token file in `dir` for the server answering on `port`. `started`: when the launcher started that
/// server (a file older than that belongs to an earlier run); `None` for a server it found already running.
pub fn read(dir: &Path, port: u16, started: Option<SystemTime>) -> Result<Access, Unavailable> {
    let path = dir.join(TOKEN_FILE);
    let file = fs::File::open(&path).map_err(|_| Unavailable::NotReady)?;
    let meta = file.metadata().map_err(|_| Unavailable::NotReady)?;
    if !meta.is_file() || meta.len() > FILE_LIMIT {
        return Err(Unavailable::NotReady);
    }
    if let Some(started) = started {
        let modified = meta.modified().map_err(|_| Unavailable::NotReady)?;
        if modified + CLOCK_SLACK < started {
            return Err(Unavailable::NotReady);
        }
    }
    let mut text = String::new();
    file.take(FILE_LIMIT).read_to_string(&mut text).map_err(|_| Unavailable::NotReady)?;
    let access = parse(&text).ok_or(Unavailable::NotReady)?;
    if access.port != port {
        return Err(Unavailable::NotReady);
    }
    Ok(access)
}

/// Hands `url` to the default browser. The URL carries the token, so callers log only the outcome.
pub fn open_in_browser(url: &str) -> bool {
    #[cfg(windows)]
    {
        use windows::{core::{w, PCWSTR}, Win32::UI::{Shell::ShellExecuteW, WindowsAndMessaging::SW_SHOWNORMAL}};
        let wide: Vec<u16> = url.encode_utf16().chain(Some(0)).collect();
        // ShellExecuteW reports success with a value greater than 32.
        unsafe { ShellExecuteW(None, w!("open"), PCWSTR(wide.as_ptr()), None, None, SW_SHOWNORMAL).0 as isize > 32 }
    }
    #[cfg(not(windows))]
    {
        std::process::Command::new(if cfg!(target_os = "macos") { "open" } else { "xdg-open" })
            .arg(url)
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .is_ok()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const TOKEN: &str = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("ascnet-dbtool-{}-{name}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn parses_what_the_server_writes() {
        let access = parse(&format!("{TOKEN}\n8080\n")).unwrap();
        assert_eq!(access.port(), 8080);
        assert_eq!(access.url(), format!("http://127.0.0.1:8080/dbtool/#t={TOKEN}"));
        // Without the final newline and with Windows line ends.
        assert_eq!(parse(&format!("{TOKEN}\n8080")).unwrap().port(), 8080);
        assert_eq!(parse(&format!("{TOKEN}\r\n8080\r\n")).unwrap().port(), 8080);
        assert_eq!(parse(&format!("{TOKEN}\n65535\n")).unwrap().port(), 65535);
    }

    #[test]
    fn rejects_anything_else() {
        let upper = TOKEN.to_uppercase();
        for bad in [
            String::new(),
            "\n".into(),
            format!("{TOKEN}\n"),
            format!("{TOKEN}\n\n"),
            format!("{}\n8080\n", &TOKEN[..63]),
            format!("{TOKEN}0\n8080\n"),
            format!("{upper}\n8080\n"),
            format!("{}g\n8080\n", &TOKEN[..63]),
            format!("{TOKEN}\n0\n"),
            format!("{TOKEN}\n65536\n"),
            format!("{TOKEN}\n-1\n"),
            format!("{TOKEN}\n+80\n"),
            format!("{TOKEN}\n 8080\n"),
            format!("{TOKEN}\n080800\n"),
            format!("{TOKEN}\n8080\nextra\n"),
            format!("{TOKEN}/../x\n8080\n"),
            format!("{TOKEN}#x\n8080\n"),
        ] {
            assert!(parse(&bad).is_none(), "accepted {bad:?}");
        }
    }

    #[test]
    fn debug_never_shows_the_token() {
        let access = parse(&format!("{TOKEN}\n8080\n")).unwrap();
        let shown = format!("{access:?}");
        assert!(!shown.contains(TOKEN), "{shown}");
        assert!(shown.contains("8080"));
    }

    #[test]
    fn reads_only_a_fresh_file_for_the_right_port() {
        let dir = temp_dir("read");
        let started = SystemTime::now();
        assert_eq!(read(&dir, 8080, Some(started)), Err(Unavailable::NotReady), "missing file");

        fs::write(dir.join(TOKEN_FILE), format!("{TOKEN}\n8080\n")).unwrap();
        assert_eq!(read(&dir, 8080, Some(started)).unwrap().port(), 8080);
        assert_eq!(read(&dir, 8080, None).unwrap().port(), 8080);
        assert_eq!(read(&dir, 18080, Some(started)), Err(Unavailable::NotReady), "another server's port");

        // A file from a run before this server started.
        let later = SystemTime::now() + Duration::from_secs(60);
        assert_eq!(read(&dir, 8080, Some(later)), Err(Unavailable::NotReady), "stale file");
        assert_eq!(read(&dir, 8080, None).unwrap().port(), 8080, "a found server has no start time to compare");

        fs::write(dir.join(TOKEN_FILE), "x".repeat(FILE_LIMIT as usize + 1)).unwrap();
        assert_eq!(read(&dir, 8080, None), Err(Unavailable::NotReady), "oversized file");
        fs::write(dir.join(TOKEN_FILE), "not a token\n8080\n").unwrap();
        assert_eq!(read(&dir, 8080, None), Err(Unavailable::NotReady), "garbage");
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn directory_is_inside_the_launcher_root() {
        let root = Path::new("launcher-root");
        assert_eq!(directory(root), root.join("data").join("dbtool"));
    }
}
