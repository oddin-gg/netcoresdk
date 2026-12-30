#!/usr/bin/env bash
# Tests java-traces.sh against scratch repositories with stub Maven and Java.
set -euo pipefail

script_dir=$(cd "$(dirname "$0")" && pwd)
src_script="$script_dir/java-traces.sh"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

# Keep the test independent of the user's git config and environment.
export GIT_CONFIG_GLOBAL=/dev/null
export GIT_CONFIG_NOSYSTEM=1
export GIT_CONFIG_SYSTEM=/dev/null
export HOME="$tmp/home"
mkdir -p "$HOME"
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES

export TMPDIR="$tmp/tmpdir"
mkdir -p "$TMPDIR"
export MVNW_LOG="$tmp/mvnw.log"
export JAVAC_LOG="$tmp/javac.log"
export JAVA_LOG="$tmp/java.log"

# The script resolves java-tests/trace and java-reference.json beside itself.
root="$tmp/root"
mkdir -p "$root/scripts" "$root/java-tests/trace/expected"
cp "$src_script" "$root/scripts/java-traces.sh"
chmod +x "$root/scripts/java-traces.sh"
script="$root/scripts/java-traces.sh"

export JAVA_HOME="$tmp/javahome"
mkdir -p "$JAVA_HOME/bin"
cat > "$JAVA_HOME/bin/javac" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$JAVAC_LOG"
EOF
cat > "$JAVA_HOME/bin/java" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$JAVA_LOG"
out=""
prev=""
for arg in "$@"; do
  if [ "$prev" = "com.oddin.oddsfeedsdk.internal.recovery.TraceWriter" ]; then
    out=$arg
  fi
  prev=$arg
done
for name in open-and-first-recovery lost-snapshot-complete connection-loss; do
  printf '%s\n' "$name" > "$out/$name.txt"
done
EOF
chmod +x "$JAVA_HOME/bin/javac" "$JAVA_HOME/bin/java"

g() {
  git -c init.defaultBranch=main -c user.name=test -c user.email=test@example.com -c commit.gpgsign=false "$@"
}

write_text() {
  local path=$1
  mkdir -p "$(dirname "$path")"
  cat > "$path"
}

case_no=0
failures=0

pass() {
  case_no=$((case_no + 1))
  echo "ok: $1"
}

fail_case() {
  case_no=$((case_no + 1))
  echo "FAIL: $1"
  failures=$((failures + 1))
}

new_repo() {
  local dir=$1
  mkdir -p "$dir"
  g init -q "$dir"
  write_text "$dir/mvnw" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
{
  echo "ran"
  pwd
  find . -type f | sort
} >> "$MVNW_LOG"
for arg in "$@"; do
  case "$arg" in
    -Dmdep.outputFile=*) printf '%s\n' '/fake/dep.jar' > "${arg#-Dmdep.outputFile=}" ;;
  esac
done
EOF
  chmod +x "$dir/mvnw"
  write_text "$dir/.gitignore" <<'EOF'
odds-feed/target/
EOF
  write_text "$dir/src/App.java" <<'EOF'
class App {}
EOF
  g -C "$dir" add -A
  g -C "$dir" commit -q -m commit
  g -C "$dir" rev-parse HEAD
}

set_reference() {
  printf '{"commit": "%s"}\n' "$1" > "$root/java-reference.json"
}

write_old_traces() {
  for name in open-and-first-recovery lost-snapshot-complete connection-loss; do
    printf 'old %s\n' "$name" > "$root/java-tests/trace/expected/$name.txt"
  done
}

traces_unchanged() {
  for name in open-and-first-recovery lost-snapshot-complete connection-loss; do
    if [[ "$(cat "$root/java-tests/trace/expected/$name.txt")" != "old $name" ]]; then
      return 1
    fi
  done
  return 0
}

traces_written() {
  for name in open-and-first-recovery lost-snapshot-complete connection-loss; do
    if [[ "$(cat "$root/java-tests/trace/expected/$name.txt")" != "$name" ]]; then
      return 1
    fi
  done
  return 0
}

rc=0
out=""

run_traces() {
  rc=0
  out=$(bash "$script" "$1" 2>&1) || rc=$?
}

# ---- a wrong HEAD stops before Maven and leaves the old traces
repo="$tmp/wrong-head"
sha=$(new_repo "$repo")
set_reference "0000000000000000000000000000000000000000"
write_old_traces
rm -f "$MVNW_LOG" "$JAVAC_LOG" "$JAVA_LOG"
run_traces "$repo"
if [[ $rc -ne 1 ]]; then
  fail_case "wrong HEAD (expected exit 1, got $rc: $out)"
elif [[ "$out" != *"is at $sha, expected 0000000000000000000000000000000000000000 from java-reference.json"* ]]; then
  fail_case "wrong HEAD message ($out)"
elif [[ -e "$MVNW_LOG" ]]; then
  fail_case "wrong HEAD: mvnw ran"
elif ! traces_unchanged; then
  fail_case "wrong HEAD: old traces changed"
