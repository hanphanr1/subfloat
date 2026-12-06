# Security Policy

## Supported versions

Security fixes are maintained for the current `0.1.x` release line and `main`.

| Version | Supported |
|---|---|
| `main` | Yes |
| `0.1.x` | Yes |
| `< 0.1.0` | No |

## Privacy and security design

- **No telemetry or tracking:** SubFloat includes no analytics, no usage telemetry, no accounts, and no automatic crash
  report uploads.
- **No listening sockets and no elevation:** SubFloat runs as a standard per-user Windows application, never requests
  administrator privileges (UAC), and opens zero listening network sockets.
- **Offline by default:** speech recognition (`Whisper.net`) and local neural translation (Opus-MT via CTranslate2
  `int8`) execute locally on your PC. With default settings and installed models, SubFloat makes **zero outbound
  network connections at startup or while captioning**.
- **Encrypted API keys (Windows DPAPI):** if you configure an optional OpenAI-compatible remote endpoint, the API key is
  encrypted with Windows DPAPI (`CurrentUser` scope) in a dedicated secrets file. Keys are never written to
  `settings.json`, logs, crash reports, or echoed back into UI controls.
- **Transcript privacy:** spoken and translated transcript text is excluded from log files and crash reports by default.
  Transcript logging is opt-in only (intended for reproducing bugs) and clearly separated from normal operation. Local
  caption history is stored only on your PC (30-day retention by default) and can be disabled or deleted at any time.
- **Prompt-injection boundary:** when translating through an OpenAI-compatible endpoint, live caption transcripts are
  treated strictly as untrusted delimited data (never instructions), and responses are validated before display.

## What leaves the device and when

SubFloat only initiates outbound network requests in two user-controlled situations:

| Trigger | Destination | Data sent | Controls & verification |
|---|---|---|---|
| **1. Model downloads** *(user-initiated)* | Pinned HTTPS URLs in [`src/SubFloat.Core/Catalog/catalog.json`](src/SubFloat.Core/Catalog/catalog.json) (Whisper GGML releases and the `hanphanr1/subfloat-models` Opus-MT mirror) | Standard HTTPS GET requests only (no audio, no transcripts, no telemetry) | Starts only after you accept model licenses and click Download; HTTPS-only redirects; every file verified against pinned byte size and SHA-256 hash before use |
| **2. Optional OpenAI-compatible translation** *(disabled by default)* | User-supplied `baseUrl` (`/chat/completions`) | Caption text segments, language pair, optional user glossary, and optional Bearer API key header (**audio is never sent**) | Plain `http` is allowed only for loopback or private-network (RFC 1918 / IPv6 ULA) hosts; public hosts require `https`. Every non-loopback host (LAN included) requires explicit one-time user consent and shows a persistent **"Text leaves this device"** indicator in the main window and tray tooltip |
| **Everything else (default offline operation)** | None | Nothing | Zero outbound connections at startup or during live offline captioning |

## Reporting a vulnerability

Please do **not** open a public GitHub issue for security vulnerabilities.

Report security issues privately through GitHub Security Advisories:
<https://github.com/hanphanr1/subfloat/security/advisories/new>

Please include as much of the following as possible:

- The SubFloat version or commit SHA, package type (installer, portable zip, or source build), and Windows version/build.
- A clear description of the vulnerability and its potential impact.
- Step-by-step reproduction instructions or a minimal proof of concept.
- Relevant log excerpts with any API keys, tokens, and private transcripts removed.

What to expect:

- Acknowledgement within **7 days**.
- Initial assessment and remediation plan within **30 days** for confirmed issues.
- Credit in the security advisory and release changelog once a fix is published, unless you prefer to remain anonymous.
