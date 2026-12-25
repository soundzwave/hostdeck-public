# Changelog

The section of a version (`## 0.1.0-beta …`) becomes the GitHub release notes when the tag `v0.1.0-beta` is pushed.

## 0.2.1-beta — 2026-12-25

- Device and operating-system icons in host cards, the list and the session tree, with automatic detection and a manual override.
- SFTP downloads and uploads preserve the existing file if the transfer fails. Replacing a remote file requires server support for POSIX rename.
- Sync compares the time of local saves with incoming edits and keeps deletion records so an offline computer cannot restore an older copy.
- SSH jump host chains are checked for loops before connecting.
- The updater reports Windows Installer errors, relaunches Hostdeck after a successful install without a pending reboot, and displays a restart notice when needed.
- Problem reports open in an editable local preview. The GitHub issue form opens empty. Copy only the text you want to share.
- The installer includes third-party notices and credits soundzwave and Codex (OpenAI).

## 0.2.0-beta — 2026-12-11

- Jump hosts: reach a host through another one over SSH (SSH, SFTP, Telnet, WinBox, RDP, VNC and web), chains of up to 5 hops.
- Ping, traceroute and port check tab (`--ping host`).
- TFTP and HTTP servers tab (`--servers`) for firmware, configs and backups, with a firewall check.
- Import from PuTTY, Remote Desktop Manager and CSV tables; addresses that already exist can be merged into one host.
- Sync between computers through a shared folder: hosts, folders, accounts, snippets, known hosts, settings and
  encrypted passwords.
- Folders that stay while empty; drag hosts and folders between folders.
- Device web interfaces: the sign-in form is filled with the host's saved login (you press *Log in* yourself).
- Terminal: background picture, editable highlight word lists with a violet “Info” group, right-click pastes when
  copy on select is on.
- SSH: a broken connection ends the session instead of freezing the tab; channels open with a 2 MiB window, so SNR
  switches work; the resource monitor counts memory and CPU as htop does.
- Report a problem: a GitHub issue with the version, Windows and the latest errors filled in.
- Updates can require a release signature (`Update/signers.txt`); empty by default.
- Animations (can be turned off), taskbar shortcuts keep their icon after updates.
- Tests run before every release.

## 0.1.0-beta — 2026-10-29

First public release.

- Tabs: SSH, SFTP, Telnet, serial port, embedded WinBox, RDP, VNC, device web interfaces, local cmd/PowerShell.
- Terminal: highlighting of states, IP/MAC addresses and interface names; MultiExec; snippets; search in the
  output; session logging; tab restore.
- Resource monitor at the bottom of SSH tabs for MikroTik and Linux hosts.
- Hosts: folders, search, quick connect; import of the WinBox address book and MobaXterm sessions with auto-sync.
- Encrypted password vault with a master password and optional Windows Hello.
- Updates from GitHub releases with a SHA-256 check.
- English and Russian interface.