else
  pass "a wrong HEAD stops before Maven and leaves the old traces"
fi

# ---- a changed tracked file stops before Maven and leaves the old traces
repo="$tmp/changed"
sha=$(new_repo "$repo")
set_reference "$sha"
write_old_traces
rm -f "$MVNW_LOG" "$JAVAC_LOG" "$JAVA_LOG"
printf 'class App { int x; }\n' > "$repo/src/App.java"
run_traces "$repo"
if [[ $rc -ne 1 ]]; then
  fail_case "changed tracked file (expected exit 1, got $rc: $out)"
elif [[ "$out" != *"has changed tracked files"* ]]; then
  fail_case "changed tracked file message ($out)"
elif [[ -e "$MVNW_LOG" ]]; then
  fail_case "changed tracked file: mvnw ran"
elif ! traces_unchanged; then
  fail_case "changed tracked file: old traces changed"
else
  pass "a changed tracked file stops before Maven and leaves the old traces"
fi

# ---- untracked files and an old target of the checkout stay out of the traces
repo="$tmp/untracked"
sha=$(new_repo "$repo")
set_reference "$sha"
write_old_traces
rm -f "$MVNW_LOG" "$JAVAC_LOG" "$JAVA_LOG"
write_text "$repo/src/Untracked.java" <<'EOF'
class Untracked {}
EOF
mkdir -p "$repo/odds-feed/target/classes"
printf 'old class\n' > "$repo/odds-feed/target/classes/Old.class"
# a new time alone, so that a git status that may write would refresh the index
touch -d 2020-01-01 "$repo/src/App.java"
before=$(find "$repo" -type f -exec sha1sum {} + | sort)
run_traces "$repo"
after=$(find "$repo" -type f -exec sha1sum {} + | sort)
if [[ $rc -ne 0 ]]; then
  fail_case "untracked and old target (exit $rc: $out)"
elif [[ ! -e "$MVNW_LOG" || "$(cat "$MVNW_LOG")" != *"ran"* ]]; then
  fail_case "untracked and old target: mvnw did not run"
elif [[ "$(cat "$MVNW_LOG")" == *"Untracked.java"* || "$(cat "$MVNW_LOG")" == *"Old.class"* ]]; then
  fail_case "untracked and old target: mvnw saw them"
elif [[ "$(cat "$JAVAC_LOG")" == *"$repo"* ]]; then
  fail_case "untracked and old target: checkout path on javac class path"
elif [[ "$(cat "$JAVA_LOG")" == *"$repo"* ]]; then
  fail_case "untracked and old target: checkout path on java class path"
elif [[ "$before" != "$after" ]]; then
  fail_case "untracked and old target: the checkout changed"
elif ! traces_written; then
  fail_case "untracked and old target: traces not written"
elif [[ -n "$(ls -A "$TMPDIR")" ]]; then
  fail_case "untracked and old target: TMPDIR not empty"
else
  pass "untracked files and an old target stay out of the traces"
fi

# ---- the same success from a shallow clone
repo="$tmp/shallow-src"
sha=$(new_repo "$repo")
shallow="$tmp/shallow"
g clone -q --depth 1 "file://$repo" "$shallow"
set_reference "$sha"
write_old_traces
rm -f "$MVNW_LOG" "$JAVAC_LOG" "$JAVA_LOG"
write_text "$shallow/src/Untracked.java" <<'EOF'
class Untracked {}
EOF
mkdir -p "$shallow/odds-feed/target/classes"
printf 'old class\n' > "$shallow/odds-feed/target/classes/Old.class"
before=$(find "$shallow" -type f | sort)
run_traces "$shallow"
after=$(find "$shallow" -type f | sort)
if [[ $rc -ne 0 ]]; then
  fail_case "shallow clone (exit $rc: $out)"
elif [[ ! -e "$MVNW_LOG" || "$(cat "$MVNW_LOG")" != *"ran"* ]]; then
  fail_case "shallow clone: mvnw did not run"
elif [[ "$(cat "$MVNW_LOG")" == *"Untracked.java"* || "$(cat "$MVNW_LOG")" == *"Old.class"* ]]; then
  fail_case "shallow clone: mvnw saw them"
elif [[ "$(cat "$JAVAC_LOG")" == *"$shallow"* ]]; then
  fail_case "shallow clone: checkout path on javac class path"
elif [[ "$(cat "$JAVA_LOG")" == *"$shallow"* ]]; then
  fail_case "shallow clone: checkout path on java class path"
elif [[ "$before" != "$after" ]]; then
  fail_case "shallow clone: checkout gained a file"
elif ! traces_written; then
  fail_case "shallow clone: traces not written"
elif [[ -n "$(ls -A "$TMPDIR")" ]]; then
  fail_case "shallow clone: TMPDIR not empty"
else
  pass "the same success from a shallow clone"
fi

if [[ $failures -ne 0 ]]; then
  echo "$failures case(s) failed"
  exit 1
fi
echo "all $case_no cases passed"
