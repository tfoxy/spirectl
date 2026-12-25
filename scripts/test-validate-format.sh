#!/usr/bin/env bash
# Run the dotnet-format leg against canned style reports and a throwaway git repo, without invoking dotnet.
set -euo pipefail
tree_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
mkdir -p "$tree_root/.local"
scratch="$(mktemp -d "$tree_root/.local/test-validate-format.XXXXXX")"
completed=false
trap 'rm -rf "$scratch"; if [[ "$completed" != true ]]; then
  echo "validate-format self-test did not complete" >&2; exit 1
fi' EXIT
export TMPDIR="$scratch"
export RIG_EXEC_HELD=fixture
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE
source "$tree_root/scripts/validate.sh"
VALIDATE_JSON=true
repo_root="$scratch/repo"
pass=0

git_fixture() {
  git -C "$repo_root" -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false \
    -c core.hooksPath=/dev/null "$@"
}

set_line() {
  sed -i "${2}s/.*/$3/" "$repo_root/$1"
}

# Existing.cs differs from the merge base on line 3 (committed on the branch) and line 6 (uncommitted), and from
# the tip of main on line 9, which only main changed.
git init -q -b main "$repo_root"
# A user diff setting that widens hunks must not widen the change.
git -C "$repo_root" config diff.interHunkContext 2
mkdir -p "$repo_root/src"
seq -f '// line %g' 10 > "$repo_root/src/Existing.cs"
git_fixture add -A
git_fixture commit -q -m base
git_fixture checkout -q -b feature
set_line src/Existing.cs 3 '\/\/ committed on the branch'
seq -f '// line %g' 4 > "$repo_root/src/Committed.cs"
git_fixture add -A
git_fixture commit -q -m feature
git_fixture checkout -q main
set_line src/Existing.cs 9 '\/\/ changed on main'
git_fixture commit -q -a -m main
git_fixture checkout -q feature
set_line src/Existing.cs 6 '\/\/ uncommitted'
seq -f '// line %g' 4 > "$repo_root/src/Untracked.cs"

# Stand in for dotnet: whitespace is clean; style writes the canned report, if any, and exits with dotnet_status.
dotnet() {
  printf '%s\n' "$3 ${*: -1}" >> "$scratch/calls"
  [[ "$3" == style ]] || return 0
  while [[ "$1" != --report ]]; do shift; done
  if [[ -f "$scratch/report" ]]; then
    sed "s|@ROOT@|$PWD|g" "$scratch/report" > "$2/format-report.json"
  fi
  return "$dotnet_status"
}

# The layout of a real report: one entry per diagnostic, one property per line. Arguments are path:line:id.
report() {
  local spec path line id separator=''
  {
    printf '['
    for spec in "$@"; do
      IFS=: read -r path line id <<<"$spec"
      printf '%s\n  {\n    "DocumentId": {\n      "Id": "0"\n    },\n' "$separator"
      printf '    "FilePath": "@ROOT@/%s",\n    "FileChanges": [\n      {\n' "$path"
      printf '        "LineNumber": %s,\n        "CharNumber": 1,\n' "$line"
      printf '        "DiagnosticId": "%s",\n        "FormatDescription": "info %s: canned"\n      }\n    ]\n  }' "$id" "$id"
      separator=','
    done
    printf '\n]\n'
  } > "$scratch/report"
  dotnet_status=2
}

check() {
  local want_status="$1" want_code="$2" include="$3" status=0 result
  result="$(run_dotnet_format_style_selected dotnet-format "$include" 2>"$scratch/stderr")" || status=$?
  if [[ "$status" != "$want_status" ]] || ! jq -e --arg code "$want_code" '.code == $code' <<<"$result" >/dev/null; then
    echo "check $((pass + 1)) ($include, jq=$with_jq): want $want_status $want_code, got $status $result" >&2
    cat "$scratch/stderr" "$scratch/report" >&2 || true
    exit 1
  fi
  pass=$((pass + 1))
}

changed=selected_style_formatting_changed
unreadable=selected_style_validation_failed

# The second round hides jq from the leg, to cover its awk fallback.
command() {
  [[ "$with_jq" == false && "$*" == "-v jq" ]] && return 1
  builtin command "$@"
}

