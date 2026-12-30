#!/usr/bin/env bash
# Tests schema-check.sh against scratch repositories.
set -euo pipefail

script_dir=$(cd "$(dirname "$0")" && pwd)
check="$script_dir/schema-check.sh"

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

schema_repo="$tmp/schema-repo"
g init -q "$schema_repo"
mkdir -p "$schema_repo/schema/feed" "$schema_repo/test/fixtures/feed"
printf '<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"/>\n' > "$schema_repo/schema/feed/a.xsd"
printf '<alive product="1"/>\n' > "$schema_repo/test/fixtures/feed/f.xml"
printf 'readme 1\n' > "$schema_repo/README.md"
g -C "$schema_repo" add .
g -C "$schema_repo" commit -q -m "schema one"
pinned_sha=$(g -C "$schema_repo" rev-parse HEAD)

printf 'readme 2\n' > "$schema_repo/README.md"
g -C "$schema_repo" add README.md
g -C "$schema_repo" commit -q -m "readme only"
readme_sha=$(g -C "$schema_repo" rev-parse HEAD)

printf '<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><!-- changed --></xs:schema>\n' > "$schema_repo/schema/feed/a.xsd"
g -C "$schema_repo" add schema/feed/a.xsd
g -C "$schema_repo" commit -q -m "schema change"
schema_change_sha=$(g -C "$schema_repo" rev-parse HEAD)

printf 'readme 3\n' > "$schema_repo/README.md"
g -C "$schema_repo" add README.md
g -C "$schema_repo" commit -q -m "readme after schema"
main_sha=$(g -C "$schema_repo" rev-parse HEAD)

g -C "$schema_repo" checkout -q -b other "$pinned_sha"
printf 'other\n' > "$schema_repo/OTHER.md"
g -C "$schema_repo" add OTHER.md
g -C "$schema_repo" commit -q -m "other branch"
other_sha=$(g -C "$schema_repo" rev-parse HEAD)
g -C "$schema_repo" checkout -q main

make_vendor() {
  local dir=$1 commit=$2
  rm -rf "$dir"
  mkdir -p "$dir/vendor/oddsfeedschema"
  g -C "$schema_repo" archive --format=tar --output="$tmp/vendor.tar" "$commit" schema test/fixtures
  tar -xf "$tmp/vendor.tar" -C "$dir/vendor/oddsfeedschema"
  cat > "$dir/vendor/oddsfeedschema/SOURCE" <<SOURCE
# Vendored from the oddsfeedschema repository. Do not edit these files by hand:
# run scripts/refresh-schema.sh <tag or commit> and commit the result.
repository file://$schema_repo
commit $commit
release none
SOURCE
}

set_commit() {
  local dir=$1 commit=$2
  printf '# comment\nrepository file://%s\ncommit %s\nrelease none\n' "$schema_repo" "$commit" \
    > "$dir/vendor/oddsfeedschema/SOURCE"
}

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

# Default mode: a matching copy passes.
match="$tmp/match"
make_vendor "$match" "$pinned_sha"
run_case 0 "" "$match"

# A file upstream has and the vendor lacks is named.
missing="$tmp/missing"
make_vendor "$missing" "$pinned_sha"
rm "$missing/vendor/oddsfeedschema/schema/feed/a.xsd"
run_case 1 "missing: schema/feed/a.xsd" "$missing"

# A file the vendor has and upstream lacks is named.
extra="$tmp/extra"
make_vendor "$extra" "$pinned_sha"
printf '<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"/>\n' > "$extra/vendor/oddsfeedschema/schema/feed/extra.xsd"
run_case 1 "extra: schema/feed/extra.xsd" "$extra"

# A link the vendor has and upstream lacks is named too; the build would read it.
link="$tmp/link"
make_vendor "$link" "$pinned_sha"
ln -s a.xsd "$link/vendor/oddsfeedschema/schema/feed/link.xsd"
run_case 1 "extra: schema/feed/link.xsd" "$link"

# A file whose content differs is named.
changed="$tmp/changed"
make_vendor "$changed" "$pinned_sha"
printf 'changed\n' >> "$changed/vendor/oddsfeedschema/test/fixtures/feed/f.xml"
run_case 1 "changed: test/fixtures/feed/f.xml" "$changed"

# SOURCE must name a full 40-character commit.
short="$tmp/short"
make_vendor "$short" "$pinned_sha"
set_commit "$short" "abc123"
run_case 2 "40-character commit" "$short"

# A missing SOURCE is an error.
nosource="$tmp/nosource"
make_vendor "$nosource" "$pinned_sha"
rm "$nosource/vendor/oddsfeedschema/SOURCE"
run_case 2 "is missing" "$nosource"

# A failed fetch is an error.
badcommit="$tmp/badcommit"
make_vendor "$badcommit" "$pinned_sha"
set_commit "$badcommit" "0000000000000000000000000000000000000000"
run_case 2 "cannot fetch" "$badcommit"

# A git error must not end as success.
real_git=$(command -v git)
mkdir "$tmp/bin"
printf '#!/usr/bin/env bash\nfor a in "$@"; do [[ "$a" == ls-tree ]] && exit 128; done\nexec %q "$@"\n' "$real_git" > "$tmp/bin/git"
chmod +x "$tmp/bin/git"
PATH="$tmp/bin:$PATH" run_case 2 "cannot list files" "$match"

