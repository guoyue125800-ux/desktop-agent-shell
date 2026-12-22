# Desktop Agent Shell

A Windows desktop Agent shell built with WinForms + WebView2: a native host
(`Host.cs` and friends) serving a single-page UI (`ui/index.html`), with a
JS <-> native bridge, per-user isolation, local memory/plans, connector status
cards, and bring-your-own model configuration.

This is a generic, sanitized open-source release. It contains no company
endpoints, credentials, or internal data: every external service is configured
by the user.

## Features

- Native Windows shell (WinForms + WebView2) with a rich single-page UI
- JS <-> native bridge with streaming replies
- Bring your own model: fill in your own API key (stored encrypted with
  Windows DPAPI, never in source or logs); DeepSeek-compatible endpoints are
  wired as an example, any OpenAI-compatible base URL can be configured
- Optional local model and local TTS hooks (user-provided scripts)
- Generic connector examples (enterprise IM bot, team chat relay): receive
  messages and draft replies only — never auto-send; the user confirms and
  sends manually
- Per-user data isolation (`UserIsolation.cs`), native self-test
  (`NativeSelfTest.cs`)

## Dependencies

- Windows 10/11, .NET Framework 4.x (csc build, see `build.ps1`)
- Microsoft WebView2 Runtime, plus the WebView2 SDK assemblies
  (`Microsoft.Web.WebView2.Core.dll`, `Microsoft.Web.WebView2.WinForms.dll`)
  placed in `.\lib\` — obtain them from Microsoft's official WebView2 SDK /
  NuGet package; they are not redistributed here
- Optional: an agent runtime such as Hermes Agent (MIT, Nous Research) —
  declared as a dependency, not bundled
- Optional: your own model API key

## Build

```powershell
# 1. Put the two WebView2 SDK dlls into .\lib\
# 2. Build
.\build.ps1
# 3. Run DesktopAgent.exe (ui\index.html must sit next to it)
```

## Configuration

Copy `config.example.json` to `config.json` and fill in your own values:

- `base_url`: your model provider endpoint (empty by default)
- `model`: model name
- `api_key`: leave empty in the file; enter it in the app UI instead, where
  it is DPAPI-encrypted at rest
- `portal_url`: optional web portal the shell can open (placeholder
  `https://example.com` in source; replace with your own)

## Security notes

- No credentials are hard-coded; keys are user-entered and DPAPI-encrypted.
- Connector examples only draft replies; nothing is auto-sent.
- Review any external endpoint you configure before use.

## License

MIT. See `LICENSE`. Third-party dependencies keep their own licenses
(WebView2 SDK: Microsoft; Hermes Agent if used: MIT, Nous Research).

## Screenshots

No screenshots yet. The UI is a single page (`ui/index.html`) served by the
native host; build and run it locally to see the interface. Contributions of
real screenshots are welcome — please make sure they contain no personal
data, endpoints, or keys.

## Roadmap

- [ ] Add real screenshots and a short usage walkthrough
- [ ] Document the JS <-> native bridge message format
- [ ] More connector examples (draft-only, user-confirmed sending)
- [ ] Packaging notes for distributing a built executable

## Contributing

Issues and pull requests are welcome; see [CONTRIBUTING.md](CONTRIBUTING.md).
Release history is tracked in [CHANGELOG.md](CHANGELOG.md).
