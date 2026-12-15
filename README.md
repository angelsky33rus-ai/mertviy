# Mertviy

Standalone Windows x64 app. The executable embeds runtime files from Flowseal `zapret-discord-youtube` 2.0.0 (zapret2 engine, `winws2.exe`), extracts them under `%LOCALAPPDATA%\Mertviy`, tests service profiles from `Config/service-profiles.json`, starts its own `winws2.exe` process, and runs a built-in Telegram WebSocket proxy. The user does not need to install or manually start a separate zapret installation. Mertviy's application and profiles are maintained separately; its packet-processing engine is derived from upstream projects, not an original Mertviy engine.

## What changed in 0.2.0

- The engine was updated to Flowseal 2.0.0 with the new zapret2 CLI (`--wf-tcp-out`, `--lua-desync`, `--lua-init`, templates and imports). Profiles now mirror the `general.bat` + `FAKE TLS AUTO` strategy set: fake TLS ClientHello fakes, multisplit/multidisorder options, QUIC fakes, and Discord voice.
- A built-in Telegram bypass was added: a native C# MTProto WebSocket proxy (`TelegramProxy.cs`, a reimplementation of the Flowseal tg-ws-proxy protocol). It listens on `127.0.0.1:1443`, and the **Подключить Telegram** button opens a `tg://proxy` link so Telegram adds the proxy automatically — no manual proxy IP/secret entry is needed. Traffic is relayed over WebSocket to `kws*.web.telegram.org` with a direct-TCP fallback to data center IPs.
- IP-based blocking is covered by always-on catch-all profiles (`IP Quic`, `IP TLS`) that apply the full upstream ipset list (33k+ networks) extended with Telegram data center ranges.
- QUIC and YouTube WS (wssize compensation for `googlevideo.com`) are enabled by default; both have checkboxes.

## Build

Requires the .NET 8 SDK and Windows Desktop targeting pack. The embedded files are in `EngineAssets`.

```powershell
dotnet publish .\Mertviy.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish
```

To build the MSI after publishing the executable, install WiX Toolset 5.0.2 into a local tools folder and run:

```powershell
dotnet tool install --tool-path .\tools\wix wix --version 5.0.2
.\tools\wix\wix.exe build .\packaging\Mertviy.wxs -arch x64 -d Version=0.2.0 -d PublishDir=publish -o .\publish\Mertviy-0.2.0-win-x64.msi
```

The MSI installs Mertviy per-machine under `Program Files` and creates a Start Menu shortcut for the installing user. It supports major-version upgrades and uninstall through Windows Settings.

## Notes

- Mertviy requests Administrator privileges because WinDivert needs them. The built-in Telegram proxy itself is an ordinary localhost TCP listener and does not require Administrator rights.
- On launch, the app tests HTTPS probes for YouTube, Discord and Telegram using several profiles, saves the fastest successful profile per service, and starts its own engine process.
- HTTPS probes do not reproduce every browser or native app connection. Domain profiles do not bypass IP blocking on their own; the IP catch-all profiles (full ipset list) cover direct IP connections.
- QUIC and YouTube WS are on by default. The checkboxes disable them if needed; Discord voice UDP is included in the Discord profile.
- Telegram connections go through the local WS proxy: Telegram Desktop/Mobile connects to `127.0.0.1:1443` with the `dd` secret, and Mertviy relays the session over WebSocket (or direct TCP as a fallback) to Telegram data centers. The proxy secret is generated once per install and stored in `settings.json`.
- If a separate `winws2.exe` is already running, stop it before starting Mertviy to avoid driver conflicts.
- The app and included binaries are not digitally signed. Windows SmartScreen or antivirus may warn about packet interception components.

## Updates

At startup Mertviy checks the latest stable release in `angelsky33rus-ai/mertviy`. The check is non-blocking for the UI and network/API errors do not prevent normal use. A newer version is downloaded only after the user accepts the prompt. Mertviy verifies the exact release asset against its `.sha256` sidecar and keeps it as a separate versioned executable under `%LOCALAPPDATA%\Mertviy\updates`. The user must explicitly press **Запустить обновление**; the current executable is never replaced silently. A manual check is available in the header.

## Releases

Push a tag in the form `vX.Y.Z` to run `.github/workflows/release.yml`. The workflow validates the bundled runtime files against the Flowseal 2.0.0 checksum manifest, publishes a self-contained `win-x64` executable, builds a per-machine MSI installer, and attaches both `Mertviy-X.Y.Z-win-x64.exe` and `Mertviy-X.Y.Z-win-x64.msi` with SHA-256 sidecars to the GitHub release. The repo must be public for installed builds to read release metadata without a credential.

For a new app release, bump `VersionPrefix` in `Mertviy.csproj` to the same version before creating the tag. The engine version is tracked separately in `EngineAssets/ENGINE_VERSION.txt`.

## Third-party notices

The runtime payload is Flowseal `2.0.0`; its distribution snapshot and checksum manifest are preserved in `third_party/sources`. The built-in Telegram WS proxy reimplements the protocol of Flowseal tg-ws-proxy (MIT); the upstream source snapshot is included there as well. WinDivert 2.2.2 and Cygwin 3.4.10 source snapshots and license texts are included in `third_party/sources` too. The exact bol-van commit used to build the included `winws2.exe` is not identified, and Mertviy does not claim to have rebuilt that binary. See [`third_party/UPSTREAM.md`](third_party/UPSTREAM.md) and [`EngineAssets/THIRD-PARTY-NOTICES.txt`](EngineAssets/THIRD-PARTY-NOTICES.txt) for details.

The included WinDivert binaries are unchanged (the Flowseal 2.0.0 `WinDivert.dll` differs from the 1.9.9d one and is bundled as-is). Its dual-license text and v2.2.2 source are included in `third_party/sources/WinDivert-2.2.2`. Cygwin 3.4.10 source, LGPL notices, and linking exception are included in `third_party/sources/Cygwin-3.4.10`.