for with_jq in true false; do
  git_fixture checkout -q feature

  report src/Existing.cs:6:IDE0301
  check 1 "$changed" src/Existing.cs
  grep -qx 'style diagnostic on a changed line: src/Existing.cs:6 IDE0301' "$scratch/stderr"
  report src/Existing.cs:3:IDE0301
  check 1 "$changed" src/Existing.cs
  report src/Existing.cs:5:IDE0301 src/Existing.cs:7:IDE0301 src/Existing.cs:9:IDE0301
  check 0 ok src/Existing.cs
  report src/Existing.cs:6:IDE0130
  check 0 ok src/Existing.cs
  report src/Existing.cs:5:IDE0301 src/Existing.cs:6:IDE0301
  check 1 "$changed" src/Existing.cs

  # A file dropped from the index but still on disk keeps its changed lines.
  git_fixture rm -q --cached src/Existing.cs
  report src/Existing.cs:6:IDE0301
  check 1 "$changed" src/Existing.cs
  report src/Existing.cs:5:IDE0301
  check 0 ok src/Existing.cs
  git_fixture reset -q -- src/Existing.cs

  # Under autocrlf git converts the base to CRLF, while this file is LF on disk.
  git_fixture config core.autocrlf true
  report src/Existing.cs:5:IDE0301
  check 0 ok src/Existing.cs
  report src/Existing.cs:6:IDE0301
  check 1 "$changed" src/Existing.cs
  git_fixture config --unset core.autocrlf

  # A comparison that fails cannot show that the line is untouched.
  diff() { return 2; }
  report src/Existing.cs:6:IDE0301
  check 1 "$changed" src/Existing.cs
  unset -f diff

  report src/Untracked.cs:2:IDE0301
  check 1 "$changed" src/Untracked.cs
  report src/Committed.cs:2:IDE0301
  check 1 "$changed" src/Committed.cs
  report src/Untracked.cs:1:IDE0130
  check 0 ok src/Untracked.cs

  # Without the slash dotnet format matches nothing in a directory, and the leg passes unchecked.
  : > "$scratch/calls"
  report src/Existing.cs:5:IDE0301
  check 0 ok src
  [[ "$(cat "$scratch/calls")" == $'whitespace src/\nstyle src/' ]] || { cat "$scratch/calls" >&2; exit 1; }
  report src/Existing.cs:6:IDE0301
  check 1 "$changed" src
  report src/Existing.cs:5:IDE0301 src/Untracked.cs:2:IDE0301
  check 1 "$changed" src

  dotnet_status=2
  printf '[\n  {\n    "FilePath": "@ROOT@/src/Existing.cs",\n' > "$scratch/report"
  check 2 "$unreadable" src/Existing.cs
  : > "$scratch/report"
  check 2 "$unreadable" src/Existing.cs
  # Cut off after an inner array, so the text still starts with [ and ends with ].
  report src/Existing.cs:5:IDE0301
  sed -i '/^    \]$/q' "$scratch/report"
  check 2 "$unreadable" src/Existing.cs
  # A diagnostic that names no file cannot be dropped as if it were clean.
  report src/Existing.cs:6:IDE0301
  sed -i '/"FilePath"/d' "$scratch/report"
  check 2 "$unreadable" src/Existing.cs
  report src/Existing.cs:6:IDE0301
  sed -i 's/"FilePath": ".*"/"FilePath": ""/' "$scratch/report"
  check 2 "$unreadable" src/Existing.cs
  # An entry without any diagnostic list is not a report entry.
  printf '[{}]\n' > "$scratch/report"
  check 2 "$unreadable" src/Existing.cs
  rm "$scratch/report"
  dotnet_status=1
  check 1 "$unreadable" src/Existing.cs
  dotnet_status=0
  check 0 ok src/Existing.cs

  # On main the change is measured from HEAD, so only uncommitted lines count.
  git_fixture stash push -q
  git_fixture checkout -q main
  report src/Existing.cs:9:IDE0301
  check 0 ok src/Existing.cs
  set_line src/Existing.cs 2 '\/\/ uncommitted on main'
  report src/Existing.cs:2:IDE0301
  check 1 "$changed" src/Existing.cs
  git_fixture checkout -q -- src/Existing.cs
  git_fixture checkout -q feature
  git_fixture stash pop -q
done

completed=true
echo "validate-format self-test: $pass checks passed, 0 failures"
