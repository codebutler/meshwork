# Meshwork

Meshwork allows you to create a private, friend-to-friend virtual network that you can use to chat, post signed memos, browse and search shared files, and transfer files across friends without relying on central servers.

Created by Eric Butler and modernized to **.NET 11**, **Avalonia UI** (Desktop & Browser WebAssembly), **Ed25519 / X25519 / ChaCha20-Poly1305**, **MessagePack + LZ4**, and **serverless WebRTC** (with Nostr / WebTorrent signaling, UDP LAN multicast discovery, and direct TCP).

- **Try the Web Client:** https://codebutler.github.io/meshwork/app/
- **Legacy Website:** https://codebutler.github.io/meshwork/

---

## Features

- **Friend-to-Friend Mesh Routing:** Connect directly to trusted friends and route encrypted traffic across multiple hops using latency-weighted Dijkstra shortest-path routing.
- **Classic Meshwork Desktop & Web UI:** Faithfully preserves the classic Meshwork layout — zoomable Network Overview map with shortest-path highlighting, Users sidebar, tabbed Chatrooms & encrypted DMs, Signed Memos, File Browser, New Search / Search Results with saved searches, File Transfers, Connections, and Status Log (with optional Packet Inspector).
- **Multiple Networks:** Join and stay connected to multiple independent networks simultaneously.
- **Zero-Config Connectivity:** Connects automatically across NATs via WebRTC DataChannels (browser ↔ browser, browser ↔ desktop, desktop ↔ desktop) using public Nostr relays / WebTorrent trackers, plus automatic LAN multicast discovery and direct TCP on desktop.
- **One-Way Friend Requests:** Share your `meshwork://invite/...` link or public key; adding a friend pops up the **Accept Key** approval dialog on their side and connects automatically once trusted.
- **Swarming File Transfers & Indexing:** Chunked SHA-256 piece-verified transfers with multi-peer swarming, pause/resume/cancel, and global upload/download speed limits.
- **Modern Cryptography:** Ed25519 node identities and message signatures, X25519 ephemeral session key exchange, ChaCha20-Poly1305 authenticated encryption, and PBKDF2 + HKDF password-protected chatrooms.

---

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/)
- *(Optional, for Browser WebAssembly builds)* WebAssembly workload:
  ```bash
  dotnet workload install wasm-tools
  ```

---

## Running Meshwork

### Web App (Zero Install)
Open **https://codebutler.github.io/meshwork/app/** in any modern browser.
- Open **Connect to a Friend...** to copy your `meshwork://invite/...` link and paste a friend's invite link.
- To test two peers on the same machine, open a second browser or a Private/Incognito window (normal tabs in the same browser profile share `localStorage` and identity).

### Desktop App (macOS, Linux, Windows)
```bash
dotnet run --project src/Meshwork.Client.Avalonia.Desktop/Meshwork.Client.Avalonia.Desktop.csproj
```

For a Release launch:
```bash
dotnet run -c Release --project src/Meshwork.Client.Avalonia.Desktop/Meshwork.Client.Avalonia.Desktop.csproj
```

### macOS `.app` Bundle & `.dmg`
Build a self-contained, ad-hoc signed `dist/Meshwork.app` bundle (auto-detects `osx-arm64` or `osx-x64`):

```bash
./packaging/macos/build-macos-app.sh
```

Options:
- `--dmg` — also create `dist/Meshwork-<rid>.dmg`
- `--install` — install directly to `/Applications/Meshwork.app`
- `--rid osx-arm64|osx-x64` — target Apple Silicon or Intel explicitly

Pushing a version tag (`v*`) or triggering the **Build macOS App & DMG** GitHub Actions workflow builds both Apple Silicon and Intel DMGs automatically.

### Browser WebAssembly (Local Dev / Publish)
```bash
dotnet run --project src/Meshwork.Client.Avalonia.Browser/Meshwork.Client.Avalonia.Browser.csproj
```

Publish static files for hosting:
```bash
dotnet publish src/Meshwork.Client.Avalonia.Browser/Meshwork.Client.Avalonia.Browser.csproj -c Release -o publish
```

### Headless Console Daemon
```bash
dotnet run --project src/Meshwork.Client.ConsoleClient/Meshwork.Client.ConsoleClient.csproj
```

---

## Project Structure

- `src/Meshwork.Backend` — Core mesh engine, Ed25519/X25519/ChaCha20-Poly1305 crypto, Dijkstra router, MessagePack wire protocol, TCP/WebRTC transports, Nostr/WebTorrent signaling, LAN discovery, file indexing, search, and swarming transfers
- `src/Meshwork.Client.Avalonia` — Shared Avalonia UI views, view models, and zoomable network map control
- `src/Meshwork.Client.Avalonia.Desktop` — Cross-platform desktop entry point (macOS, Linux, Windows)
- `src/Meshwork.Client.Avalonia.Browser` — Browser WebAssembly entry point + JS WebRTC / `localStorage` interop
- `src/Meshwork.Client.ConsoleClient` — Headless daemon / CLI client
- `src/Meshwork.Common`, `src/Meshwork.Platform`, `src/Meshwork.Library.*` — Shared utilities, cross-platform services, STUN, CRC, and helpers
- `packaging/macos` — macOS `Info.plist`, `.icns` icon, and `.app` / `.dmg` build script
- `tests/Meshwork.Tests` — Unit, integration, WebRTC signaling, security, and Avalonia headless UI tests

---

## Building & Testing

```bash
dotnet build Meshwork.sln
dotnet test
```

---

## License

Meshwork is free software licensed under the GNU General Public License. See [COPYING](COPYING) for details.
