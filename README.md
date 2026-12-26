<p align="center"><img src="assets/icon-256.png" width="96" alt="Hostdeck"></p>

# Hostdeck

SSH, SFTP, Telnet, serial port, WinBox, RDP, VNC, device web interfaces and local terminals (cmd, PowerShell)
in the tabs of one window, with an encrypted vault for passwords and keys. For Windows 10/11; made by a network
engineer for MikroTik, Cisco and Linux work, MobaXterm-style.

English · [Русский](README.ru.md) · [Download](https://github.com/soundzwave/hostdeck-public/releases/latest)

An experimental native **Linux ARM64 / buntOS (Lenovo TB375FC)** frontend is available:
[installation, build and platform differences](linux/README.md). It shares the web UI and
vault format, uses GTK4/WebKit, and opens RDP through an external FreeRDP client.
Embedded WinBox and MultiExec are not yet ported.

## Screenshots

The screenshots show demo data: documentation addresses, test servers instead of real devices.

**Hosts** — the session panel on the left, a folder of host cards:

![Hosts tab and the session panel](docs/screenshots/hosts.png)

**SSH** — states, IP and MAC addresses and interface names highlighted in the output, the resource monitor at the bottom:

![SSH session with RouterOS](docs/screenshots/ssh.png)

**MultiExec** — one command to four routers at once, each one's output in its own tile:

![MultiExec on four routers](docs/screenshots/multiexec.png)

**Files (SFTP)**, **a device's web interface** and **snippets**:

![SFTP tab](docs/screenshots/sftp.png)

![A switch's web interface in a tab](docs/screenshots/web.png)

![Snippets](docs/screenshots/snippets.png)

## Features

- **Session panel** on the left (as in MobaXterm), visible on every tab: folder tree, search, a dot on hosts with an
  open tab, sections, local terminals and the vault state. Ctrl+B hides it.
- **Hosts tab** (as in Termius): host cards or a list, folders (`group/subgroup`), search, quick connect
  `user@host:port`, host editor, *Keys & passwords*, *Known hosts*, *Settings*.
- **SSH** — xterm.js in WebView2 + SSH.NET: colours, UTF-8, resize, passwords, keys, keyboard-interactive (Cisco),
  legacy algorithms (RouterOS 6, IOS). The host key is remembered on first connect; a changed key raises a warning.
- **Resource monitor** — a line at the bottom of SSH tabs: CPU, memory, disk and uptime of MikroTik
  (`/system resource print`) and Linux hosts (`/proc`, `df`; also load average and network rate), read every 5 s
  while the tab is visible, on a separate channel of the same connection.
- **Device web interfaces** in a tab (FortiGate, Aruba, switches, WebFig): address bar, back/forward, *Open in
  browser*. Self-signed certificates are pinned by fingerprint like SSH host keys; HTTP Basic logins come from the
  host's saved login. Device cookies live in a separate profile; the browser never saves passwords.
- **Files (SFTP)** with the SSH login: upload by button or drag & drop from Explorer, download files and folders,
  rename, delete, a transfer queue with progress and cancel.
- **Telnet** for devices without SSH: terminal type and window size, automatic login on `Username:` / `Password:`
  prompts, local echo for servers without echo.
- **Serial port** (console cable): port, speed, 8N1/7E1…, XON/XOFF or RTS/CTS; `COM3:115200` in the search box;
  speed change and *Send Break* from the tab menu.
- **Local terminal** — cmd, Windows PowerShell and PowerShell 7 through ConPTY.
- **Terminal highlighting** (as in MobaXterm): `down`, `error`, `timed out` in red, `up`, `connected`,
  `established` in green, `warning`, `disabled` in yellow, plus IP/MAC addresses and interface names.
- **MultiExec** — keystrokes and pastes go to every marked terminal (SSH, Telnet, serial, local), shown as tiles.
- **Snippets** — saved commands, sent line by line with a short pause so slow devices keep every character; the
  *Snippets* button next to MultiExec or Ctrl+Shift+S in a terminal.
- **Session logging** to text files (no colours or escape sequences, optional time stamps): per tab or for all.
- **Search in the output** (Ctrl+Shift+F), **tab restore** at start.
- **WinBox** (3 or 4) embedded in a tab; open WinBox windows can be captured into tabs and released again.
- **RDP** through the Windows Remote Desktop control (NLA, clipboard, auto-reconnect, resolution follows the tab).
- **VNC** through noVNC (VNC password, VeNCrypt, Tight/ZRLE, clipboard, Ctrl+Alt+Del).
- **Import** of the WinBox address book (passwords go into the vault) and MobaXterm sessions, with automatic sync
  from MobaXterm: new sessions are added, changed ones updated, hosts deleted in Hostdeck are not brought back.
- **Updates** from GitHub releases: Hostdeck downloads the MSI, checks its SHA-256 against the release, installs it
  after closing and starts again.
- **Interface languages**: English and Russian (*Settings → Language*).

## Password vault

- Passwords and SSH keys are kept in `vault.json`, encrypted with AES-256-GCM. The vault key is wrapped with the
  master password (PBKDF2-SHA256, 600 000 iterations) and, if enabled, with a Windows Hello key (a TPM-backed
  signature that needs the PIN or biometrics).
- The master password cannot be recovered. Windows Hello works only on the computer where it was turned on.
- The vault locks after idle time (15 minutes by default) and with Windows (Win+L). Open sessions stay connected;
  the unlock dialog appears when a new connection needs a password.
- **Accounts** (*Keys & passwords*): a login with a password and/or SSH key shared by many hosts; one of them can be
  the default for hosts without their own login.
- *Copy password* keeps it on the clipboard for 30 seconds.
- WinBox only accepts a password on its command line (`WinBox.exe <address> <login> <password>`), so it is visible
  in the process list to the current user and administrators.

## Install

Download `Hostdeck-<version>-x64.msi` from [Releases](https://github.com/soundzwave/hostdeck-public/releases). It installs for
the current user into `%LocalAppData%\Programs\Hostdeck` (no administrator rights), with Start menu and desktop
shortcuts; .NET is included. The MSI is not code-signed yet, so Windows SmartScreen may warn on the first run
(*More info → Run anyway*). Microsoft Edge WebView2 Runtime is required (it is part of Windows 11).

## Keys

| Action | How |
|---|---|
| Connect | double-click a host: its own protocol, otherwise MikroTik → WinBox, Windows → RDP, others → SSH |
| Another protocol | right-click a host: SSH / WinBox / RDP / VNC / Web / Files |
| Search / quick connect | Ctrl+F; Enter — the found host or SSH to `user@host`, Shift+Enter — WinBox |
| Session panel | Ctrl+B — hide/show |
| New host | Ctrl+N |
| Local terminal | Ctrl+Shift+T or "+" next to the tabs |
| MultiExec | Ctrl+Shift+M or the button on the right; a terminal's participation — tab menu |
| Snippets | the *Snippets* button or Ctrl+Shift+S in a terminal: ↑/↓ — choose, Enter or click — send, Esc — close |
| Search in the output | Ctrl+Shift+F: Enter / Shift+Enter or F3 / Shift+F3 — next/previous |
| Tabs | Ctrl+Tab / Ctrl+Shift+Tab or Ctrl+PgDn / Ctrl+PgUp — switch, Ctrl+F4 or middle click — close, drag to reorder |
| Terminal | selecting copies, right-click / Ctrl+V / Shift+Insert pastes, Ctrl+wheel — font size |
| Reconnect | Enter in a closed session or the tab menu |

Command line: `Hostdeck.exe [--ssh|--sftp|--winbox|--rdp|--vnc|--telnet user@host:port]… [--web host[:port]|URL]…
[--serial COM3[:115200]]… [--key file] [--shell cmd|powershell|pwsh] [--capture]`.

## Data

- `%APPDATA%\Hostdeck\config.json` — hosts, accounts (no secrets), settings, known host keys.
- `%APPDATA%\Hostdeck\vault.json` — encrypted passwords and keys.
- `%LOCALAPPDATA%\Hostdeck` — WebView2 cache and `error.log`.
- `HOSTDECK_HOME=<folder>` keeps everything in one folder (portable use, tests).

## Build

.NET 10 SDK; packages come from nuget.org (see `nuget.config`).

```powershell
dotnet build
powershell -ExecutionPolicy Bypass -File installer\build.ps1 [-Version 0.1.0-beta]   # MSI into dist\ (WiX 5 from NuGet)
```

### Releasing

1. Add a `## <version> — <date>` section to `CHANGELOG.md`; it becomes the release notes.
2. Set the version in `Hostdeck.csproj` and `installer\Hostdeck.Installer.wixproj` (for local builds; CI takes it from the tag).
3. `git tag v<version>` and `git push origin v<version>`.
4. `.github/workflows/release.yml` builds the MSI on a GitHub-hosted Windows runner and publishes the release with
   the CHANGELOG section and the file's SHA-256, which the in-app updater checks.

`HOSTDECK_UPDATE_API=<url>` points the update check at another "latest release" endpoint (tests).

## Layout

| Path | What |
|---|---|
| `UI/MainForm.cs` | the window: tabs, MultiExec, import, shortcuts |
| `UI/HomeView.cs`, `web/home.*` | Hosts tab: hosts, accounts, snippets, known hosts, settings |
| `UI/SidebarView.cs`, `web/sidebar.*` | the session panel |
| `Lang.cs`, `lang/*.json` | interface languages: English in the code, translations as English → text maps |
| `UI/TerminalView.cs`, `web/terminal.*` | the terminal (xterm.js); `SshView`, `TelnetView`, `SerialView`, `LocalShellView` |
| `Terminal/` | ConPTY, Telnet, serial ports, session logs, the resource monitor |
| `UI/RdpView.cs`, `UI/VncView.cs`, `web/vnc.*` | RDP (ActiveX) and VNC (noVNC over the app's own TCP) |
| `UI/SftpView.cs`, `web/sftp.*` | SFTP files and transfers |
| `UI/BrowserView.cs` | device web interfaces |
| `UI/WinBoxView.cs`, `WinBox/` | WinBox embedding, address book import |
| `Security/` | the vault, Windows Hello, accounts |
| `Import/` | MobaXterm import and auto-sync |
| `Update/Updater.cs` | updates from GitHub releases |
| `installer/` | MSI (WiX 5) |

## Authors and license

soundzwave and Claude (Anthropic). [MIT License](LICENSE); third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

MikroTik, RouterOS and WinBox are trademarks of their owner; Hostdeck is not affiliated with MikroTik.
