#!/usr/bin/env bash
# Writes the three recovery traces from a checkout of the Java SDK into
# java-tests/trace/expected. Run by hand, not by CI.
set -euo pipefail

if [ $# -ne 1 ]; then
  echo "usage: $0 <checkout of the Java SDK>" >&2
  exit 1
fi

checkout=$1
repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
reference="$repo_root/java-reference.json"

if [ ! -f "$reference" ]; then
  echo "java-traces: $reference not found" >&2
  exit 1
fi
expected=$(sed -nE 's/.*"commit"[[:space:]]*:[[:space:]]*"([0-9a-f]{40})".*/\1/p' "$reference")
if [ -z "$expected" ]; then
  echo "java-traces: no commit in $reference" >&2
  exit 1
fi

if [ ! -d "$checkout" ]; then
  echo "java-traces: $checkout is not a directory" >&2
  exit 1
fi
if ! git -C "$checkout" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
  echo "java-traces: $checkout is not a git checkout" >&2
  exit 1
fi
top=$(git -C "$checkout" rev-parse --show-toplevel)
if [ "$(cd "$checkout" && pwd -P)" != "$(cd "$top" && pwd -P)" ]; then
  echo "java-traces: $checkout is not the root of a git checkout" >&2
  exit 1
fi
head=$(git -C "$checkout" rev-parse HEAD)
if [ "$head" != "$expected" ]; then
  echo "java-traces: $checkout is at $head, expected $expected from java-reference.json" >&2
  exit 1
fi
if [ -n "$(git --no-optional-locks -C "$checkout" status --porcelain --untracked-files=no)" ]; then
  echo "java-traces: $checkout has changed tracked files" >&2
  exit 1
fi

tmp=$(mktemp -d)
stage=""
cleanup() {
  rm -rf "$tmp"
  if [ -n "$stage" ]; then
    rm -rf "$stage"
  fi
}
trap cleanup EXIT

# Build in a fresh clone: untracked files and an old target of the checkout
# must not get into the traces.
git clone --quiet --no-checkout "$checkout" "$tmp/java"
git -C "$tmp/java" checkout --quiet --detach "$expected"
work="$tmp/java"

run_mvnw() {
  if [ -x "$work/mvnw" ]; then
    (cd "$work" && ./mvnw "$@")
  else
    (cd "$work" && sh ./mvnw "$@")
  fi
}

# One Maven run for both, because only then the class path finds the modules
# that this run compiled. odds-feed is the last module, so the file holds its
# class path.
run_mvnw -B -q -pl odds-feed -am test-compile dependency:build-classpath \
  -DincludeScope=test -Dmdep.outputFile="$tmp/classpath.txt"

if [ ! -s "$tmp/classpath.txt" ]; then
  echo "java-traces: Maven wrote no class path" >&2
  exit 1
fi
classpath="$work/odds-feed/target/classes:$work/odds-feed/target/test-classes:$(cat "$tmp/classpath.txt")"

if [ -n "${JAVA_HOME:-}" ] && [ -x "$JAVA_HOME/bin/javac" ]; then
  javac="$JAVA_HOME/bin/javac"
  java="$JAVA_HOME/bin/java"
else
  javac=javac
  java=java
fi

source="$repo_root/java-tests/trace/src/com/oddin/oddsfeedsdk/internal/recovery/TraceWriter.java"
mkdir -p "$tmp/classes" "$tmp/out"
"$javac" -cp "$classpath" -d "$tmp/classes" "$source"
"$java" -cp "$tmp/classes:$classpath" \
  com.oddin.oddsfeedsdk.internal.recovery.TraceWriter "$tmp/out" "$head"

names=(open-and-first-recovery lost-snapshot-complete connection-loss)
for name in "${names[@]}"; do
  if [ ! -s "$tmp/out/$name.txt" ]; then
    echo "java-traces: TraceWriter did not write $name.txt" >&2
    exit 1
  fi
done

expected_dir="$repo_root/java-tests/trace/expected"
mkdir -p "$expected_dir"
stage=$(mktemp -d "$expected_dir/.java-traces.XXXXXX")
for name in "${names[@]}"; do
  cp "$tmp/out/$name.txt" "$stage/$name.txt"
done
for name in "${names[@]}"; do
  mv -f "$stage/$name.txt" "$expected_dir/$name.txt"
done
rmdir "$stage"
stage=""
