#!/usr/bin/env bash
# Decides whether a release tag may publish, based on the release line it belongs to.
set -euo pipefail

usage() {
  echo "usage: release-tag-check.sh <line> <tag> <commit>" >&2
  exit 2
}

fail_git() {
  echo "error: $1" >&2
  exit 2
}

[[ $# -eq 3 ]] || usage

line=$1
tag=$2
commit=$3

case "$line" in
  1.1|2) ;;
  *)
    echo "error: unknown release line '$line' (expected 1.1 or 2)" >&2
    exit 2
    ;;
esac

num='(0|[1-9][0-9]*)'

if [[ "$line" == "1.1" ]]; then
  allowed_tag='v1.1.N or v1.1.N-rc.M'
  allowed_branches=(refs/remotes/origin/release/1.1)
  valid_tag=0
  if [[ "$tag" =~ ^v1\.1\.${num}(-rc\.${num})?$ ]]; then
    valid_tag=1
  fi
else
  allowed_tag='v2.X.Y-rc.N or v2.X.Y'
  valid_tag=0
  if [[ "$tag" =~ ^v2\.${num}\.${num}-rc\.${num}$ ]]; then
    valid_tag=1
    allowed_branches=(refs/remotes/origin/next refs/remotes/origin/main)
  elif [[ "$tag" =~ ^v2\.${num}\.${num}$ ]]; then
    valid_tag=1
    # A final 2.x release is only allowed from main.
    allowed_branches=(refs/remotes/origin/main)
  fi
fi

if [[ $valid_tag -ne 1 ]]; then
  echo "refused: tag '$tag' is not valid for line $line; allowed: $allowed_tag" >&2
  exit 1
fi

shallow=$(git rev-parse --is-shallow-repository 2>/dev/null) || fail_git "git cannot inspect the repository"
if [[ "$shallow" == "true" ]]; then
  fail_git "shallow clone cannot prove which branch holds commit '$commit'"
fi

git rev-parse --verify --quiet "${commit}^{commit}" >/dev/null 2>&1 || fail_git "commit '$commit' does not exist"

existing=()
for branch in "${allowed_branches[@]}"; do
  rc=0
  git show-ref --verify --quiet "$branch" || rc=$?
  if [[ $rc -eq 0 ]]; then
    existing+=("$branch")
  elif [[ $rc -ne 1 ]]; then
    fail_git "git cannot check branch '$branch'"
  fi
done

if [[ ${#existing[@]} -eq 0 ]]; then
  fail_git "none of the allowed branches exists: ${allowed_branches[*]}"
fi

for branch in "${existing[@]}"; do
  rc=0
  git merge-base --is-ancestor "$commit" "$branch" || rc=$?
  if [[ $rc -eq 0 ]]; then
    exit 0
  elif [[ $rc -ne 1 ]]; then
    fail_git "git merge-base failed for commit '$commit' and branch '$branch'"
  fi
done

echo "refused: commit '$commit' for tag '$tag' is not on an allowed branch; allowed: ${existing[*]}" >&2
exit 1
