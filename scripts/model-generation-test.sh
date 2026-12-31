#!/usr/bin/env bash
# Proves on a copy of the tree that a clean build generates the model classes, that an unchanged
# schema does not generate them again, that a changed schema, generator or generator library does,
# and that no generator file lands in the output of a build with Platform, --artifacts-path or -o.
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
  local project=src/Oddin.OddsFeedSdk/Oddin.OddsFeedSdk.csproj
  if [[ $# -gt 0 && $1 == *.csproj ]]; then
    project=$1
    shift
  fi
  "$dotnet_command" build "$project" --configuration Release --nologo "$@" \
    > build.log 2>&1
}

must_build() {
  local what=$1
  shift
  if ! build "$@"; then
    cat build.log >&2
    fail "$what: the build failed"
  fi
}

# no_generator_files <output directory> <what happened>
no_generator_files() {
  [[ -f "$1/Oddin.OddsFeedSdk.dll" ]] || fail "$2: $1 has no Oddin.OddsFeedSdk.dll"
  local found
  found=$(find "$1" \( -name 'Oddin.OddsFeedSdk.ModelGenerator*' -o -name 'XmlSchemaClassGenerator*' \))
  [[ -z "$found" ]] || fail "$2: generator files in $1: $found"
}

clean() {
  rm -rf src/Oddin.OddsFeedSdk/bin src/Oddin.OddsFeedSdk/obj \
    tools/Oddin.OddsFeedSdk.ModelGenerator/bin tools/Oddin.OddsFeedSdk.ModelGenerator/obj \
    tests/Oddin.OddsFeedSdk.TimingTests/bin tests/Oddin.OddsFeedSdk.TimingTests/obj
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
no_generator_files src/Oddin.OddsFeedSdk/bin/Release/net10.0 "a clean tree"
before=$(times)

must_build "nothing changed"
expect_untouched "nothing changed"

touch "$changed_schema"
must_build "a schema file with a new time"
expect_untouched "a schema file with a new time"

# A schema file can be older than the build, for example one unpacked from an archive.
printf '\n<!-- changed -->\n' >> "$changed_schema"
touch -d '2001-01-01' "$changed_schema"
must_build "a changed schema file with an old time"
expect_generated "a changed schema file with an old time"

sed -i 's/#pragma warning disable CS8981/&, CS8982/' "$generator"
must_build "a changed generator"
expect_generated "a changed generator"
grep -q 'CS8982' "$messages" || fail "a changed generator: its output is not there"

# Same size and time, so the generator's build does not restore the library.
library=tools/Oddin.OddsFeedSdk.ModelGenerator/bin/Release/net10.0/XmlSchemaClassGenerator.dll
cp -p "$library" library.orig
LC_ALL=C sed -i 's/This program cannot be run in DOS mode/This program cannot be run in DOS MODE/' "$library"
grep -q 'This program cannot be run in DOS MODE' "$library" || fail "a changed generator library: the change is not there"
touch -r library.orig "$library"
must_build "a changed generator library"
expect_generated "a changed generator library"

# The code that uses the class does not compile while it is missing; the generator still runs.
mv "$deleted_schema" deleted.xsd
! build || fail "a deleted schema file: the build passed without its class"
grep -q "error CS0246: .*'bet_stop'" build.log || { cat build.log >&2; fail "a deleted schema file: the build failed for another reason"; }
expect_generated "a deleted schema file"
! grep -q 'class bet_stop' "$messages" || fail "a deleted schema file: its class is still there"

mv deleted.xsd "$deleted_schema"
must_build "a restored schema file"
expect_generated "a restored schema file"
grep -q 'class bet_stop' "$messages" || fail "a restored schema file: its class is not there"

# Clean builds, so an old generator in the copy cannot hide a wrong path.
clean
must_build "a clean build with Platform=x64" tests/Oddin.OddsFeedSdk.TimingTests/Oddin.OddsFeedSdk.TimingTests.csproj -p:Platform=x64
no_generator_files src/Oddin.OddsFeedSdk/bin/x64/Release/net10.0 "a clean build with Platform=x64"
no_generator_files tests/Oddin.OddsFeedSdk.TimingTests/bin/x64/Release/net10.0 "a clean build with Platform=x64"

clean
must_build "a clean build with --artifacts-path" --artifacts-path "$copy/out"
no_generator_files out/bin/Oddin.OddsFeedSdk/release "a clean build with --artifacts-path"

clean
must_build "a clean build with -o" -o "$copy/output"
no_generator_files "$copy/output" "a clean build with -o"

echo "ok: the model is generated on a clean build and only when an input changed, and no generator file is in the output"
