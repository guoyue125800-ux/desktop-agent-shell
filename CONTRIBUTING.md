# Contributing

Thanks for your interest in Desktop Agent Shell. The project is maintained by
Yuechao Guo; issues and pull requests are welcome.

## Reporting issues

- Describe what you expected, what happened, and your environment (Windows
  version, WebView2 Runtime version, how you built the shell).
- Never paste API keys, personal endpoints, account names, or private chat
  content into an issue. Redact configuration values before sharing logs.

## Submitting changes

1. Fork the repository and create a branch.
2. Keep the shell generic: no hard-coded company endpoints, credentials,
   internal URLs, or organization-specific logic. External services must stay
   user-configured (see `config.example.json`).
3. Connector examples must remain draft-only — nothing may auto-send messages
   on the user's behalf; the user confirms and sends manually.
4. Build with `.\build.ps1` (WebView2 SDK assemblies in `.\lib\`, obtained
   from Microsoft; do not commit the DLLs) and run the native self-test
   before submitting.
5. Explain the change and its motivation in the pull request description.

## Security

- Keys are entered in the app UI and stored DPAPI-encrypted; never commit a
  real `config.json` or any secret.
- If you find a security problem, please open an issue describing the impact
  without including exploit details against third-party services.

## License

Contributions are accepted under the MIT license, matching the project.
