# Contributing to PurrDiction

## Setup

1. Fork the repo and clone **your fork**.
2. Branch off `dev`. PRs always target `dev`.
3. Open the cloned folder in Unity (it's a Unity project, use the version in `ProjectSettings/ProjectVersion.txt`). The package itself is `Assets/PurrDiction`, everything else is tests and samples.

The PurrDiction code is already in this project, so **don't install PurrDiction from the Addon Library or Package Manager here**. PurrNet comes in as a package pinned in `Packages/manifest.json`; leave it as is unless your change needs a newer PurrNet.

To try your changes in your own game instead, remove any existing PurrDiction copy there and point its `Packages/manifest.json` at your clone:

```json
"dev.purrnet.purrdiction": "file:C:/path/to/PurrDiction/Assets/PurrDiction"
```

IDE showing errors Unity doesn't? **Preferences > External Tools**, tick **Registry packages** and **Git packages**, then **Regenerate project files**.

## Commit messages

Releases are automatic: every `fix:` or `feat:` that lands on `dev` publishes a beta, and the commit subject goes straight into the public changelog. Use [Conventional Commits](https://www.conventionalcommits.org/) and write the subject for users:

| Type | Releases |
| --- | --- |
| `fix:` / `perf:` | patch |
| `feat:` | minor |
| `refactor:`, `docs:`, `test:`, `chore:`, `ci:` | nothing |

```
fix: respect tick distance when extrapolating input on the server
```

- `refactor:` doesn't release. If users can notice the change, it's a `fix:` or `feat:`.
- Don't use `BREAKING CHANGE` (major bump) without asking first.
- Your PR title should follow the same format.
- Don't touch `CHANGELOG.md` or the package version, CI does that.

## Testing

Tests don't run automatically on PRs, so please run them locally:

- **Unit tests:** Test Runner (**Window > General > Test Runner**), both EditMode and PlayMode.
- **Prediction tests:** open `Assets/PredictionTests/Bootstrap.unity` in the editor and in a ParrelSync or Multiplayer Play Mode clone, press Play in the main editor first. See [its README](Assets/PredictionTests/README.md) for standalone runs. Try both host and server.

## Before opening a PR

- Keep it to one fix or feature.
- Only commit `.meta` files for files you added, not ones Unity rewrote.
- Say what you tested in the PR description.

Questions? Ask on [Discord](https://discord.gg/HnNKdkq9ta).
