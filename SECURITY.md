# Security

## Reporting

Report a vulnerability privately through [GitHub security advisories](https://github.com/cbevss/gamedev-save-load-skill/security/advisories/new). Please don't open a public issue for it. Only the latest release receives fixes.

## What this repository can do on your machine

- `install.sh` and `install.ps1` copy files from your checkout into a Claude Code skills directory. They make no network requests, need no elevated rights and change no settings.
- `SKILL.md` and `references/` are instructions that Claude reads. They request no tool permissions: there is no `allowed-tools` field, so your normal permission prompts still apply.
- Files in `examples/` and `scripts/` run only if you or Claude run them. Read them first, as you would any third-party code.

In scope: installer behaviour that writes outside its target or destroys user files, guidance or example code that would introduce a vulnerability into a game, and instructions that could lead Claude to act against the user.
