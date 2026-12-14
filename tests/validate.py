"""Static checks for this repository. Needs Python 3.10+ and PyYAML.

Covers the Agent Skills frontmatter rules, size limits, links, Markdown hygiene, required documents,
source records, evaluation cases, script syntax, workflow hardening and leaked secrets or local paths.
"""
import ast
import datetime
import json
import pathlib
import re
import shutil
import subprocess
import sys
import urllib.parse

import yaml

ROOT = pathlib.Path(__file__).resolve().parent.parent
SPEC_FIELDS = {"name", "description", "license", "compatibility", "metadata", "allowed-tools"}
REQUIRED = """SKILL.md README.md LICENSE CHANGELOG.md CONTRIBUTING.md SECURITY.md .gitignore install.sh install.ps1
references/architecture.md references/implementation.md references/compatibility.md references/performance.md
references/troubleshooting.md references/testing.md references/sources.md evals/evals.json tests/tests.json
.github/workflows/validate.yml""".split()
README_SECTIONS = ["What it covers", "Supported engines and platforms", "Install", "Update", "Uninstall", "Use",
                   "Examples", "Testing and validation", "Known limitations", "Related skills", "Contributing", "License"]
STATUSES = {"Tested", "Documented, not tested", "Conceptual", "Unsupported", "Needs extra SDK"}
TEXT = {".md", ".py", ".sh", ".ps1", ".json", ".yml", ".yaml", ".ts", ".js", ".mjs", ".cs", ".csproj", ".cpp", ".h",
        ".hpp", ".rs", ".toml", ".gd", ".hlsl", ".hlsli", ".glsl", ".wgsl", ".html", ".css", ".txt", ".vdf", ".lock",
        ".frag", ".vert", ".comp", ".gdshader", ".usf", ".ush", ".shader", ".csv", ".svg", ".lua", ".xml", ".cfg", ""}
SECRETS = {
    "private key": r"-----BEGIN [A-Z ]*PRIVATE KEY-----",
    "GitHub token": r"\b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,})",
    "AWS key": r"\bAKIA[0-9A-Z]{16}\b",
    "API key": r"\bsk-[A-Za-z0-9_-]{20,}",
    "Slack token": r"\bxox[abprs]-[A-Za-z0-9-]{10,}",
    "Google key": r"\bAIza[0-9A-Za-z_-]{35}",
    "assigned secret": r"(?i)\b(?:password|passwd|secret|api_?key|token)\b[\"']?\s*[:=]\s*[\"'][A-Za-z0-9+/_=-]{16,}[\"']",
    "local path": r"(?i)\b[a-z]:[\\/]+users[\\/]+(?!public\b|runner)[a-z0-9]|/(?:home|Users)/(?!runner)[a-z0-9]+/",
    "email address": r"\b[\w.+-]+@(?!example\.|users\.noreply)[\w-]+\.(?:com|net|org|io|dev)\b",
}
UNFINISHED = r"\b(?:TODO|FIXME|TBD|XXX|lorem ipsum)\b|\{\{|@@[A-Z]+@@"

errors = []


def fail(path, message):
    errors.append(f"{path}: {message}")


def tracked():
    git = shutil.which("git")
    if git and (ROOT / ".git").exists():
        out = subprocess.run([git, "ls-files", "-co", "--exclude-standard", "-z"], cwd=ROOT, capture_output=True).stdout
        names = sorted({n for n in out.decode("utf-8").split("\0") if n})
        return [ROOT / n for n in names if (ROOT / n).is_file()]
    skip = {".git", "node_modules", "__pycache__", "target", "bin", "obj"}
    return [p for p in sorted(ROOT.rglob("*")) if p.is_file() and not skip & set(p.relative_to(ROOT).parts)]


FILES = tracked()


def rel(path):
    return path.relative_to(ROOT).as_posix()


def read(name):
    return (ROOT / name).read_text(encoding="utf-8")


def outside_fences(text):
    """Yields (line number, line) for prose, and checks fences on the way."""
    fence = None
    for number, line in enumerate(text.splitlines(), 1):
        mark = re.match(r"\s*(`{3,}|~{3,})(.*)", line)
        if mark:
            if fence is None:
                fence = mark.group(1)
                if not mark.group(2).strip():
                    yield number, None
            elif mark.group(1).startswith(fence) and not mark.group(2).strip():
                fence = None
            continue
        if fence is None:
            yield number, line
    if fence is not None:
        yield 0, None