printf '#!/usr/bin/env bash\nfor a in "$@"; do [[ "$a" == show ]] && exit 128; done\nexec %q "$@"\n' "$real_git" > "$tmp/bin/git"
chmod +x "$tmp/bin/git"
PATH="$tmp/bin:$PATH" run_case 2 "cannot read" "$match"

printf '#!/usr/bin/env bash\nfor a in "$@"; do [[ "$a" == fetch ]] && exit 128; done\nexec %q "$@"\n' "$real_git" > "$tmp/bin/git"
chmod +x "$tmp/bin/git"
PATH="$tmp/bin:$PATH" run_case 2 "cannot fetch" "$match"

# refresh-schema.sh gives the extracted files the time of the refresh, not of the commit.
refresh="$tmp/refresh"
mkdir -p "$refresh/scripts"
cp "$script_dir/refresh-schema.sh" "$refresh/scripts/"
g -C "$schema_repo" checkout -q -b old main
printf '<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><!-- old --></xs:schema>\n' > "$schema_repo/schema/feed/a.xsd"
printf '<alive product="1" old="true"/>\n' > "$schema_repo/test/fixtures/feed/f.xml"
g -C "$schema_repo" add schema/feed/a.xsd test/fixtures/feed/f.xml
GIT_AUTHOR_DATE='2001-01-01T00:00:00Z' GIT_COMMITTER_DATE='2001-01-01T00:00:00Z' \
  g -C "$schema_repo" commit -q -m "old commit"
g -C "$schema_repo" checkout -q main
touch -d '2020-01-01' "$refresh/marker"
rc=0
out=$(cd "$refresh" && GIT_CONFIG_COUNT=1 \
  GIT_CONFIG_KEY_0="url.file://$schema_repo.insteadOf" \
  GIT_CONFIG_VALUE_0="https://github.com/oddin-gg/oddsfeedschema.git" \
  bash scripts/refresh-schema.sh old 2>&1) || rc=$?
if [[ $rc -ne 0 ]]; then
  echo "FAIL: refresh-schema.sh exited $rc ($out)"
  failures=$((failures + 1))
elif [[ ! -f "$refresh/vendor/oddsfeedschema/schema/feed/a.xsd" || ! -f "$refresh/vendor/oddsfeedschema/test/fixtures/feed/f.xml" ]]; then
  echo "FAIL: refresh-schema.sh did not vendor schema/feed/a.xsd and test/fixtures/feed/f.xml"
  failures=$((failures + 1))
elif [[ ! "$refresh/vendor/oddsfeedschema/schema/feed/a.xsd" -nt "$refresh/marker" \
     || ! "$refresh/vendor/oddsfeedschema/test/fixtures/feed/f.xml" -nt "$refresh/marker" ]]; then
  echo "FAIL: refresh-schema.sh gave the vendored files the time of the commit"
  failures=$((failures + 1))
else
  echo "ok: refresh-schema.sh writes the files with the time of the refresh"
fi

# --latest: the pin is main's head, nothing after it.
latest="$tmp/latest"
make_vendor "$latest" "$main_sha"
run_case 0 "" "$latest" --latest

# --latest: commits after the pin that do not touch schema/ or test/fixtures/ are ignored.
set_commit "$latest" "$schema_change_sha"
run_case 0 "" "$latest" --latest

# --latest: a commit after the pin touching schema/ is listed and fails.
set_commit "$latest" "$readme_sha"
run_case 1 "$schema_change_sha" "$latest" --latest
out=$(cd "$latest" && bash "$check" --latest 2>&1) || true
if [[ "$out" == *"$main_sha"* ]]; then
  echo "FAIL: --latest listed a commit that does not touch schema/ or test/fixtures/"
  failures=$((failures + 1))
fi

# --latest: a pin that is not on main fails.
set_commit "$latest" "$other_sha"
run_case 1 "not on main" "$latest" --latest

# --latest: a pin that is not in the repository at all is not on main.
set_commit "$latest" "1111111111111111111111111111111111111111"
run_case 1 "not on main" "$latest" --latest

# --latest: SOURCE without a full commit is an error.
set_commit "$latest" "abc123"
run_case 2 "40-character commit" "$latest" --latest

# --latest: a git error must not end as success.
set_commit "$latest" "$main_sha"
printf '#!/usr/bin/env bash\nfor a in "$@"; do [[ "$a" == log ]] && exit 128; done\nexec %q "$@"\n' "$real_git" > "$tmp/bin/git"
chmod +x "$tmp/bin/git"
PATH="$tmp/bin:$PATH" run_case 2 "cannot list commits" "$latest" --latest

printf '#!/usr/bin/env bash\nfor a in "$@"; do [[ "$a" == fetch ]] && exit 128; done\nexec %q "$@"\n' "$real_git" > "$tmp/bin/git"
chmod +x "$tmp/bin/git"
PATH="$tmp/bin:$PATH" run_case 2 "cannot fetch main" "$latest" --latest

if [[ $failures -ne 0 ]]; then
  echo "$failures case(s) failed"
  exit 1
fi
echo "all cases passed"
