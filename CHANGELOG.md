# Changelog

All notable changes to this project are documented here. Dates are release
dates (Asia/Shanghai).

## [Unreleased]

### Added

- 2026-12-22: Maintainer documentation — README gained screenshots note,
  roadmap, and contributing pointers; added `CONTRIBUTING.md` and this
  changelog.

## [0.1.0] - 2026-12-18

### Added

- Initial open-source release: Windows desktop Agent shell (WinForms +
  WebView2) with a single-page UI, JS <-> native bridge with streaming
  replies, per-user data isolation, local memory/plans, and connector status
  cards.
- Bring-your-own model configuration: user-entered API key stored
  DPAPI-encrypted; OpenAI-compatible base URLs supported, DeepSeek-compatible
  endpoints wired as an example.
- Generic connector examples (enterprise IM bot, team chat relay) that only
  draft replies — never auto-send.
- Sanitized release: no company endpoints, credentials, or internal data;
  every external service is configured by the user.
- MIT license.