def slug(heading):
    text = re.sub(r"[`*_]|\[([^\]]*)\]\([^)]*\)", lambda m: m.group(1) or "" if m.group(0)[0] == "[" else
                  ("_" if m.group(0) == "_" else ""), heading).strip().lower()
    return re.sub(r"[^\w\- ]", "", text).replace(" ", "-")


def check_skill():
    text = read("SKILL.md")
    match = re.match(r"---\n(.*?)\n---\n(.+)", text, re.S)
    if not match:
        return fail("SKILL.md", "missing frontmatter or body")
    meta, body = yaml.safe_load(match.group(1)), match.group(2)
    unknown = set(meta) - SPEC_FIELDS
    if unknown:
        fail("SKILL.md", f"fields outside the Agent Skills specification: {sorted(unknown)}")
    name, description = meta.get("name", ""), meta.get("description", "")
    if not re.fullmatch(r"[a-z0-9]+(-[a-z0-9]+)*", name) or len(name) > 64:
        fail("SKILL.md", f"invalid name {name!r}")
    if f'NAME="{name}"' not in read("install.sh") or f"$Name = '{name}'" not in read("install.ps1"):
        fail("SKILL.md", "installers use a different skill name")
    if not 1 <= len(description) <= 600:
        fail("SKILL.md", f"description is {len(description)} characters; this project allows 600 (the specification allows 1024)")
    if re.search(r"[<>]", description):
        fail("SKILL.md", "angle brackets in description")
    version = (meta.get("metadata") or {}).get("version")
    if not isinstance(version, str) or not re.fullmatch(r"\d+\.\d+\.\d+", version):
        fail("SKILL.md", "metadata.version must be a quoted semantic version")
    elif f"## [{version}]" not in read("CHANGELOG.md"):
        fail("CHANGELOG.md", f"no entry for {version}")
    if meta.get("license") != "MIT" or "MIT License" not in read("LICENSE"):
        fail("LICENSE", "license field and LICENSE disagree")
    if len(body.splitlines()) > 300 or len(body) > 18000:
        fail("SKILL.md", f"body too long: {len(body.splitlines())} lines, {len(body)} characters")
    for path in FILES:
        if rel(path).startswith("references/") and rel(path) not in body:
            fail("SKILL.md", f"never points to {rel(path)}")


def check_markdown():
    headings = {}
    for path in (p for p in FILES if p.suffix == ".md"):
        names, seen = [], {}
        for _, line in outside_fences(path.read_text(encoding="utf-8")):
            if line and (h := re.match(r"(#{1,6}) (.+)", line)):
                base = slug(h.group(2))
                names.append(base + (f"-{seen[base]}" if base in seen else ""))
                seen[base] = seen.get(base, 0) + 1
        headings[path] = names
    for path in headings:
        name, titles = rel(path), 0
        level = 1 if name.startswith(".github/") else 0
        text = path.read_text(encoding="utf-8")
        if not text.endswith("\n") or text.endswith("\n\n"):
            fail(name, "must end with exactly one newline")
        if path.name == "SKILL.md":
            text = re.sub(r"\A---\n.*?\n---\n", lambda m: "\n" * m.group(0).count("\n"), text, flags=re.S)
        for number, line in outside_fences(text):
            if line is None:
                fail(name, f"line {number}: code fence without a language, or never closed")
                continue
            if line != line.rstrip():
                fail(name, f"line {number}: trailing whitespace")
            if h := re.match(r"(#{1,6}) ", line):
                depth = len(h.group(1))
                titles += depth == 1
                if depth > level + 1:
                    fail(name, f"line {number}: heading skips a level")
                level = depth
            for target in re.findall(r"\]\(([^)\s]+)\)", re.sub(r"`[^`]*`", "", line)):
                if re.match(r"(https?:|mailto:)", target):
                    continue
                file_part, _, anchor = urllib.parse.unquote(target).partition("#")
                resolved = (path.parent / file_part).resolve() if file_part else path
                if not resolved.exists() or ROOT not in (resolved, *resolved.parents):
                    fail(name, f"line {number}: broken link {target}")
                elif anchor and resolved in headings and anchor not in headings[resolved]:
                    fail(name, f"line {number}: no heading for #{anchor}")
        if titles != 1 and ".github" not in name:
            fail(name, f"expected one top-level heading, found {titles}")
    present = re.findall(r"^## (.+)$", read("README.md"), re.M)
    for section in README_SECTIONS:
        if section not in present:
            fail("README.md", f"missing section {section!r}")


def table_rows(text):
    rows = [[c.strip() for c in re.split(r"(?<!\\)\|", l.strip().strip("|"))] for l in text.splitlines() if l.strip().startswith("|")]
    return [r for r in rows if not all(re.fullmatch(r":?-+:?", c) for c in r)]


