# Contributing to AirBridge

Thanks for your interest! Bug reports, ideas and pull requests are welcome.

## Before you start

- For anything bigger than a small fix, please open an issue first so we can agree on the approach.
- Security problems: follow [SECURITY.md](SECURITY.md) instead of opening an issue.
- Be kind; see the [Code of Conduct](CODE_OF_CONDUCT.md).

## Building

See **Build from source** in the [README](README.md). In short:

```
dotnet test --project AirBridge.Tests          # server and security tests
cd AirBridge.Mobile && npm ci && npm test      # phone app tests
```

## Pull requests

- Keep changes focused, and add or update tests for behaviour you change.
- All tests must pass, and there must be no new compiler or analyzer warnings.
- Never weaken a security check to make something work; explain the problem in the PR instead.
- Never commit secrets, certificates, signing keys, personal settings or build output.
- Write clear commit messages that describe what changed and why.

By contributing you agree that your contribution is licensed under the [MIT License](LICENSE).
