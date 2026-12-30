#!/usr/bin/env bash
# Tests api-not-yet-check.sh against a scratch repository.
set -euo pipefail

script_dir=$(cd "$(dirname "$0")" && pwd)
check="$script_dir/api-not-yet-check.sh"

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

work="$tmp/work"
g init -q "$work"
cd "$work"
file=tests/Oddin.OddsFeedSdk.CompatibilityTests/Api/not-yet-there.txt
mkdir -p "$(dirname "$file")"

g commit -q --allow-empty -m first
no_file_sha=$(g rev-parse HEAD)

printf '# header\ntype class N.A\ntype class N.B\n' > "$file"
g add "$file"
g commit -q -m file
base_sha=$(g rev-parse HEAD)

printf '# header\ntype class N.B\ntype class N.C\ntype class N.D changed\n' > "$file"
g add "$file"
g commit -q -m change
work_sha=$(g rev-parse HEAD)

shallow="$tmp/shallow"
g clone -q --depth 1 "file://$work" "$shallow"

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
  if [[ -n "$pattern" ]]; then
    if ! [[ "$out" == *"$pattern"* ]]; then
      echo "FAIL: args=$(printf '%q ' "$@")expected message '$pattern' got '$out'"
      failures=$((failures + 1))
      return
    fi
  elif [[ $expected -eq 0 && -n "$out" ]]; then
    echo "FAIL: args=$(printf '%q ' "$@")expected no output, got '$out'"
    failures=$((failures + 1))
    return
  fi
  echo "ok: args=$(printf '%q ' "$@")exit=$rc"
}

# --empty with entries, without entries, and with the file missing.
run_case 1 "3 entries remain" "$work" --empty
printf '# header\n\n# comment\n' > "$file"
run_case 0 "" "$work" --empty
printf '# header\ntype class N.A\n' > "$file"
run_case 1 "1 entries remain" "$work" --empty
rm -f "$file"
run_case 2 "missing" "$work" --empty
run_case 2 "missing" "$work" "$base_sha"

# Base mode: added and changed lines are printed, removed lines are not.
printf '# header\n# comment\ntype class N.B changed\ntype class N.C\n\n' > "$file"
run_case 1 "type class N.C" "$work" "$base_sha"
run_case 1 "type class N.B changed" "$work" "$base_sha"

# Order and comments do not matter.
printf '# other comment\ntype class N.B\ntype class N.A\n' > "$file"
run_case 0 "" "$work" "$base_sha"

# A strict subset of the base entries is allowed.
printf '# header\ntype class N.B\n' > "$file"
run_case 0 "" "$work" "$base_sha"

# No changes against the current commit.
printf '# header\ntype class N.B\ntype class N.C\ntype class N.D changed\n' > "$file"
run_case 0 "" "$work" "$work_sha"

# The file is new at the base.
run_case 0 "does not exist at" "$work" "$no_file_sha"

# A new branch has the zero base.
run_case 0 "zero commit" "$work" 0000000000000000000000000000000000000000

# Errors: unknown commit, a blob instead of a commit, a shallow clone without the base.
run_case 2 "does not exist" "$work" 0000000000000000000000000000000000000001
blob_sha=$(g hash-object -w /dev/null)
run_case 2 "does not exist" "$work" "$blob_sha"
run_case 2 "does not exist" "$shallow" "$base_sha"

# A git error must not end as success.
real_git=$(command -v git)
mkdir "$tmp/bin"
printf '#!/usr/bin/env bash\n[[ "$1" == show ]] && exit 128\nexec %q "$@"\n' "$real_git" > "$tmp/bin/git"
chmod +x "$tmp/bin/git"
PATH="$tmp/bin:$PATH" run_case 2 "cannot read" "$work" "$base_sha"

printf '#!/usr/bin/env bash\n[[ "$1" == ls-tree ]] && exit 128\nexec %q "$@"\n' "$real_git" > "$tmp/bin/git"
chmod +x "$tmp/bin/git"
PATH="$tmp/bin:$PATH" run_case 2 "cannot read commit" "$work" "$base_sha"

printf '#!/usr/bin/env bash\n[[ "$1" == rev-parse ]] && exit 128\nexec %q "$@"\n' "$real_git" > "$tmp/bin/git"
chmod +x "$tmp/bin/git"
PATH="$tmp/bin:$PATH" run_case 2 "cannot inspect" "$work" "$base_sha"

if [[ $failures -ne 0 ]]; then
  echo "$failures case(s) failed"
  exit 1
fi
echo "all cases passed"
