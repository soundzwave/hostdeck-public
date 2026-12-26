<p align="center"><img src="assets/icon-256.png" width="96" alt="Hostdeck"></p>

# Hostdeck

SSH, SFTP, Telnet, serial port, WinBox, RDP, VNC, device web interfaces and local terminals (cmd, PowerShell)
in the tabs of one window, with an encrypted vault for passwords and keys. For Windows 10/11; made by a network
engineer for MikroTik, Cisco and Linux work, MobaXterm-style.

English · [Русский](README.ru.md) · [Download](https://github.com/soundzwave/hostdeck-public/releases/latest)

## Screenshots

Hostdeck 0.2.1-beta with demo data. Device and OS icons appear in the host cards and session tree.

![Host cards and the session tree with device and OS icons](docs/screenshots/hosts.jpg)

[Host list and session tree](docs/screenshots/hosts-list.jpg) · [Local problem report preview](docs/screenshots/problem-report.jpg)

### Connection examples

These demo screenshots are from 0.1.0-beta.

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
  open tab, sections, local terminals and the vault state. Ctrl+B hides it; drag its edge to resize.
- **Hosts tab** (as in Termius): host cards or a list, folders (`group/subgroup`), search, quick connect
  `user@host:port`, host editor, *Keys & passwords*, *Known hosts*, *Settings*.
- **Device and OS icons** in the cards, list and session tree. Hostdeck uses names, addresses and available
  SSH identity information to choose an icon. Override it in the host editor under *Device / OS icon*.
  Detection uses the current connection and does not change the default connection protocol.
- **Folders** — *New folder* on the Hosts tab and in the session panel (`a/b` creates both levels); a folder stays
  while empty and can then be deleted. **Drag & drop** hosts and folders onto a folder, a host (into its folder) or
  empty space (the root); hovering over a closed folder opens it.
- **SSH** — xterm.js in WebView2 + SSH.NET: colours, UTF-8, resize, passwords, keys, keyboard-interactive (Cisco),
  legacy algorithms (RouterOS 6, IOS). The host key is remembered on first connect; a changed key raises a warning.
  Channels open with OpenSSH's 2 MiB window, which switches such as SNR need. A connection that breaks without the
  shell closing (reset, a link that stopped answering) ends the session instead of leaving a frozen tab.
- **Jump hosts** — a host can be reached *through* another one (like `ssh -J` / `ssh -L`): Hostdeck forwards a local
  port over the jump host's SSH connection, and SSH, SFTP, Telnet, WinBox, RDP, VNC and web tabs all go through it.
  Tabs share the connection for the same route. Chains support up to five hops, and loops are rejected before connecting. On MikroTik forwarding needs
  `/ip ssh set forwarding-enabled=local`.
- **Resource monitor** — a line at the bottom of SSH tabs: CPU, memory, disk and uptime of MikroTik
  (`/system resource print`) and Linux hosts (`/proc`, `df`; also load average and network rate), read every 5 s
  while the tab is visible, on a separate channel of the same connection. Memory and CPU are counted as htop does.
- **Device web interfaces** in a tab (FortiGate, Aruba, switches, WebFig): address bar, back/forward, *Open in
  browser*. Self-signed certificates are pinned by fingerprint like SSH host keys. The sign-in form of the page
  (FortiGate, WebFig, Aruba) is filled with the host's saved login and password — only on the host's own address —
  and you press *Log in* yourself; HTTP Basic logins come from the host's saved login. Device cookies live in a
  separate profile; the browser never saves passwords.
- **Files (SFTP)** with the SSH login: upload by button or drag & drop from Explorer, download files and folders,
  open a file with a double-click, rename, delete, a transfer queue with progress and cancel. A failed transfer keeps an
  existing copy intact. Replacing an existing remote file requires the server's POSIX rename extension.
- **Telnet** for devices without SSH: terminal type and window size, automatic login on `Username:` / `Password:`
  prompts, local echo for servers without echo.
- **Serial port** (console cable): port, speed, 8N1/7E1…, XON/XOFF or RTS/CTS; `COM3:115200` in the search box;
  speed change and *Send Break* from the tab menu.
- **Local terminal** — cmd, Windows PowerShell and PowerShell 7 through ConPTY.
- **Terminal highlighting** (as in MobaXterm): `down`, `error`, `timed out` in red, `up`, `connected`,
  `established` in green, `warning`, `disabled` in yellow, `trunk`, `access`, `interface` in violet, plus IP/MAC
  addresses and interface names. The word lists are editable in *Settings → Terminal highlighting*.
- **Terminal background** (as in Windows Terminal) — a picture behind the text of every terminal tab, with opacity,
  blur and placement; it stays on this computer.
- **Copy & paste** — copy on select with right-click paste (PuTTY/MobaXterm style), or Windows Terminal style when
  copy on select is off.
- **MultiExec** — keystrokes and pastes go to every marked terminal (SSH, Telnet, serial, local), shown as tiles.
- **Snippets** — saved commands, sent line by line with a short pause so slow devices keep every character; the
  *Snippets* button next to MultiExec or Ctrl+Shift+S in a terminal.
- **Session logging** to text files (no colours or escape sequences, optional time stamps): per tab or for all.
- **Search in the output** (Ctrl+Shift+F), **tab restore** at start.
- **Ping, traceroute, ports** — from a host's menu (`--ping <address>`): continuous ping with loss, latency, jitter
  and a two-minute graph; an mtr-style traceroute; a TCP port check. *Copy* gives the result as text.
- **TFTP and HTTP servers** — *+* next to the tabs → *TFTP / HTTP server* (`--servers`), as MobaXterm's Servers:
  devices fetch firmware and configs from a folder on this computer and save backups into it (TFTP with blksize and
  files over 32 MB; HTTP with Range and PUT/POST). The tab shows this computer's addresses, ready commands for Cisco,
  MikroTik and curl, transfers with progress, and what Windows Firewall (or a third-party firewall) does with
  incoming connections. The servers run only while the tab is open and answer anyone who can reach the computer.
- **WinBox** (3 or 4) embedded in a tab; open WinBox windows can be captured into tabs and released again.
- **RDP** through the Windows Remote Desktop control (NLA, clipboard, auto-reconnect, resolution follows the tab).
- **VNC** through noVNC (VNC password, VeNCrypt, Tight/ZRLE, clipboard, Ctrl+Alt+Del).
- **Import** — the WinBox address book (passwords go into the vault), MobaXterm sessions (with automatic sync: new
  sessions are added, changed ones updated, hosts deleted in Hostdeck are not brought back), PuTTY sessions (from the
  registry or a `.reg` export), Remote Desktop Manager (its local data source or an `.rdm` export) and CSV tables
  (Excel and other programs; columns named in English or Russian, comma, semicolon or tab, UTF-8 or ANSI).
- **Address matches** — when an imported address is already in the list or repeats within the import (SSH and RDP to
  one server, say), Hostdeck asks per address: one entry (the others fill its empty fields), the imported entry in
  place of the existing one, or all separately. *Import → Address matches…* does the same for the list itself.
- **Sync between computers** (*Settings → Sync*) — hosts, folders, accounts, snippets, known host keys, personal
  settings and passwords stay the same on all your computers through a shared folder (OneDrive, say). Each computer
  writes only its own file; the newest version of every record wins; passwords travel encrypted with the vault key,
  which is itself locked by the master password. The window, tabs and program paths stay per computer.
- **Animations** — tabs slide, cards and folders unfold, menus fade in; all of it can be turned off in
  *Settings → Interface*.
- **Updates** from GitHub releases: Hostdeck downloads the MSI, checks its SHA-256 against the release (and, when
  `Update\signers.txt` lists certificates, its signature). After a successful install Hostdeck starts again unless
  Windows needs a restart. Installer errors and restart requirements are shown separately.
- **Report a problem** — previews the Hostdeck and Windows versions and recent errors locally. Remove sensitive
  details, copy the text you want to share, and paste it into the blank GitHub issue if you choose to submit it.
- **Interface languages**: English and Russian (*Settings → Interface → Language*).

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
shortcuts; .NET is included. The MSI is not code-signed, so Windows SmartScreen may warn on the first run
(*More info → Run anyway*). Microsoft Edge WebView2 Runtime is required (it is part of Windows 11).

If you installed a build from the previous repository, install this MSI once to switch the update feed and issue links to the public repository.

## Keys

| Action | How |
|---|---|
| Connect | double-click a host: its own protocol, otherwise MikroTik → WinBox, Windows → RDP, others → SSH |
| Another protocol | right-click a host: SSH / WinBox / RDP / VNC / Web / Files / Ping |
| Search / quick connect | Ctrl+F; Enter — the found host or SSH to `user@host`, Shift+Enter — WinBox |
| Session tree | ↑/↓ — select, →/← — open/close a folder, Enter — connect, F2 — edit, Del — delete |
| Session panel | Ctrl+B — hide/show |
| New host | Ctrl+N |
| Local terminal | Ctrl+Shift+T or "+" next to the tabs |
| MultiExec | Ctrl+Shift+M or the button on the right; a terminal's participation — tab menu |
| Snippets | the *Snippets* button or Ctrl+Shift+S in a terminal: ↑/↓ — choose, Enter or click — send, Esc — close |
| Search in the output | Ctrl+Shift+F: Enter / Shift+Enter or F3 / Shift+F3 — next/previous |
| Files (SFTP) | Enter — open, Backspace — up, F2 — rename, Del — delete, F5 — refresh, Ctrl+A — select all |
| Tabs | Ctrl+Tab / Ctrl+Shift+Tab or Ctrl+PgDn / Ctrl+PgUp — switch, Ctrl+F4 or middle click — close, drag or Ctrl+Shift+PgUp/PgDn — reorder |
| Terminal | selecting copies, right-click / Ctrl+V / Shift+Insert pastes, Ctrl+wheel — font size |
| Reconnect | Enter in a closed session or the tab menu |

Command line: `Hostdeck.exe [--ssh|--sftp|--winbox|--rdp|--vnc|--telnet user@host:port]… [--web host[:port]|URL]…
[--ping host]… [--serial COM3[:115200]]… [--key file] [--shell cmd|powershell|pwsh] [--servers] [--capture]`.

## Data

- `%APPDATA%\Hostdeck\config.json` — hosts, accounts (no secrets), settings, known host keys.
- `%APPDATA%\Hostdeck\vault.json` — encrypted passwords and keys.
- `%LOCALAPPDATA%\Hostdeck` — WebView2 cache, sync state and `error.log`.
- `HOSTDECK_HOME=<folder>` keeps everything in one folder (portable use, tests).
- `ServerAddress` in `config.json` — the one address the TFTP and HTTP servers listen on (`127.0.0.1` for tests);
  empty — all of them.

## Build

.NET 10 SDK; packages come from nuget.org (see `nuget.config`).

```powershell
dotnet build
dotnet test tests\Hostdeck.Tests
powershell -ExecutionPolicy Bypass -File installer\build.ps1 -Version 0.2.1-beta
```

The build script writes the MSI to `dist\`. The `-Version` argument is optional and overrides the project defaults.
The tests (sync, vault, address matches, import, servers, updates, signatures…) run in their own temporary folder
(`HOSTDECK_HOME`) and never touch the real `config.json` or `vault.json`, nor Windows Hello.

Optional release signing: put the SHA-256 of a code-signing certificate into `Update\signers.txt`. `build.ps1` then
signs `Hostdeck.exe`, `Hostdeck.dll` and the MSI with it (from `Cert:\CurrentUser\My`, or `-Pfx`), and Hostdeck
installs only updates signed by a listed certificate. Empty (the default): updates are checked by SHA-256 alone.

### Releasing

1. Add a `## <version> — <date>` section to `CHANGELOG.md`; it becomes the release notes.
2. Set the version in `Hostdeck.csproj` and `installer\Hostdeck.Installer.wixproj` (for local builds; CI takes it from the tag).
3. `git tag v<version>` and `git push origin v<version>`.
4. `.github/workflows/release.yml` runs the tests, builds the MSI on a GitHub-hosted Windows runner and publishes the
   release with the CHANGELOG section and the file's SHA-256, which the in-app updater checks. The update check reads
   the releases anonymously, so the repository has to be public for it to work.

The workflow publishes tags such as `v0.2.1-beta` as regular GitHub releases. GitHub excludes releases marked as
prereleases from the `releases/latest` endpoint used by Hostdeck.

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
| `UI/Jump.cs`, `UI/ChannelWindow.cs` | jump hosts; SSH channels with a 2 MiB window |
| `UI/RdpView.cs`, `UI/VncView.cs`, `web/vnc.*` | RDP (ActiveX) and VNC (noVNC over the app's own TCP) |
| `UI/SftpView.cs`, `web/sftp.*` | SFTP files and transfers |
| `UI/BrowserView.cs`, `web/autofill.js` | device web interfaces, sign-in form filling |
| `UI/DiagView.cs`, `web/diag.*` | ping, traceroute, port check |
| `UI/ServersView.cs`, `Servers/`, `web/servers.*` | TFTP and HTTP servers, firewall check |
| `UI/WinBoxView.cs`, `WinBox/` | WinBox embedding, address book import |
| `Security/` | the vault, Windows Hello, accounts |
| `Import/` | MobaXterm (with auto-sync), PuTTY, Remote Desktop Manager and CSV import; address matches |
| `Sync/` | sync between computers through a shared folder |
| `Update/` | updates from GitHub releases, signature check, problem reports |
| `installer/` | MSI (WiX 5) |
| `tests/Hostdeck.Tests` | xUnit tests |

## Authors and license

soundzwave and Codex (OpenAI). [MIT License](LICENSE); third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

MikroTik, RouterOS and WinBox are trademarks of their owner; Hostdeck is not affiliated with MikroTik.
