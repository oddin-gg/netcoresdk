#!/usr/bin/env bash
# Tests release-tag-check.sh against a scratch repository with a bare remote.
set -euo pipefail

script_dir=$(cd "$(dirname "$0")" && pwd)
check="$script_dir/release-tag-check.sh"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

# Keep the test independent of the user's git config and environment.
export GIT_CONFIG_GLOBAL=/dev/null
export GIT_CONFIG_NOSYSTEM=1
export GIT_CONFIG_SYSTEM=/dev/null
export HOME="$tmp/home"
mkdir -p "$HOME"
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES

g() {
  git -c init.defaultBranch=main -c user.name=test -c user.email=test@example.com -c commit.gpgsign=false "$@"
}

remote="$tmp/remote.git"
work="$tmp/work"
g init --bare -q "$remote"
g init -q "$work"
cd "$work"
g remote add origin "$remote"

g commit -q --allow-empty -m base
g branch -M main
base_sha=$(g rev-parse HEAD)

g checkout -q -b release/1.1
g commit -q --allow-empty -m release11
rel11_sha=$(g rev-parse HEAD)

g checkout -q -b next main
g commit -q --allow-empty -m next
next_sha=$(g rev-parse HEAD)

g checkout -q -b side main
g commit -q --allow-empty -m side
side_sha=$(g rev-parse HEAD)

# One commit that only main holds, so that a case for main cannot pass through next.
g checkout -q main
g commit -q --allow-empty -m main
main_sha=$(g rev-parse HEAD)
g push -q origin main release/1.1 next side
g fetch -q origin

# A shallow clone of the same remote.
shallow="$tmp/shallow"
g clone -q --depth 1 "file://$remote" "$shallow"

failures=0

# run_case <expected exit> <expected message substring> <repo dir> <script args...>
run_case() {
  local expected=$1 pattern=$2 dir=$3
  shift 3
  local out rc=0
  out=$(cd "$dir" && bash "$check" "$@" 2>&1) || rc=$?
  if [[ $rc -ne $expected ]]; then
    echo "FAIL: args=$(printf '%q ' "$@")expected=$expected got=$rc ($out)"
    failures=$((failures + 1))
    return
  fi
  if [[ $expected -eq 0 ]]; then
    if [[ -n "$out" ]]; then
      echo "FAIL: args=$(printf '%q ' "$@")expected no output, got '$out'"
      failures=$((failures + 1))
      return
    fi
  elif ! [[ "$out" == *"$pattern"* ]]; then
    echo "FAIL: args=$(printf '%q ' "$@")expected message '$pattern' got '$out'"
    failures=$((failures + 1))
    return
  fi
  echo "ok: args=$(printf '%q ' "$@")exit=$rc"
}

# Line 2
run_case 0 "" "$work" 2 v2.0.0-rc.1 "$next_sha"
run_case 0 "" "$work" 2 v2.0.0-rc.1 "$main_sha"
run_case 0 "" "$work" 2 v2.0.0 "$main_sha"
# a commit below the tip of the branch
run_case 0 "" "$work" 2 v2.0.0 "$base_sha"
run_case 1 "refused" "$work" 2 v2.0.0 "$next_sha"
run_case 1 "refused" "$work" 2 v2.0.0-rc.1 "$side_sha"
run_case 1 "refused" "$work" 2 v2.0.0 "$rel11_sha"

# next missing, commit on main
g update-ref -d refs/remotes/origin/next
run_case 0 "" "$work" 2 v2.0.0-rc.1 "$main_sha"
# both branches missing
g update-ref -d refs/remotes/origin/main
run_case 2 "none of the allowed branches" "$work" 2 v2.0.0-rc.1 "$main_sha"
g fetch -q origin

# Line 1.1
run_case 0 "" "$work" 1.1 v1.1.40 "$rel11_sha"
run_case 0 "" "$work" 1.1 v1.1.40-rc.1 "$rel11_sha"
run_case 1 "refused" "$work" 1.1 v1.1.40 "$next_sha"
run_case 1 "refused" "$work" 1.1 v2.0.0 "$rel11_sha"

# release/1.1 missing
g update-ref -d refs/remotes/origin/release/1.1
run_case 2 "none of the allowed branches" "$work" 1.1 v1.1.40 "$rel11_sha"
g fetch -q origin

# merge-base cannot answer when the branch does not point to a commit
blob_sha=$(g hash-object -w /dev/null)
g update-ref refs/remotes/origin/next "$blob_sha"
run_case 2 "merge-base failed" "$work" 2 v2.0.0-rc.1 "$main_sha"
g update-ref -d refs/remotes/origin/next
g fetch -q origin

# show-ref fails for another reason than a missing branch
real_git=$(command -v git)
mkdir "$tmp/bin"
printf '#!/usr/bin/env bash\n[[ "$1" == show-ref ]] && exit 128\nexec %q "$@"\n' "$real_git" > "$tmp/bin/git"
chmod +x "$tmp/bin/git"
PATH="$tmp/bin:$PATH" run_case 2 "cannot check branch" "$work" 2 v2.0.0-rc.1 "$main_sha"

# Tag form, all refused
run_case 1 "refused" "$work" 2 v1.1.40 "$main_sha"
run_case 1 "refused" "$work" 2 v3.0.0 "$main_sha"
run_case 1 "refused" "$work" 2 v2.0 "$main_sha"
run_case 1 "refused" "$work" 2 v2.0.0-dev "$main_sha"
run_case 1 "refused" "$work" 2 v2.0.0-rc "$main_sha"
run_case 1 "refused" "$work" 2 v2.0.0-rc.01 "$main_sha"
run_case 1 "refused" "$work" 2 v02.0.0 "$main_sha"
run_case 1 "refused" "$work" 2 2.0.0 "$main_sha"
run_case 1 "refused" "$work" 2 v2.0.0-rc.1x "$main_sha"
run_case 1 "refused" "$work" 2 xv2.0.0 "$main_sha"
run_case 1 "refused" "$work" 2 $'v2.0.0\nv2.0.0-rc.1' "$main_sha"
run_case 1 "refused" "$work" 2 xv2.0.0-rc.1 "$main_sha"
run_case 1 "refused" "$work" 1.1 v1.1.040 "$rel11_sha"
run_case 1 "refused" "$work" 1.1 xv1.1.40 "$rel11_sha"
run_case 1 "refused" "$work" 1.1 v1.2.0 "$rel11_sha"
run_case 1 "refused" "$work" 1.1 v1x1.40 "$rel11_sha"
run_case 1 "refused" "$work" 1.1 v1.1x40 "$rel11_sha"
run_case 1 "refused" "$work" 1.1 v1.1.40-rc.01 "$rel11_sha"

# Errors
run_case 2 "unknown release line" "$work" 3 v2.0.0 "$main_sha"
run_case 2 "usage" "$work" 2 v2.0.0
run_case 2 "does not exist" "$work" 2 v2.0.0 0000000000000000000000000000000000000000
run_case 2 "shallow" "$shallow" 2 v2.0.0-rc.1 "$next_sha"

if [[ $failures -ne 0 ]]; then
  echo "$failures case(s) failed"
  exit 1
fi
echo "all cases passed"
