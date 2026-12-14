#!/usr/bin/env bash
# Installs, updates or removes the gamedev-save-load Claude Code skill.
# Copies files from this checkout only. Nothing is downloaded.
set -euo pipefail

NAME="gamedev-save-load"
SOURCE_URL="https://github.com/cbevss/gamedev-save-load-skill"
PAYLOAD=(SKILL.md LICENSE references examples scripts assets)
MARKER=".skill-install"

usage() {
  cat <<USAGE
Usage: bash install.sh [--project DIR] [--uninstall | --status] [--force] [--dry-run]

  (default)        install or update for every project (personal skills directory)
  --project DIR    use DIR/.claude/skills instead
  --status         show the installed version and any local changes
  --uninstall      remove an installation made by this script
  --force          replace or remove a modified, newer or unrecognised copy (it is backed up first)
  --dry-run        print what would happen and change nothing
USAGE
}

action=install force=0 dry=0 project=""
while [ $# -gt 0 ]; do
  case "$1" in
    --project) [ $# -ge 2 ] || { echo "error: --project needs a directory" >&2; exit 2; }; project="$2"; shift ;;
    --uninstall) action=uninstall ;;
    --status) action=status ;;
    --force) force=1 ;;
    --dry-run) dry=1 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "error: unknown option $1" >&2; usage >&2; exit 2 ;;
  esac
  shift
done

src="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
if [ -n "$project" ]; then
  [ -d "$project" ] || { echo "error: no such directory: $project" >&2; exit 2; }
  base="$(cd "$project" && pwd)/.claude"
else
  base="${CLAUDE_CONFIG_DIR:-$HOME/.claude}"
fi
dest="$base/skills/$NAME"

if command -v sha256sum >/dev/null 2>&1; then hash_file() { sha256sum < "$1" | cut -d' ' -f1; }
elif command -v shasum >/dev/null 2>&1; then hash_file() { shasum -a 256 < "$1" | cut -d' ' -f1; }
else echo "error: sha256sum or shasum is required" >&2; exit 1; fi

list_files() { (cd "$1" && find . -type f ! -name "$MARKER" | sed 's|^\./||' | LC_ALL=C sort); }
marker_field() { sed -n "s/^$1=//p" "$dest/$MARKER" | head -n 1; }
new_version="$(sed -n 's/^  version: *"\{0,1\}\([0-9][0-9.]*\)"\{0,1\} *$/\1/p' "$src/SKILL.md" | head -n 1)"
[ -n "$new_version" ] || { echo "error: no metadata.version in $src/SKILL.md" >&2; exit 1; }

# state: absent | link | foreign | managed
state=absent
if [ -L "$dest" ]; then state=link
elif [ -e "$dest" ]; then
  if [ -f "$dest/$MARKER" ] && [ "$(marker_field name)" = "$NAME" ]; then state=managed; else state=foreign; fi
fi

changes=""
if [ "$state" = managed ]; then
  while IFS= read -r f; do
    want="$(awk -v p="$f" 'substr($0, 67) == p && length($0) > 66 { print substr($0, 1, 64); exit }' "$dest/$MARKER")"
    if [ -z "$want" ]; then changes="$changes  added     $f"$'\n'
    elif [ "$want" != "$(hash_file "$dest/$f")" ]; then changes="$changes  modified  $f"$'\n'; fi
  done < <(list_files "$dest")
  while IFS= read -r f; do
    [ -f "$dest/$f" ] || changes="$changes  deleted   $f"$'\n'
  done < <(awk 'length($0) > 66 && substr($0, 65, 2) == "  " { print substr($0, 67) }' "$dest/$MARKER")
fi

older() { # true when version $1 < $2
  [ "$1" != "$2" ] && awk -v a="$1" -v b="$2" 'BEGIN { split(a,x,"."); split(b,y,"."); for (i=1;i<=3;i++) { if (x[i]+0<y[i]+0) exit 0; if (x[i]+0>y[i]+0) exit 1 } exit 1 }'
}
refuse() { echo "refused: $1" >&2; [ -n "$changes" ] && printf '%s' "$changes" >&2; echo "Nothing was changed. Re-run with --force to back it up and continue." >&2; exit 3; }
back_up() {
  local target; target="$base/skill-backups/$NAME/$(date +%Y%m%d-%H%M%S)-$$"
  mkdir -p "$(dirname "$target")"; mv "$dest" "$target"; echo "backed up the previous copy to $target"
}

if [ "$state" = link ]; then echo "refused: $dest is a symbolic link; remove or repoint it yourself." >&2; exit 3; fi

case "$action" in
status)
  case "$state" in
    absent) echo "$NAME is not installed at $dest" ;;
    foreign) echo "$dest exists but was not installed by this script" ;;
    managed) echo "$NAME $(marker_field version) installed at $dest"
      if [ -n "$changes" ]; then echo "local changes:"; printf '%s' "$changes"; else echo "no local changes"; fi ;;
  esac
  echo "this checkout: $new_version" ;;
uninstall)
  if [ "$state" = absent ]; then echo "$NAME is not installed at $dest"; exit 0; fi
  if [ "$force" = 0 ]; then
    [ "$state" = foreign ] && refuse "$dest was not installed by this script."
    [ -n "$changes" ] && refuse "the installed copy has local changes:"
  fi
  if [ "$dry" = 1 ]; then echo "would remove $dest"; exit 0; fi
  if [ "$state" = foreign ] || [ -n "$changes" ]; then back_up; else rm -rf -- "$dest"; fi
  echo "removed $NAME from $base/skills" ;;
install)
  if [ "$force" = 0 ]; then
    [ "$state" = foreign ] && refuse "$dest exists and was not installed by this script."
    [ -n "$changes" ] && refuse "the installed copy has local changes:"
    if [ "$state" = managed ] && older "$new_version" "$(marker_field version)"; then refuse "installed version $(marker_field version) is newer than $new_version."; fi
  fi
  if [ "$dry" = 1 ]; then echo "would install $NAME $new_version to $dest (currently: $state)"; exit 0; fi
  mkdir -p "$base/skills"
  stage="$(mktemp -d "$base/.skill-staging.XXXXXX")"; trap 'rm -rf -- "$stage"' EXIT
  mkdir "$stage/$NAME"
  for item in "${PAYLOAD[@]}"; do [ ! -e "$src/$item" ] || cp -R "$src/$item" "$stage/$NAME/"; done
  # Build output is never part of the skill.
  find "$stage/$NAME" -type d \( -name __pycache__ -o -name node_modules -o -name target -o -name bin -o -name obj \) -prune -exec rm -rf {} +
  { echo "name=$NAME"; echo "version=$new_version"; echo "source=$SOURCE_URL"; } > "$stage/marker"
  while IFS= read -r f; do echo "$(hash_file "$stage/$NAME/$f")  $f" >> "$stage/marker"; done < <(list_files "$stage/$NAME")
  mv "$stage/marker" "$stage/$NAME/$MARKER"
  if [ "$state" = foreign ] || [ -n "$changes" ]; then back_up
  elif [ "$state" = managed ]; then mv "$dest" "$stage/previous"; fi
  if ! mv "$stage/$NAME" "$dest"; then [ -d "$stage/previous" ] && mv "$stage/previous" "$dest"; echo "error: could not write $dest" >&2; exit 1; fi
  echo "installed $NAME $new_version to $dest"
  echo "Invoke it with /$NAME, or describe a matching task and Claude can load it itself." ;;
esac
