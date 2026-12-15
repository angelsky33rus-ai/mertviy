# Third-party provenance

This file records the known origin of the runtime payload currently embedded
in `EngineAssets` and of the protocol design behind the built-in Telegram
proxy. Upstream source snapshots are under `sources/`. Mertviy does not claim
to have rebuilt the bundled binaries.

| Component | Local files | Known upstream | Version / revision | License information |
| --- | --- | --- | --- | --- |
| Flowseal zapret-discord-youtube runtime (zapret2) | `EngineAssets/winws2.exe` and profile payloads | https://github.com/Flowseal/zapret-discord-youtube | Release `2.0.0`; hash list `sources/Flowseal-2.0.0-SHA256SUMS.txt` matches the files copied to `EngineAssets`. The exact bol-van commit used to build `winws2.exe` is not identified. The previous `1.9.9d` snapshot remains under `sources/Flowseal-1.9.9d` for history. | MIT; notice in `EngineAssets/LICENSE.txt`; distribution snapshot and hash list included |
| Flowseal tg-ws-proxy (protocol design) | Protocol reimplemented in `TelegramProxy.cs`; no upstream code copied | https://github.com/Flowseal/tg-ws-proxy | Current upstream `main` at the time of the 0.2.0 release; full source snapshot under `sources/tg-ws-proxy`. | MIT; license in `sources/tg-ws-proxy/LICENSE` |
| WinDivert | `EngineAssets/WinDivert.dll`, `EngineAssets/WinDivert64.sys` | https://github.com/basil00/WinDivert | Binary metadata reports `2.2`; source tag `v2.2.2`, commit `1789526ecfb9ff5397c94f9f54c1a3dc2fb60440`, is included as the corresponding upstream source snapshot. The `WinDivert.dll` shipped with Flowseal 2.0.0 differs from the 1.9.9d one and is bundled unchanged. | Dual licensed LGPL-3.0 or GPL-2.0; full text and source in `sources/WinDivert-2.2.2` |
| Cygwin runtime | `EngineAssets/cygwin1.dll` | https://github.com/cygwin/cygwin | Binary metadata `3.4.10`; source tag `cygwin-3.4.10`, commit `89a1e4a573d40b233011402f42630b970ff71291`, is included. | LGPL-3.0-or-later with Cygwin linking exception; source and license texts in `sources/Cygwin-3.4.10` |

## Flowseal 2.0.0 engine

The `EngineAssets` payload is an unmodified copy of the Flowseal 2.0.0
distribution (`bin`, `lua`, and `lists` directories), with one documented
exception: `ipset-all.txt` is built from the upstream `ipset-all.txt.backup`
plus three Telegram data center ranges (`91.108.0.0/16`, `149.154.160.0/20`,
`91.105.192.0/24`) used by Mertviy's IP-based catch-all profiles. All other
files are byte-identical to the upstream release and are checksum-verified
against `sources/Flowseal-2.0.0-SHA256SUMS.txt` during the release workflow.

The packet-engine executable is checksum-verified as part of Flowseal 2.0.0,
but its exact bol-van build commit is not established. This is a provenance
limitation, not a claim that the binary was rebuilt from those sources.

## Telegram WS proxy

`TelegramProxy.cs` is an original C# implementation of the MTProto WebSocket
proxy protocol described by Flowseal tg-ws-proxy: the obfuscated2 handshake
parse (dd secret), relay-init generation, the four AES-256-CTR streams, the
WebSocket relay to `kws*.web.telegram.org` over a data center IP, and the
direct-TCP fallback. No upstream Python code is copied or bundled; the upstream
source snapshot is included for reference and license attribution.