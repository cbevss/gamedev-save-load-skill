# Save systems skill for Claude Code

A skill for designing, building and repairing game save systems: serialisation, schema versions and migrations, atomic and durable writes, backups and corruption recovery, saving without hitches, cloud conflicts and untrusted save files. It carries a tested .NET core with a power-loss simulator and engine notes for Unity, Unreal, Godot, the web and Bevy.

## What it covers

- Formats, containers, checksums and size and depth limits
- Schema versions and one-step migrations, including leaving `BinaryFormatter`
- Atomic and durable writes per operating system, backups and recovery
- Asynchronous saving without frame hitches
- Cloud saves, conflict detection and Steam Cloud notes
- Cross-platform paths, web storage and console commit models in general terms
- Safe handling of untrusted save data

## Supported engines and platforms

| Target | Status |
|---|---|
| SaveKit .NET core on Windows | Tested |
| Legacy `BinaryFormatter` reader | Tested |
| Power-loss behaviour (simulated) | Tested |
| Linux and macOS file system paths | Documented, not tested |
| Unity 6.3 | Documented, not tested |
| Unreal Engine 5.9 | Documented, not tested |
| Godot 4.8 | Documented, not tested |
| Web (IndexedDB) | Documented, not tested |
| Bevy 0.20, three.js | Conceptual |
| Xbox GDK, other consoles | Needs extra SDK |

## Install

You need [Claude Code](https://code.claude.com/docs/en/setup) and Git. Clone the repository, read the script if you like, then run it. It copies files from your clone and downloads nothing.

Windows PowerShell:

```powershell
git clone https://github.com/cbevss/gamedev-save-load-skill.git
cd gamedev-save-load-skill
.\install.ps1
```

macOS, Linux or Git Bash:

```bash
git clone https://github.com/cbevss/gamedev-save-load-skill.git
cd gamedev-save-load-skill
bash install.sh
```

That installs for every project, into `~/.claude/skills/gamedev-save-load` (on Windows `%USERPROFILE%\.claude\skills\gamedev-save-load`), or under `CLAUDE_CONFIG_DIR` if you set it. To install into one project instead, use `.\install.ps1 -Project C:\path\to\game` or `bash install.sh --project /path/to/game`.

Only `SKILL.md`, `LICENSE`, `references/`, `examples/` and `scripts/` are installed. If your PowerShell execution policy blocks local scripts, leave the policy alone: run `install.sh` from Git Bash, or copy those items into the skill folder yourself.

## Update

```bash
git pull
bash install.sh
```

On Windows run `.\install.ps1` after pulling. The installer records the version and a hash of every file it writes. It stops and lists the differences if you have edited the installed copy, if a newer version is installed, or if the folder came from somewhere else. `--force` (`-Force`) backs the old copy up to `~/.claude/skill-backups/` before replacing it. `--status` (`-Status`) shows the installed version and your local changes. `--dry-run` (`-DryRun`) changes nothing.

## Uninstall

```bash
bash install.sh --uninstall
```

On Windows run `.\install.ps1 -Uninstall`. A copy you have edited is kept unless you add `--force`, and then it is backed up.

## Use

Run it manually with an argument:

```text
/gamedev-save-load review my save code for power-loss safety
```

It also activates on its own when a prompt is about corrupted, lost or incompatible saves, migrations, cloud save conflicts or unsafe deserialisation. Example prompts:

- "Players on Steam Deck report empty save files after the battery dies."
- "Rename PlayerData.gold to coins without breaking old saves."
- "Unity warns about BinaryFormatter; how do we move our saves off it?"
- "AsyncSaveGameToSlot still hitches in our open world."
- "Two machines, and a player lost progress after cloud sync."
- "Our web game loses saves after a few days."

## Examples

See `examples/README.md` for the file list, how to run them and the status of each.

## Testing and validation

[![Validate](https://github.com/cbevss/gamedev-save-load-skill/actions/workflows/validate.yml/badge.svg)](https://github.com/cbevss/gamedev-save-load-skill/actions/workflows/validate.yml)

The workflow runs the static checks, the code checks below, and the installer tests on Linux, macOS and Windows.

| Check | Runs in CI |
| --- | --- |
| savekit unit, crash simulation and fault-injection tests (dotnet) | Yes |

Run them yourself with `python tests/validate.py` (needs PyYAML) and `python tests/run.py`.

### Evaluation results

Each task was answered once by a fresh Claude Sonnet agent with the skill and once without it; a separate Claude Sonnet agent graded both answers against the rubric without knowing which was which. Activation was tested by asking an agent to pick from the descriptions of all 30 skills in this family. These are single runs, made inside a Claude Code session rather than with `claude plugin eval`, and the skill received small corrections afterwards.

- **Activation:** the expected choice on 12 of 12 prompts, when choosing among all 30 skills in this series.
- **Graded tasks:** rubric items met, by an answer written without the skill and one written with it.

| Task | Without | With |
| --- | --- | --- |
| unity-binaryformatter-exit | 4 of 8 | 8 of 8 |
| zero-byte-saves | 8 of 8 | 8 of 8 |
| godot-shared-saves | 6 of 8 | 7 of 8 |
| unreal-checkpoint-hitch-cloud | 6 of 8 | 8 of 8 |

That is one run per task and arm, so small differences are noise. Prompts, rubrics and per-item grades are in [evals/](evals/).

## Known limitations

- Unity, Unreal, Godot and web examples were not run in their engines or browsers.
- The Unix directory sync and Linux and macOS file paths have not been run by the author.
- Power loss is simulated, not measured on hardware.
- Console save APIs under platform-holder access are not covered.
- Steam Cloud conflict prompts and iCloud backup details were not verified.

## Related skills

- `gamedev-replay` (not published yet)
- `gamedev-inventory-crafting` (not published yet)
- `gamedev-steam-publishing` (not published yet)
- `gamedev-modding` (not published yet)
- `gamedev-authoritative-server` (not published yet)

## Contributing

Corrections backed by primary documentation are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md), and [SECURITY.md](SECURITY.md) for private reports.

## License

[MIT](LICENSE). The explanations and code are original. The sources in [references/sources.md](references/sources.md) remain under their owners' terms.
