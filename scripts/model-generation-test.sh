#!/usr/bin/env bash
# Proves on a copy of the tree that a clean build generates the model classes, that an unchanged
# schema does not generate them again, and that a changed input does.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
cd "$root"

dotnet_command=${DOTNET:-dotnet}
schema_dir=vendor/oddsfeedschema/schema
generated_dir=src/Oddin.OddsFeedSdk/obj/Release/net10.0
messages=$generated_dir/Oddin.OddsFeedSdk.AMQP.Messages.cs
api=$generated_dir/Oddin.OddsFeedSdk.API.Models.cs
changed_schema=$schema_dir/feed/alive.xsd
deleted_schema=$schema_dir/feed/bet_stop.xsd
generator=tools/Oddin.OddsFeedSdk.ModelGenerator/Program.cs

# A copy, so the build that is packed stays as it is. Below the root, where a container sees it too.
mkdir -p artifacts
copy=$(mktemp -d "$root/artifacts/model-generation-test.XXXXXX")
trap 'rm -rf "$copy"' EXIT
git ls-files -z --cached --others --exclude-standard | tar -c --null -T - | tar -x -C "$copy"
cd "$copy"

fail() {
  echo "FAIL: $1" >&2
  exit 1
}

build() {
  "$dotnet_command" build src/Oddin.OddsFeedSdk/Oddin.OddsFeedSdk.csproj --configuration Release --nologo \
    > build.log 2>&1
}

must_build() {
  if ! build; then
    cat build.log >&2
    fail "$1: the build failed"
  fi
}

times() {
  stat -c '%n %y' "$messages" "$api"
}

# expect_generated <what happened>, expect_untouched <what happened>
expect_generated() {
  local file
  for file in "$messages" "$api"; do
    [[ $(stat -c '%n %y' "$file") != "$(grep -F "$file " <<< "$before")" ]] || fail "$1: $file was not generated again"
  done
  before=$(times)
}
expect_untouched() {
  [[ $(times) == "$before" ]] || fail "$1: the model classes were generated again"
}

[[ ! -e $messages && ! -e $api ]] || fail "the copy already has generated files"
must_build "a clean tree"
before=$(times)

must_build "nothing changed"
expect_untouched "nothing changed"

touch "$changed_schema"
must_build "a schema file with a new time"
expect_untouched "a schema file with a new time"

# git archive gives the files the time of the commit, so a refreshed schema can be older than the build.
printf '\n<!-- changed -->\n' >> "$changed_schema"
touch -d '2001-01-01' "$changed_schema"
must_build "a changed schema file with an old time"
expect_generated "a changed schema file with an old time"

sed -i 's/#pragma warning disable CS8981/&, CS8982/' "$generator"
must_build "a changed generator"
expect_generated "a changed generator"
grep -q 'CS8982' "$messages" || fail "a changed generator: its output is not there"

# The public API check fails while the class is missing; the generator still runs.
mv "$deleted_schema" deleted.xsd
! build || fail "a deleted schema file: the public API check let the build pass"
grep -q 'RS0017' build.log || { cat build.log >&2; fail "a deleted schema file: the build failed for another reason"; }
expect_generated "a deleted schema file"
! grep -q 'class bet_stop' "$messages" || fail "a deleted schema file: its class is still there"

mv deleted.xsd "$deleted_schema"
must_build "a restored schema file"
expect_generated "a restored schema file"
grep -q 'class bet_stop' "$messages" || fail "a restored schema file: its class is not there"

echo "ok: the model is generated on a clean build and only when an input changed"
