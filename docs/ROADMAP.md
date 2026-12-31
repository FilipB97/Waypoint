# Roadmap

Goal: one modern app for every remote connection, replacing `mstsc.exe`, PuTTY, WinSCP and Postman
day to day, with an easy way over from dated managers (mRemoteNG, RDCMan). Order reflects current
priorities. Last updated for **v3.8.0**.

## Done

### Windows (v1.1 → v1.9.4)

- ✅ **Protocols** — tabbed **RDP** (official `mstscax`, dynamic resolution, RD Gateway, RemoteApp,
  `/admin` session), **SSH**, **Telnet** and **serial** on an embedded xterm.js terminal, **VNC**,
  web links.
- ✅ **SSH** — host-key verification (TOFU), key passphrase prompt, keyboard-interactive,
  **port-forward tunnels**, search, links, **transcript** export, terminal themes that follow the app.
- ✅ **Files** — dual-pane **SFTP / FTP / FTPS** manager (recursive transfers, preview, filter),
  FTPS certificate pinning.
- ✅ **File editor** — Monaco editor for remote files with safe atomic save (encoding, line endings,
  owner/permissions preserved) and **save via sudo** for root-owned files.
- ✅ **REST / API client** — collections and folders, environments with `{{variables}}`,
  Bearer/Basic with inheritance, pre-request and test scripts (`pm.*`), history, **Postman import**.
- ✅ **Organisation** — groups, tags, pinned servers, drag-and-drop, reachability dots
  and latency, dashboard and recents, connection log, command palette, snippets.
- ✅ **Credentials** — Windows Credential Manager, shared **credential profiles**, "connect as",
  password generator.
- ✅ **Connections** — SSH agent and Pageant, jump servers (chains), step-by-step connection check,
  terminal sessions saved to files.
- ✅ **Shared server list** — Windows and macOS through a synced folder, without passwords
  ([specs/sync.md](specs/sync.md)).
- ✅ **Password managers** — passwords read from 1Password, Bitwarden or KeePassXC when connecting; the server
  only stores a reference to the entry.
- ✅ **Proton Pass** — passwords from an export file matched to servers and profiles.
- ✅ **Tailscale** — tailnet computers on the Dashboard, hints in the connection check.
- ✅ **Migration** — imports from `~/.ssh/config`, mstsc history, `.rdp`, **mRemoteNG**, **RDCMan**,
  **Remote Desktop Manager**, **FileZilla**; profile export/import.
- ✅ **App** — multi-monitor session windows, focus mode, full screen, themes and palette presets,
  English / Polish, tray icon and global quick-connect hotkey, Wake-on-LAN, **auto-update**,
  optional Authenticode signing in the release workflow.

### macOS (new in v1.9.4)

Current macOS plan (bugs, improvements, new features, order): [specs/mac-roadmap.md](specs/mac-roadmap.md).

- ✅ **Native SwiftUI app** (`mac/`, universal Apple silicon + Intel, macOS 14+) with feature parity:
  SSH (system `ssh`, Keychain), built-in RDP (FreeRDP in a tab; Microsoft Windows App optional), SFTP/FTP/FTPS with dual pane,
  Monaco file editor with sudo save, Telnet/serial, VNC via Screen Sharing, REST client,
  credential profiles, imports, themes. Shares data formats with Windows (`servers.json`,
  `credprofiles.json`, `rest.json`, …) and ships as `Waypoint-<version>-mac.zip` in every release.
  Details: [mac/README.md](../mac/README.md).

## Next

- **Trusted code signing** — today the exe is optionally self-signed (SmartScreen still warns);
  Azure Trusted Signing or SignPath (OSS). On macOS: Developer ID + notarization (no right-click →
  Open on first launch).
- **winget** manifest (`winget install waypoint`).
- **ARM64 build** for Windows on ARM.
- **Screen capture & recording** of sessions.

## Hardening & polish

Full write-up: [REVIEW.md](REVIEW.md). The 2026-07 review items are done (PRs #105–#112), except:

- **B1/B2 — `MainWindow.xaml.cs` size.** In progress: `SessionManager`, `ServerTreeController`,
  `TabStripController`, `FullscreenController`, `UpdateService` and `ReachabilityService` are
  extracted (≈5100 → ≈3400 lines). Continue one controller per PR with manual regression testing
  ([REFACTOR-MAINWINDOW.md](REFACTOR-MAINWINDOW.md)).
- **M2** — FTP "Auto" falls back to plaintext without a warning (also D6: one-time plaintext warning).
- **M3** — REST variables have no "secret" type (plaintext in `environments.json`).
- **D4** — configurable scrollback.
- **D7** — per-request / per-collection REST timeout (today a fixed 60 s).

## Later / ideas

- **Virtual machine lists** — machines from **Proxmox VE**, **Hyper-V** and **Azure** next to the server list:
  see their state, start and stop them, connect with one click. Proxmox has a REST API with tokens, Hyper-V is
  reachable through PowerShell on Windows, Azure through the `az` tool. Order to decide when someone needs it.
- Portable mode (settings next to the exe).
- Tabs in multiple main windows on macOS (today: a tab can be moved to its own window).
- Embedded VNC viewer on macOS (today: Screen Sharing).
