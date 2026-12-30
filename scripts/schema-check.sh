#!/usr/bin/env bash
# Checks the vendored schema against the pinned commit, or against the schema's main.
set -euo pipefail

source_file=vendor/oddsfeedschema/SOURCE
vendored=vendor/oddsfeedschema

usage() {
  echo "usage: schema-check.sh | schema-check.sh --latest" >&2
  exit 2
}

fail_git() {
  echo "error: $1" >&2
  exit 2
}

[[ $# -le 1 ]] || usage
mode=fetch
if [[ $# -eq 1 ]]; then
  [[ "$1" == "--latest" ]] || usage
  mode=latest
fi

[[ -f "$source_file" ]] || fail_git "$source_file is missing"
repository=$(awk '$1 == "repository" { print $2; exit }' "$source_file") || fail_git "cannot read $source_file"
commit=$(awk '$1 == "commit" { print $2; exit }' "$source_file") || fail_git "cannot read $source_file"
[[ -n "$repository" ]] || fail_git "$source_file names no repository"
[[ "$commit" =~ ^[0-9a-fA-F]{40}$ ]] || fail_git "$source_file names no full 40-character commit: '$commit'"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

git init -q "$tmp/schema" || fail_git "git init failed"

if [[ "$mode" == "latest" ]]; then
  git -C "$tmp/schema" fetch -q --no-tags "$repository" "+refs/heads/main:refs/remotes/origin/main" \
    > /dev/null 2>"$tmp/fetch.err" \
    || fail_git "cannot fetch main from $repository: $(<"$tmp/fetch.err")"
  main=refs/remotes/origin/main
  if ! git -C "$tmp/schema" cat-file -e "${commit}^{commit}" 2>/dev/null; then
    echo "pinned commit $commit is not on main"
    exit 1
  fi
  status=0
  git -C "$tmp/schema" merge-base --is-ancestor "$commit" "$main" 2>"$tmp/merge.err" || status=$?
  if [[ $status -eq 1 ]]; then
    echo "pinned commit $commit is not on main"
    exit 1
  fi
  [[ $status -eq 0 ]] || fail_git "git cannot check ancestry: $(<"$tmp/merge.err")"
  git -C "$tmp/schema" log --format='%H %s' "$commit..$main" -- schema test/fixtures \
    > "$tmp/ahead" 2>"$tmp/log.err" \
    || fail_git "git cannot list commits after $commit: $(<"$tmp/log.err")"
  if [[ -s "$tmp/ahead" ]]; then
    echo "main has commits after $commit that change schema/ or test/fixtures/:"
    cat "$tmp/ahead"
    exit 1
  fi
  exit 0
fi

git -C "$tmp/schema" fetch -q --depth 1 "$repository" "$commit" \
  > /dev/null 2>"$tmp/fetch.err" \
  || fail_git "cannot fetch $commit from $repository: $(<"$tmp/fetch.err")"
git -C "$tmp/schema" rev-parse --verify --quiet 'FETCH_HEAD^{commit}' > /dev/null 2>&1 \
  || fail_git "fetched $commit is not a commit"

git -C "$tmp/schema" ls-tree -r --name-only FETCH_HEAD -- schema test/fixtures \
  > "$tmp/upstream-raw" 2>"$tmp/ls.err" \
  || fail_git "git cannot list files at $commit: $(<"$tmp/ls.err")"
LC_ALL=C sort "$tmp/upstream-raw" > "$tmp/upstream" || fail_git "sort failed"

[[ -d "$vendored/schema" && -d "$vendored/test/fixtures" ]] \
  || fail_git "$vendored has no schema/ or test/fixtures/"

(cd "$vendored" && find schema test/fixtures ! -type d) > "$tmp/vendored-raw" \
  || fail_git "cannot list $vendored"
LC_ALL=C sort "$tmp/vendored-raw" > "$tmp/vendored" || fail_git "sort failed"

LC_ALL=C comm -23 "$tmp/upstream" "$tmp/vendored" > "$tmp/missing" || fail_git "comm failed"
LC_ALL=C comm -13 "$tmp/upstream" "$tmp/vendored" > "$tmp/extra" || fail_git "comm failed"
LC_ALL=C comm -12 "$tmp/upstream" "$tmp/vendored" > "$tmp/common" || fail_git "comm failed"

: > "$tmp/changed"
while IFS= read -r path; do
  [[ -n "$path" ]] || continue
  git -C "$tmp/schema" show "FETCH_HEAD:$path" > "$tmp/one" 2>"$tmp/show.err" \
    || fail_git "git cannot read $path: $(<"$tmp/show.err")"
  if ! cmp -s "$tmp/one" "$vendored/$path"; then
    printf '%s\n' "$path" >> "$tmp/changed"
  fi
done < "$tmp/common"

failed=0
while IFS= read -r path; do
  [[ -n "$path" ]] || continue
  echo "missing: $path"
  failed=1
done < "$tmp/missing"
while IFS= read -r path; do
  [[ -n "$path" ]] || continue
  echo "extra: $path"
  failed=1
done < "$tmp/extra"
while IFS= read -r path; do
  [[ -n "$path" ]] || continue
  echo "changed: $path"
  failed=1
done < "$tmp/changed"

exit "$failed"
