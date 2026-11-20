# Hostdeck for Linux ARM64

Native GTK4/WebKit6 frontend for the Lenovo TB375FC running buntOS (Debian
forky/sid, ARM64). The Linux frontend uses Python and distribution libraries;
it reuses the Windows frontend's `web/` pages, xterm.js, noVNC, Russian
translations, PascalCase `config.json` schema and AES-256-GCM `vault.json` v1
format. No Wine, Windows .NET runtime, Electron or local HTTP server is required.
The Windows application and MSI remain independent.

## Install

Download/build `hostdeck_0.1.0~beta+linux.5_all.deb`, then:

```sh
sudo apt install ./hostdeck_0.1.0~beta+linux.5_all.deb
hostdeck
```

`Architecture: all` is intentional: the package contains Python and web assets.
APT installs native ARM64 GTK/WebKit/cryptography libraries on an ARM64 system,
or x86_64 libraries on x86_64. Python 3.11+, GTK4 and WebKitGTK 6.0 are required.
The app runs as the desktop user, including under Wayland.
On TB375FC with the newer Mesa driver installed in `/opt/mesa`, the launcher
selects the Mali render node and mounts `/opt/mesa` read-only in WebKit's
bubblewrap sandbox before creating web processes. Otherwise sandboxed processes
fall back to the older system Mesa libraries and software rendering. The sandbox
stays enabled and GPU drivers are not modified. Older tablet images without that
driver directory retain the shared-memory fallback.

GtkPaned normally claims touch drags within 50 logical pixels of its divider,
including the sidebar's Settings button. Hostdeck disables that broad touch
gesture and handles touch resizing only within 8 pixels of the divider. Mouse
resizing remains enabled; sidebar controls receive ordinary finger taps.

For buntOS images using a Debian snapshot, check `apt -s install` first. On the
tested TB375FC image, matching `gir1.2-soup-3.0=3.8.0-3` and
`libharfbuzz-icu0=12.3.2-2+b2` avoided upgrading desktop libraries. These exact
versions are image-specific, not general package requirements.

Run from a checkout after installing the dependencies in the package control file:

```sh
sh linux/hostdeck
```

For a USB serial adapter, add your desktop user to `dialout` and log out/in:

```sh
sudo usermod -aG dialout "$USER"
```

## Available and platform differences

| Feature | Linux frontend |
| --- | --- |
| Host folders, search, cards/list, sidebar, host editor | Shared Windows pages |
| Settings | Button in the original sidebar, or Ctrl+, |
| SSH | Paramiko; passwords, OpenSSH/PEM keys, agent/default key lookup, host-key confirmation |
| SFTP | Upload/download, directories, rename/delete, progress, cancellation, overwrite confirmation |
| Local terminal | Bash in a controlling PTY; resize, job control, UTF-8, xterm search/highlighting/snippets |
| Serial | `/dev/ttyUSB*`, `/dev/ttyACM*`, `/dev/serial/by-id/*`; baud/parity/flow settings |
| Telnet | Interactive terminal with IAC, terminal type and window-size negotiation; enter login manually |
| VNC | Shared noVNC page over a native TCP connection |
| Device websites | Separate unprivileged WebKit views, address/navigation bar, fingerprint confirmation for invalid TLS certificates |
| Resource monitor | Separate SSH exec channel every 5 seconds; Linux/RouterOS readings |
| Vault | Compatible master-password encryption, idle timeout and logind LockedHint locking |
| RDP | External FreeRDP window; client prompts for password; install `freerdp-wayland` / `freerdp-sdl` (or the older `freerdp3-*` package names) |
| WinBox | Optional compatible external executable; no embedded Win32 window capture. Auto defaults MikroTik to SSH |
| Import | Hostdeck `config.json` + adjacent `vault.json` from Windows; no direct MobaXterm/WinBox importer |
| Updates | Install a newer `.deb`; MSI updater is not used |
| MultiExec, Windows Hello | Not implemented in this first Linux frontend |

The Linux port does not claim parity with the Windows release. In particular,
RDP/WinBox are not embedded, native Linux ARM64 WinBox is not bundled, PPK keys
must be converted to OpenSSH, and terminal logging is plain text with ANSI
stripping rather than a full terminal recording. Bluetooth/physical USB serial
adapters and real RDP/WinBox servers require hardware/manual testing.

## Data and migration

Data is stored in `${XDG_CONFIG_HOME:-$HOME/.config}/Hostdeck`. Set
`HOSTDECK_HOME=/some/private/directory` to use a separate portable/test profile.
Only one Linux process can open each data directory. Config/vault writes are
atomic with mode 0600. Secrets never go into process arguments.

To migrate from Windows, copy both `config.json` and `vault.json` to a private
folder on Linux, then use **Import**. Importing credentials into an existing
Linux vault is deliberately rejected; use a fresh profile so neither vault is
overwritten. Unlock with the original master password. Windows Hello remains
Windows-only, and old DPAPI passwords must first be migrated to a vault on the
original Windows computer. Back up both files before migration.

The vault format and cryptographic contexts match `Security/Vault.cs`:
PBKDF2-HMAC-SHA256 (600,000 iterations), 256-bit wrapping/data keys, 12-byte
nonces and 16-byte AES-GCM tags. Existing HelloKey metadata is preserved when
editing an imported vault. Python cannot guarantee erasure of every immutable
copy of secrets in interpreter memory.

Hostdeck's native bridge exists only in trusted `hostdeck://app/` pages. Device
websites use separate views without the bridge and cannot navigate the privileged
views. No localhost API is exposed. SSH key changes and invalid TLS certificates
require confirmation, with fingerprints shown.

## Build and validate

```sh
PYTHONPATH=linux python3 -m unittest discover -s linux/tests -v
PYTHONPATH=linux GTK_A11Y=none LIBGL_ALWAYS_SOFTWARE=1 GSK_RENDERER=cairo \
  xvfb-run -a dbus-run-session -- python3 linux/tests/smoke_gui.py
PYTHONPATH=linux GTK_A11Y=none LIBGL_ALWAYS_SOFTWARE=1 GSK_RENDERER=cairo \
  xvfb-run -a dbus-run-session -- python3 linux/tests/smoke_vnc.py
sh linux/build-deb.sh
```

The integration tests start actual SSH/SFTP transports, run a Bash PTY and use a
PTY-backed serial port. The GUI smoke test loads real GTK/WebKit, the shared
host/settings pages and xterm, then checks bidirectional Bash input/output.
The VNC smoke test negotiates a real RFB connection and validates a decoded
framebuffer pixel through the bundled noVNC module and native TCP bridge.
`linux.yml` runs these checks and uploads the `.deb` as an Actions artifact.

To measure actual rendering on a desktop (opens a temporary test profile):

```sh
PYTHONPATH=linux python3 linux/tests/bench_render.py
```

Measured on the TB375FC at a 1017×593 CSS-pixel viewport and devicePixelRatio 3,
using 12 page switches and 90 scroll frames with the same visual effects:

| Median | linux.4 software fallback | Installed linux.5 with sandboxed Mesa |
| --- | --- | --- |
| Frame interval while scrolling | 131 ms (~8 fps) | 34 ms (~29 fps) |
| Hosts/settings switch (two animation frames) | 202 ms | 77 ms |

These are local measurements, not performance guarantees for remote desktops.

Runtime dependencies are installed from Debian/Ubuntu rather than bundled:
PyGObject/GTK4/WebKitGTK, Paramiko, cryptography and pySerial. See the repository's
third-party notices for licenses.
