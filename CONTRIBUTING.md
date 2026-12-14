# Contributing

Corrections to engine behaviour, API names and version notes are the most useful contributions.

## Before you open a pull request

1. Keep `SKILL.md` to decisions and workflow. Detail belongs in `references/`.
2. Back every engine-specific claim with a primary source, and add or update its row in `references/sources.md` with the version and the date you checked it.
3. Mark code honestly. Only use the status `Tested` in `references/compatibility.md` for code that a check in `tests/tests.json` compiles or runs.
4. Write your own explanations and code. Don't paste documentation, engine source or marketplace assets.
5. Run the checks:

```bash
python -m pip install "pyyaml==6.0.4"
python tests/validate.py
python tests/run.py
python tests/test_install.py
```

`tests/run.py` skips checks whose compiler or runtime is missing and says so. CI runs it with `--strict`.

## Changing when the skill activates

The `description` in `SKILL.md` decides when Claude loads the skill, and every character of it costs context in every session. If you change it, add a prompt to `triggers` in `evals/evals.json` that shows the behaviour you want, and one that shows what must not trigger.

## Versions

Releases follow semantic versioning. Wording fixes are patches, new guidance or examples are minor releases, and a renamed skill, removed reference or changed installer behaviour is a major release. Update `metadata.version` in `SKILL.md` and add a `CHANGELOG.md` entry in the same pull request.
