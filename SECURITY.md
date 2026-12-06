# Security Policy

## Supported versions

SubFloat has not published a release yet. Until `v0.1.0` ships, security fixes land on `main`.

| Version | Supported |
|---|---|
| `main` | Yes |
| `v0.1.x` (once released) | Yes |
| Anything older | No |

## Privacy and security design

- **Offline by default:** speech recognition and local translation run on the device. SubFloat makes no network calls
  at startup; the network is used only to download models or to reach a remote translation endpoint you configure.
- **Verified downloads:** every model file has a pinned URL, size and SHA-256 hash in
  [`catalog.json`](src/SubFloat.Core/Catalog/catalog.json), and files that do not match are rejected.
- **Secret storage:** the remote endpoint API key is encrypted with Windows DPAPI for the current user. It is never
  written to `settings.json`, logs or crash reports.
- **Log and crash redaction:** transcript text is excluded from log files and crash reports unless the user explicitly
  enables transcript logging for a bug report. There is no telemetry and no automatic crash upload.
- **Remote endpoint consent:** the optional OpenAI-compatible translation endpoint is off by default. Sending text to
  a non-loopback host requires explicit one-time consent, and an active-remote indicator is shown while it is in use.

## Reporting a vulnerability

Please do **not** open a public issue for security problems.

Report privately through GitHub Security Advisories:
<https://github.com/hanphanr1/subfloat/security/advisories/new>

Include as much of the following as you can:

- The SubFloat version or commit, build type (installer, portable zip or source build) and Windows version.
- A description of the issue and its impact.
- Step-by-step reproduction instructions or a minimal proof of concept.
- Any relevant log excerpts, with API keys, tokens and private transcripts removed.

What to expect:

- An acknowledgement within 7 days.
- An initial assessment, and a fix plan if the report is confirmed, within 30 days.
- Credit in the advisory and changelog once a fix is released, unless you prefer to stay anonymous.