def check_sources():
    text, count = read("references/sources.md"), 0
    today = datetime.date.today() + datetime.timedelta(days=1)
    for row in table_rows(text):
        if not any("http" in c for c in row):
            continue
        count += 1
        if not re.search(r"https://", " ".join(row)):
            fail("references/sources.md", f"not https: {row[0]}")
        dates = [c for c in row if re.fullmatch(r"\d{4}-\d{2}-\d{2}", c)]
        if len(dates) != 1 or datetime.date.fromisoformat(dates[0]) > today:
            fail("references/sources.md", f"needs one past verification date: {row[0]}")
        if len(row) < 4 or not all(row):
            fail("references/sources.md", f"needs source, version, used for, date: {row[0]}")
    if count < 10:
        fail("references/sources.md", f"only {count} sources recorded")
    rows = [r for r in table_rows(read("references/compatibility.md")) if STATUSES & set(r)]
    if len(rows) < 5:
        fail("references/compatibility.md", "the matrix must use the documented status names")


def check_evals():
    data = json.loads(read("evals/evals.json"))
    positive = [t for t in data["triggers"] if t["should_trigger"]]
    if len(positive) < 4 or len(data["triggers"]) - len(positive) < 4:
        fail("evals/evals.json", "needs at least 4 positive and 4 negative trigger prompts")
    if len(data["tasks"]) < 3:
        fail("evals/evals.json", "needs at least 3 graded tasks")
    for task in data["tasks"]:
        if not task.get("id") or not task.get("prompt") or len(task.get("rubric", [])) < 4:
            fail("evals/evals.json", f"task {task.get('id')} needs a prompt and at least 4 rubric items")


def check_code():
    node, bash = shutil.which("node"), shutil.which("bash")
    for path in FILES:
        name = rel(path)
        if path.suffix == ".py":
            try:
                ast.parse(path.read_text(encoding="utf-8"))
            except SyntaxError as error:
                fail(name, str(error))
        elif path.suffix == ".json" and path.name != "tsconfig.json":
            try:
                json.loads(path.read_text(encoding="utf-8"))
            except ValueError as error:
                fail(name, str(error))
        elif path.suffix in (".js", ".mjs") and node:
            done = subprocess.run([node, "--check", str(path)], capture_output=True, text=True)
            if done.returncode:
                fail(name, done.stderr.strip())
        elif path.suffix == ".sh" and bash:
            done = subprocess.run([bash, "-n"], input=path.read_bytes(), capture_output=True)
            if done.returncode:
                fail(name, done.stderr.decode("utf-8", "replace").strip())


def check_hygiene():
    for path in FILES:
        name = rel(path)
        if path.stat().st_size > 500_000:
            fail(name, "larger than 500 kB")
        if path.suffix not in TEXT:
            if path.suffix not in (".png",):
                fail(name, "unexpected file type")
            continue
        raw = path.read_bytes()
        if not raw.strip():
            fail(name, "empty file")
        text = raw.decode("utf-8")
        if name == "tests/validate.py":
            continue
        for label, pattern in SECRETS.items():
            if found := re.search(pattern, text):
                fail(name, f"possible {label} on line {text[:found.start()].count(chr(10)) + 1}")
        if found := re.search(UNFINISHED, text):
            if not (path.suffix in (".yml", ".ts", ".html", ".js", ".mjs", ".rs", ".cs") and found.group(0) == "{{"):
                fail(name, f"unfinished marker {found.group(0)!r}")


def check_workflows():
    for path in (ROOT / ".github" / "workflows").glob("*.yml"):
        text, name = path.read_text(encoding="utf-8"), rel(path)
        data = yaml.safe_load(text)
        if data.get("permissions") != {"contents": "read"}:
            fail(name, "top-level permissions must be exactly contents: read")
        if "pull_request_target" in text:
            fail(name, "pull_request_target runs untrusted code with elevated permissions")
        for use in re.findall(r"uses: *(\S+)", text):
            if not re.search(r"@[0-9a-f]{40}$", use):
                fail(name, f"action not pinned to a commit: {use}")


def main():
    missing = [f for f in REQUIRED if not (ROOT / f).is_file()]
    for name in missing:
        fail(name, "missing")
    if not missing:
        for check in (check_skill, check_markdown, check_sources, check_evals, check_code, check_hygiene, check_workflows):
            check()
    for error in errors:
        print(error)
    print(f"{len(errors)} problem(s) in {len(FILES)} files")
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
