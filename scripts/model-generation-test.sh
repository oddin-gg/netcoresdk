#!/usr/bin/env bash
# Proves the model generation target is incremental and follows the schema files.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
cd "$root"

dotnet_command=${DOTNET:-dotnet}
project=src/Oddin.OddsFeedSdk/Oddin.OddsFeedSdk.csproj
schema_dir=vendor/oddsfeedschema/schema
generated_dir=src/Oddin.OddsFeedSdk/obj/Release/net10.0
messages=$generated_dir/Oddin.OddsFeedSdk.AMQP.Messages.cs
api=$generated_dir/Oddin.OddsFeedSdk.API.Models.cs
generator=tools/Oddin.OddsFeedSdk.ModelGenerator/bin/Release/net10.0/Oddin.OddsFeedSdk.ModelGenerator.dll
generator_obj=tools/Oddin.OddsFeedSdk.ModelGenerator/obj/Release/net10.0/Oddin.OddsFeedSdk.ModelGenerator.dll
changed_schema=$schema_dir/feed/alive.xsd
deleted_schema=$schema_dir/feed/bet_stop.xsd

tmp=$(mktemp -d)
cp "$changed_schema" "$tmp/alive.xsd"
cp "$deleted_schema" "$tmp/bet_stop.xsd"

restore() {
  cp "$tmp/alive.xsd" "$changed_schema"
  cp "$tmp/bet_stop.xsd" "$deleted_schema"
}
cleanup() {
  restore
  rm -rf "$tmp"
}
trap cleanup EXIT

build() {
  local log=$tmp/build.log
  if ! "$dotnet_command" build "$project" --configuration Release --no-restore --nologo > "$log" 2>&1; then
    cat "$log" >&2
    echo "FAIL: build failed" >&2
    exit 1
  fi
}

# The public API check fails while a schema file is missing; the generator still runs.
build_allow_failure() {
  "$dotnet_command" build "$project" --configuration Release --no-restore --nologo > "$tmp/build.log" 2>&1 || true
}

mtime() {
  stat -c '%y' "$1"
}

for file in "$messages" "$api" "$generator" "$generator_obj"; do
  [[ -f "$file" ]] || { echo "FAIL: $file is missing; build the solution first" >&2; exit 1; }
done

build
first_messages=$(mtime "$messages")
first_api=$(mtime "$api")

build
if [[ $(mtime "$messages") != "$first_messages" || $(mtime "$api") != "$first_api" ]]; then
  echo "FAIL: a second build rewrote the generated files" >&2
  exit 1
fi

# A changed generator dll writes the generated files again.
touch "$generator_obj" "$generator"
build
if [[ $(mtime "$messages") == "$first_messages" || $(mtime "$api") == "$first_api" ]]; then
  echo "FAIL: a changed generator dll did not rewrite the generated files" >&2
  exit 1
fi
after_generator_messages=$(mtime "$messages")
after_generator_api=$(mtime "$api")

# A changed schema file writes the generated files again.
printf '\n<!-- model-generation-test -->\n' >> "$changed_schema"
build
if [[ $(mtime "$messages") == "$after_generator_messages" || $(mtime "$api") == "$after_generator_api" ]]; then
  echo "FAIL: a changed schema file did not rewrite the generated files" >&2
  exit 1
fi
restore
build
after_change_messages=$(mtime "$messages")
after_change_api=$(mtime "$api")

# A deleted schema file writes them again and removes its classes.
rm "$deleted_schema"
build_allow_failure
if [[ $(mtime "$messages") == "$after_change_messages" || $(mtime "$api") == "$after_change_api" ]]; then
  echo "FAIL: a deleted schema file did not rewrite the generated files" >&2
  exit 1
fi
if grep -q 'class bet_stop' "$messages"; then
  echo "FAIL: the deleted schema still has its classes" >&2
  exit 1
fi
restore
build
if ! grep -q 'class bet_stop' "$messages"; then
  echo "FAIL: the restored schema did not bring its classes back" >&2
  exit 1
fi
