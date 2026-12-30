#!/usr/bin/env bash
# Checks that the "not yet there" list only shrinks.
set -euo pipefail

file=tests/Oddin.OddsFeedSdk.CompatibilityTests/Api/not-yet-there.txt

usage() {
  echo "usage: api-not-yet-check.sh <base commit> | --empty" >&2
  exit 2
}

fail_git() {
  echo "error: $1" >&2
  exit 2
}

extract_entries() {
  local source=$1
  local target=$2
  awk '!/^[[:space:]]*#/ && !/^[[:space:]]*$/ { print }' "$source" > "$target"
}

if [[ $# -eq 1 && "$1" == "--empty" ]]; then
  [[ -f "$file" ]] || { echo "error: $file is missing" >&2; exit 2; }
  tmp=$(mktemp -d)
  trap 'rm -rf "$tmp"' EXIT
  extract_entries "$file" "$tmp/entries" || fail_git "cannot read $file"
  count=$(wc -l < "$tmp/entries") || fail_git "cannot count entries"
  count=$((count))
  if [[ $count -gt 0 ]]; then
    echo "$count entries remain in $file"
    exit 1
  fi
  exit 0
fi

[[ $# -eq 1 ]] || usage
base=$1

[[ -f "$file" ]] || { echo "error: $file is missing" >&2; exit 2; }

if [[ "$base" =~ ^0{40}$ ]]; then
  echo "new branch: base is the zero commit; nothing to compare"
  exit 0
fi

git rev-parse --is-shallow-repository >/dev/null 2>&1 || fail_git "git cannot inspect the repository"
git rev-parse --verify --quiet "${base}^{commit}" >/dev/null 2>&1 || fail_git "commit '$base' does not exist in this clone"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

base_listing=$(git ls-tree -r --name-only "$base" -- "$file" 2>"$tmp/ls-tree.err") || fail_git "git cannot read commit '$base': $(<"$tmp/ls-tree.err")"
if [[ -z "$base_listing" ]]; then
  echo "$file does not exist at $base; this is the first change with the file"
  exit 0
fi

git show "${base}:${file}" > "$tmp/base-file" 2>"$tmp/show.err" || fail_git "git cannot read $file at $base: $(<"$tmp/show.err")"

extract_entries "$file" "$tmp/work-raw" || fail_git "cannot read $file"
extract_entries "$tmp/base-file" "$tmp/base-raw" || fail_git "cannot read $file at $base"
LC_ALL=C sort "$tmp/work-raw" > "$tmp/work-sorted" || fail_git "sort failed"
LC_ALL=C sort "$tmp/base-raw" > "$tmp/base-sorted" || fail_git "sort failed"
LC_ALL=C comm -23 "$tmp/work-sorted" "$tmp/base-sorted" > "$tmp/added" || fail_git "comm failed"

if [[ -s "$tmp/added" ]]; then
  cat "$tmp/added"
  exit 1
fi
exit 0
