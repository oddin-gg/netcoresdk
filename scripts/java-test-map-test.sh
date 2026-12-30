#!/usr/bin/env bash
# Tests java-test-map.py against temporary fixtures.
set -euo pipefail

script_dir=$(cd "$(dirname "$0")" && pwd)
check="$script_dir/java-test-map.py"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

base="$tmp/base"
mkdir -p "$base/java-tests/map"

cat > "$base/java-reference.json" <<'EOF'
{
  "repository": "https://example.invalid/repository",
  "commit": "1111111111111111111111111111111111111111",
  "release": ""
}
EOF

cat > "$base/java-tests/list.tsv" <<'EOF'
# commit 1111111111111111111111111111111111111111
class	mod:com.example.AlphaTest	aabbccddeeff
test	mod:com.example.AlphaTest#one	1	-	aabbccddeeff
test	mod:com.example.AlphaTest#two	2	@ValueSource(ints = {1, 2})	aabbccddeeff
class	mod:com.example.BetaTest	aabbccddeeff
test	mod:com.example.BetaTest#three	3	-	aabbccddeeff
class	mod:com.example.DeltaTest	aabbccddeeff
test	mod:com.example.DeltaTest#five	1	-	aabbccddeeff
test	mod:com.example.DeltaTest#six	1	-	aabbccddeeff
class	mod:com.example.sub.GammaTest	aabbccddeeff
test	mod:com.example.sub.GammaTest#four	1	-	aabbccddeeff
EOF

cat > "$base/java-tests/parts.tsv" <<'EOF'
feed-1	open	first part
feed-2	finished	second part
EOF

cat > "$base/java-tests/map/mod.com.example.tsv" <<'EOF'
mod:com.example	part	feed-1
mod:com.example.AlphaTest#one	twin	=
mod:com.example.AlphaTest#two	twin	AlphaTest.Two	1	one case left out
mod:com.example.BetaTest#three	difference	Beta differs from the .NET test
EOF

cat > "$base/java-tests/map/mod.com.example.sub.tsv" <<'EOF'
mod:com.example.sub	part	feed-1
EOF

cat > "$base/unit.xml" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<assemblies schema-version="3">
  <assembly name="/build/Oddin.OddsFeedSdk.Tests.dll" test-framework="xUnit.net v3 4.0.4">
    <collection name="Test collection for AlphaTest">
      <test id="1" name="Oddin.OddsFeedSdk.Tests.AlphaTest.One" type="Oddin.OddsFeedSdk.Tests.AlphaTest" method="One" result="Pass" />
      <test id="2" name="Oddin.OddsFeedSdk.Tests.AlphaTest.Two" type="Oddin.OddsFeedSdk.Tests.AlphaTest" method="Two" result="Pass" />
      <test id="3" name="Oddin.OddsFeedSdk.Tests.BetaTest.Three" type="Oddin.OddsFeedSdk.Tests.BetaTest" method="Three" result="Pass" />
      <test id="4" name="Oddin.OddsFeedSdk.Tests.DeltaTest.Five" type="Oddin.OddsFeedSdk.Tests.DeltaTest" method="Five" result="Skip"><reason>waits for feed-1</reason></test>
    </collection>
  </assembly>
</assemblies>
EOF

edit_file() {
  python3 - "$1" "$2" "$3" <<'PY'
import sys
path, old, new = sys.argv[1], sys.argv[2], sys.argv[3]
text = open(path, encoding="utf-8").read()
if old not in text:
    raise SystemExit("pattern not found: " + old)
open(path, "w", encoding="utf-8").write(text.replace(old, new, 1))
PY
}

remove_row() {
  python3 - "$1" "$2" <<'PY'
import sys
path, needle = sys.argv[1], sys.argv[2]
lines = open(path, encoding="utf-8").read().splitlines(keepends=True)
kept = [line for line in lines if needle not in line]
if len(kept) == len(lines):
    raise SystemExit("row not found: " + needle)
open(path, "w", encoding="utf-8").writelines(kept)
PY
}

insert_row() {
  python3 - "$1" "$2" <<'PY'
import sys
path, new = sys.argv[1], sys.argv[2]
lines = open(path, encoding="utf-8").read().splitlines(keepends=True)
if lines and not lines[-1].endswith("\n"):
    lines[-1] += "\n"
key = new.split("\t", 1)[0]
out = []
inserted = False
for line in lines:
    if not inserted and line.strip() and not line.startswith("#") and line.split("\t", 1)[0] > key:
        out.append(new + "\n")
        inserted = True
    out.append(line)
if not inserted:
    out.append(new + "\n")
open(path, "w", encoding="utf-8").writelines(out)
PY
}

swap_rows() {
  python3 - "$1" "$2" "$3" <<'PY'
import sys
path, first, second = sys.argv[1], sys.argv[2], sys.argv[3]
lines = open(path, encoding="utf-8").read().splitlines(keepends=True)
ia = next(i for i, line in enumerate(lines) if first in line)
ib = next(i for i, line in enumerate(lines) if second in line)
lines[ia], lines[ib] = lines[ib], lines[ia]
open(path, "w", encoding="utf-8").writelines(lines)
PY
}

failures=0
cases=0
case_no=0
d=""

fresh() {
  case_no=$((case_no + 1))
  d="$tmp/case_$case_no"
  cp -r "$base" "$d"
}

run_case() {
  local name=$1 expected=$2 pattern=$3 dir=$4
  shift 4
  cases=$((cases + 1))
  local out err rc=0
  out=$(python3 "$check" --root "$dir" "$@" 2>"$tmp/err") || rc=$?
  err=$(cat "$tmp/err")
  if [[ $rc -ne $expected ]]; then
    echo "FAIL: $name: expected exit $expected, got $rc (stdout: $out) (stderr: $err)"
    failures=$((failures + 1))
    return
  fi
  if [[ -n "$pattern" ]]; then
    if [[ "$out" != *"$pattern"* && "$err" != *"$pattern"* ]]; then
      echo "FAIL: $name: expected text '$pattern' (stdout: $out) (stderr: $err)"
      failures=$((failures + 1))
      return
    fi
  fi
  if [[ $expected -eq 0 && -n "$err" ]]; then
    echo "FAIL: $name: expected empty stderr, got '$err'"
    failures=$((failures + 1))
    return
  fi
  echo "ok: $name"
}

# Passing base cases.
fresh
run_case "base rules" 0 "twin=2 part=3 difference=1" "$d" rules
fresh
run_case "base run unit" 0 "" "$d" run unit "$d/unit.xml"

# Coverage and specificity.
fresh
remove_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example\tpart\tfeed-1'
run_case "uncovered test" 1 "not covered" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.NopeTest\tpart\tfeed-1'
run_case "key matches nothing class" 1 "matches nothing" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#nope\ttwin\tNope.X'
run_case "key matches nothing test" 1 "matches nothing" "$d" rules

fresh
printf 'mod:com.example.nope\tpart\tfeed-1\n' > "$d/java-tests/map/mod.com.example.nope.tsv"
run_case "key matches nothing package" 1 "matches nothing" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest\tpart\tfeed-1'
run_case "redundant class row" 1 "redundant" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.DeltaTest#five\tpart\tfeed-1'
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.DeltaTest#six\tpart\tfeed-1'
run_case "redundant package row" 1 "redundant" "$d" rules

# The recovery is mapped method by method.
recovery='odds-feed:com.oddin.oddsfeedsdk.internal.recovery'
recovery_map=java-tests/map/odds-feed.com.oddin.oddsfeedsdk.internal.recovery.tsv
recovery_list() {
  printf 'class\t%s.XTest\taabbccddeeff\ntest\t%s.XTest#one\t1\t-\taabbccddeeff\n' "$recovery" "$recovery" >> "$d/java-tests/list.tsv"
}

fresh
recovery_list
printf '%s.XTest#one\tpart\tfeed-1\n' "$recovery" > "$d/$recovery_map"
run_case "recovery method row" 0 "part=4" "$d" rules

fresh
recovery_list
printf '%s.XTest\tpart\tfeed-1\n' "$recovery" > "$d/$recovery_map"
run_case "recovery class row" 1 "method by method" "$d" rules

fresh
recovery_list
printf '%s\tpart\tfeed-1\n' "$recovery" > "$d/$recovery_map"
run_case "recovery package row" 1 "method by method" "$d" rules

# Duplicates and file ownership.
fresh
insert_row "$d/java-tests/map/mod.com.example.sub.tsv" $'mod:com.example.sub\tpart\tfeed-1'
run_case "same key twice in one file" 1 "appears twice" "$d" rules

fresh
printf 'mod:com.example.BetaTest#three\tdifference\tDuplicate across files\n' > "$d/java-tests/map/mod.com.example.extra.tsv"
run_case "same key twice in two files" 1 "appears twice" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.sub.GammaTest\tpart\tfeed-1'
run_case "key in another package file" 1 "another package" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.sub.GammaTest#four\tpart\tfeed-1'
run_case "test key in another package file" 1 "another package" "$d" rules

fresh
rm "$d/java-tests/map/mod.com.example.sub.tsv"
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.sub\tpart\tfeed-1'
run_case "package row in parent package file" 1 "package row belongs to another package file" "$d" rules

# Malformed rows and files.
fresh
insert_row "$d/java-tests/map/mod.com.example.sub.tsv" $'mod:com.example.sub\tpart'
run_case "malformed part field count" 1 "part row has 2 fields, expected 3" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.sub.tsv" $'mod:com.example.sub\tbogus\tx'
run_case "unknown kind" 1 "unknown kind" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.sub.tsv" $'mod:com.example.sub\tpart\t'
run_case "empty value" 1 "empty value" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.DeltaTest#five\tdifference\tlong enough reason\textra'
run_case "malformed test difference field count" 1 "difference row has 4 fields, expected 3" "$d" rules

fresh
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.DeltaTest#five\ttwin\tDeltaTest.Five\t1'
run_case "malformed twin field count" 1 "twin row has 4 fields, expected 3 or 5" "$d" rules

fresh
printf '# only a comment\n' > "$d/java-tests/map/mod.com.empty.tsv"
run_case "file with no row" 1 "file has no row" "$d" rules

fresh
rm -r "$d/java-tests/map"
run_case "no map file" 1 "no map file" "$d" rules

fresh
rm "$d"/java-tests/map/*.tsv
run_case "empty map directory" 1 "no map file" "$d" rules

fresh
printf '# comment\n' > "$d/java-tests/map/badname.tsv"
run_case "malformed map file name" 1 "malformed map file name" "$d" rules

fresh
printf '\xff\xfe' > "$d/java-tests/map/mod.com.bad.tsv"
run_case "map file not utf-8" 1 "not valid UTF-8" "$d" rules

fresh
swap_rows "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example\tpart\tfeed-1' 'mod:com.example.AlphaTest#one'
run_case "map rows not sorted" 1 "not sorted" "$d" rules

# Parts in map rows.
fresh
insert_row "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.DeltaTest#five\tpart\tnope'
run_case "unknown part" 1 "does not exist" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example\tpart\tfeed-1' $'mod:com.example\tpart\tfeed-2'
run_case "finished part names row and waiting tests" 1 "finished, 2 test(s) wait" "$d" rules

# Later markers in the source.
fresh
mkdir -p "$d/src"
printf '// later (feed-1): an open part\n' > "$d/src/File.cs"
run_case "later marker of an open part" 0 "twin=2 part=3 difference=1" "$d" rules

fresh
mkdir -p "$d/src"
printf 'first line\n// later (feed-2): a finished part\n' > "$d/src/File.cs"
run_case "later marker of a finished part names file and line" 1 "src/File.cs:2: line 2: marker '// later (feed-2):' names part 'feed-2' which is finished" "$d" rules

fresh
mkdir -p "$d/src"
printf '// later (nope): an unknown part\n' > "$d/src/File.cs"
run_case "later marker of an unknown part" 1 "src/File.cs:1: line 1: marker '// later (nope):' names part 'nope' which is not in parts.tsv" "$d" rules

fresh
mkdir -p "$d/src"
printf '// later (feed-1): open; later (feed-2): finished\n' > "$d/src/File.cs"
run_case "two later markers on one line, the second wrong" 1 "names part 'feed-2' which is finished" "$d" rules

fresh
mkdir -p "$d/src"
printf '// later (feed-2): finished // later (feed-1): open\n' > "$d/src/File.cs"
run_case "two later markers on one line, the first wrong" 1 "names part 'feed-2' which is finished" "$d" rules

# Differences.
fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" 'Beta differs from the .NET test' 'short'
run_case "difference reason too short" 1 "at least 10" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.BetaTest#three\tdifference' $'mod:com.example.BetaTest\tdifference'
run_case "difference on a class" 1 "difference row must use a test key" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example\tpart\tfeed-1' $'mod:com.example\tdifference\tPackage differs from the .NET test'
run_case "difference on a package" 1 "difference row must use a test key" "$d" rules

# Twins.
fresh
edit_file "$d/java-tests/map/mod.com.example.sub.tsv" $'mod:com.example.sub\tpart\tfeed-1' $'mod:com.example.sub\ttwin\tGamma.Four'
run_case "twin only for test key" 1 "twin row must use a test key" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\tfoo/AlphaTest.One'
run_case "unknown twin prefix" 1 "unknown twin prefix" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\tAlphaTest'
run_case "invalid twin target" 1 "invalid twin target" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\tscenario/AlphaTest.One'
run_case "valid scenario twin target" 0 "twin=2 part=3 difference=1" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\ttiming/AlphaTest.One'
run_case "valid timing twin target" 0 "twin=2 part=3 difference=1" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\tcompat/AlphaTest.One'
run_case "valid compat twin target" 0 "twin=2 part=3 difference=1" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" 'AlphaTest.Two' 'AlphaTest.One'
run_case "two Java tests share one target" 1 "share one twin target" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'AlphaTest.Two\t1\tone case left out' $'AlphaTest.Two\t2\ttwo cases left out'
run_case "cases left out too large" 1 "between 1 and 1" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'AlphaTest.Two\t1\tone case left out' $'AlphaTest.Two\t0\tzero cases left out'
run_case "cases left out zero" 1 "between 1 and 1" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" 'one case left out' 'short'
run_case "cases left out reason too short" 1 "at least 10" "$d" rules

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\t=\t1\tone case left out'
run_case "cases left out with one case" 1 "between 1 and 0" "$d" rules

# parts.tsv.
fresh
printf 'feed-1\topen\tduplicate part\n' >> "$d/java-tests/parts.tsv"
run_case "part appears twice" 1 "appears twice" "$d" rules

fresh
edit_file "$d/java-tests/parts.tsv" $'feed-2\tfinished' $'feed-2\tclosed'
run_case "part bad state" 1 "not open or finished" "$d" rules

fresh
swap_rows "$d/java-tests/parts.tsv" 'feed-1' 'feed-2'
run_case "parts not sorted" 1 "not sorted" "$d" rules

fresh
printf 'feed-3\topen\n' >> "$d/java-tests/parts.tsv"
run_case "part malformed row" 1 "row has 2 fields, expected 3" "$d" rules

# list.tsv and java-reference.json.
fresh
edit_file "$d/java-reference.json" '1111111111111111111111111111111111111111' '2222222222222222222222222222222222222222'
run_case "commit mismatch" 1 "does not equal" "$d" rules

fresh
printf '# commit 1111111111111111111111111111111111111111\n' > "$d/java-tests/list.tsv"
run_case "empty list" 1 "list is empty" "$d" rules

fresh
rm "$d/java-tests/list.tsv"
run_case "missing list file" 1 "cannot read file" "$d" rules

fresh
rm "$d/java-reference.json"
run_case "missing java-reference" 1 "java-reference.json" "$d" rules

fresh
swap_rows "$d/java-tests/list.tsv" $'test\tmod:com.example.AlphaTest#one' $'test\tmod:com.example.AlphaTest#two'
run_case "list rows not sorted" 1 "not sorted" "$d" rules

fresh
printf 'bogus\tmod:com.example.AlphaTest\taabbccddeeff\n' >> "$d/java-tests/list.tsv"
run_case "list unknown kind" 1 "unknown row kind" "$d" rules

fresh
edit_file "$d/java-tests/list.tsv" $'# commit 1111111111111111111111111111111111111111' $'# commit 1111111111111111111111111111111111111111\n# commit 1111111111111111111111111111111111111111'
run_case "list two commit headers" 1 "more than one '# commit' header" "$d" rules

fresh
printf '\n' >> "$d/java-tests/list.tsv"
run_case "list empty line" 1 "empty line" "$d" rules

fresh
printf 'class\tmod:com.example.Extra\n' >> "$d/java-tests/list.tsv"
run_case "list class row field count" 1 "class row has 2 fields, expected 3" "$d" rules

fresh
printf 'class\tmod:com.example.Empty\t\n' >> "$d/java-tests/list.tsv"
run_case "list empty class value" 1 "empty value in class row" "$d" rules

fresh
printf 'class\tbadkey\taabbccddeeff\n' >> "$d/java-tests/list.tsv"
run_case "list malformed class key" 1 "malformed class key" "$d" rules

fresh
printf 'class\tmod:com.example.AlphaTest\taabbccddeeff\n' >> "$d/java-tests/list.tsv"
run_case "list duplicate class key" 1 "class key appears twice" "$d" rules

fresh
printf 'test\tmod:com.example.AlphaTest#bad\t1\t-\n' >> "$d/java-tests/list.tsv"
run_case "list test row field count" 1 "test row has 4 fields, expected 5" "$d" rules

fresh
printf 'test\tmod:com.example.AlphaTest#bad\t1\t-\t\n' >> "$d/java-tests/list.tsv"
run_case "list empty test value" 1 "empty value in test row" "$d" rules

fresh
printf 'test\tmod:com.example.AlphaTest#bad\t0\t-\taabbccddeeff\n' >> "$d/java-tests/list.tsv"
run_case "list cases not positive" 1 "cases '0' is not a positive integer" "$d" rules

fresh
printf 'test\tbadkey\t1\t-\taabbccddeeff\n' >> "$d/java-tests/list.tsv"
run_case "list malformed test key" 1 "malformed test key" "$d" rules

fresh
printf 'test\tmod:com.example.AlphaTest#one\t1\t-\taabbccddeeff\n' >> "$d/java-tests/list.tsv"
run_case "list duplicate test key" 1 "test key appears twice" "$d" rules

fresh
printf 'test\tmod:com.example.MissingTest#one\t1\t-\taabbccddeeff\n' >> "$d/java-tests/list.tsv"
run_case "list test without class row" 1 "test has no class row in list.tsv" "$d" rules

fresh
remove_row "$d/java-tests/list.tsv" '# commit'
run_case "list missing header" 1 "missing '# commit <sha>' header" "$d" rules

fresh
edit_file "$d/java-tests/list.tsv" '# commit 1111111111111111111111111111111111111111' '# commit 1111'
run_case "list bad commit header" 1 "header commit '1111' is not 40 lowercase hex" "$d" rules

# run: report structure.
fresh
edit_file "$d/unit.xml" 'Oddin.OddsFeedSdk.Tests.dll' 'Oddin.OddsFeedSdk.ScenarioTests.dll'
run_case "run wrong assembly" 1 "does not fit project" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" '</assemblies>' $'  <assembly name="Other.dll"></assembly>\n</assemblies>'
run_case "run two assemblies" 1 "expected exactly one" "$d" run unit "$d/unit.xml"

fresh
printf '<assemblies></assemblies>\n' > "$d/unit.xml"
run_case "run zero assemblies" 1 "expected exactly one" "$d" run unit "$d/unit.xml"

fresh
printf '<assemblies><assembly name="Oddin.OddsFeedSdk.Tests.dll"><collection></collection></assembly></assemblies>\n' > "$d/unit.xml"
run_case "run report without tests" 1 "report has no tests" "$d" run unit "$d/unit.xml"

fresh
printf '<assemblies>\n' > "$d/unit.xml"
run_case "run malformed xml" 1 "cannot parse XML" "$d" run unit "$d/unit.xml"

fresh
run_case "run missing report" 1 "cannot read report" "$d" run unit "$d/nope.xml"

# run: twin checks.
fresh
remove_row "$d/unit.xml" 'name="Oddin.OddsFeedSdk.Tests.AlphaTest.One"'
run_case "run twin missing result" 1 "no result for AlphaTest.One" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" $'    </collection>' $'      <test id="9" name="Other.AlphaTest.One" type="Other.AlphaTest" method="One" result="Pass" />\n    </collection>'
run_case "run simple class name two types" 1 "stands for 2 types" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" 'method="One" result="Pass"' 'method="One" result="Fail"'
run_case "run twin result fail" 1 "expected Pass" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" $'    </collection>' $'      <test id="9" name="Oddin.OddsFeedSdk.Tests.AlphaTest.Two(value: 2)" type="Oddin.OddsFeedSdk.Tests.AlphaTest" method="Two" result="Pass" />\n    </collection>'
run_case "run twin result count mismatch" 1 "expected 1 result(s)" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#two\ttwin\tAlphaTest.Two\t1\tone case left out' $'mod:com.example.AlphaTest#two\ttwin\tAlphaTest.Two'
run_case "run twin count without left out" 1 "expected 2 result(s)" "$d" run unit "$d/unit.xml"

# xUnit shortens a long text argument in the name, so two cases may share it. Both count.
fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#two\ttwin\tAlphaTest.Two\t1\tone case left out' $'mod:com.example.AlphaTest#two\ttwin\tAlphaTest.Two'
edit_file "$d/unit.xml" $'    </collection>' $'      <test id="9" name="Oddin.OddsFeedSdk.Tests.AlphaTest.Two" type="Oddin.OddsFeedSdk.Tests.AlphaTest" method="Two" result="Pass" />\n    </collection>'
run_case "run two cases with one shortened name" 0 "" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" 'method="One" result="Pass"' 'method="one" result="Pass"'
run_case "run default target upper-cases method" 1 "no result for AlphaTest.One" "$d" run unit "$d/unit.xml"

# run: skip and NotRun.
fresh
edit_file "$d/unit.xml" '<reason>waits for feed-1</reason>' '<reason>later</reason>'
run_case "run skip reason bad" 1 "not 'waits for <part>'" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" '<reason>waits for feed-1</reason>' '<reason>waits for nope</reason>'
run_case "run skip unknown part" 1 "unknown part" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" '<reason>waits for feed-1</reason>' '<reason>waits for feed-2</reason>'
run_case "run skip finished part" 1 "finished" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" '<reason>waits for feed-1</reason>' '<reason>waits for feed-1 now</reason>'
run_case "run skip reason extra text" 1 "unknown part" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" $'    </collection>' $'      <test id="9" name="Oddin.OddsFeedSdk.Tests.OtherTest.Some" type="Oddin.OddsFeedSdk.Tests.OtherTest" method="Some" result="Error" />\n    </collection>'
run_case "run unknown result" 1 "unknown result 'Error'" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#two\ttwin\tAlphaTest.Two\t1\tone case left out' $'mod:com.example.AlphaTest#two\ttwin\tAlphaTest.Two'
edit_file "$d/unit.xml" $'    </collection>' $'      <test id="9" name="Oddin.OddsFeedSdk.Tests.AlphaTest.Two" type="Oddin.OddsFeedSdk.Tests.AlphaTest" method="Two" result="Skip"><reason>waits for feed-1</reason></test>\n    </collection>'
run_case "run two results one name second skipped" 1 "twin result is Skip, expected Pass" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#two\ttwin\tAlphaTest.Two\t1\tone case left out' $'mod:com.example.AlphaTest#two\ttwin\tAlphaTest.Two'
edit_file "$d/unit.xml" $'    </collection>' $'      <test id="9" name="Oddin.OddsFeedSdk.Tests.AlphaTest.Two" type="Oddin.OddsFeedSdk.Tests.AlphaTest" method="Two" result="Fail" />\n    </collection>'
run_case "run two results one name second failed" 1 "twin result is Fail, expected Pass" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" $'method="One" result="Pass" />' $'method="One" result="Skip"><reason>waits for feed-1</reason></test>'
run_case "run twin skip is not pass" 1 "expected Pass" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" $'result="Skip"><reason>waits for feed-1</reason></test>' $'result="Skip" />'
run_case "run skip missing reason" 1 "not 'waits for <part>'" "$d" run unit "$d/unit.xml"

fresh
edit_file "$d/unit.xml" 'method="Three" result="Pass"' 'method="Three" result="NotRun"'
run_case "run NotRun" 1 "result is NotRun" "$d" run unit "$d/unit.xml"

# run: scenario, timing and compat projects.
fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\tscenario/AlphaTest.One'
cat > "$d/scenario.xml" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<assemblies schema-version="3">
  <assembly name="/build/Oddin.OddsFeedSdk.ScenarioTests.dll">
    <collection name="Test collection">
      <test id="1" name="Oddin.OddsFeedSdk.ScenarioTests.AlphaTest.One" type="Oddin.OddsFeedSdk.ScenarioTests.AlphaTest" method="One" result="Pass" />
    </collection>
  </assembly>
</assemblies>
EOF
run_case "run scenario target" 0 "" "$d" run scenario "$d/scenario.xml"

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\tscenario/AlphaTest.One'
cat > "$d/scenario.xml" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<assemblies schema-version="3">
  <assembly name="/build/Oddin.OddsFeedSdk.ScenarioTests.dll">
    <collection name="Test collection">
      <test id="1" name="Oddin.OddsFeedSdk.ScenarioTests.OtherTest.Some" type="Oddin.OddsFeedSdk.ScenarioTests.OtherTest" method="Some" result="Pass" />
    </collection>
  </assembly>
</assemblies>
EOF
run_case "run scenario twin missing result" 1 "no result for AlphaTest.One" "$d" run scenario "$d/scenario.xml"

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\tscenario/AlphaTest.One'
cat > "$d/scenario.xml" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<assemblies schema-version="3">
  <assembly name="/build/Oddin.OddsFeedSdk.ScenarioTests.dll">
    <collection name="Test collection">
      <test id="1" name="Oddin.OddsFeedSdk.ScenarioTests.AlphaTest.One" type="Oddin.OddsFeedSdk.ScenarioTests.AlphaTest" method="One" result="Fail" />
    </collection>
  </assembly>
</assemblies>
EOF
run_case "run scenario twin result fail" 1 "twin result is Fail, expected Pass" "$d" run scenario "$d/scenario.xml"

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\ttiming/AlphaTest.One'
cat > "$d/timing.xml" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<assemblies schema-version="3">
  <assembly name="/build/Oddin.OddsFeedSdk.TimingTests.dll">
    <collection name="Test collection">
      <test id="1" name="Oddin.OddsFeedSdk.TimingTests.AlphaTest.One" type="Oddin.OddsFeedSdk.TimingTests.AlphaTest" method="One" result="Pass" />
    </collection>
  </assembly>
</assemblies>
EOF
run_case "run timing target" 0 "" "$d" run timing "$d/timing.xml"

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\ttiming/AlphaTest.One'
cat > "$d/timing.xml" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<assemblies schema-version="3">
  <assembly name="/build/Oddin.OddsFeedSdk.TimingTests.dll">
    <collection name="Test collection">
      <test id="1" name="Oddin.OddsFeedSdk.TimingTests.OtherTest.Some" type="Oddin.OddsFeedSdk.TimingTests.OtherTest" method="Some" result="Pass" />
    </collection>
  </assembly>
</assemblies>
EOF
run_case "run timing twin missing result" 1 "no result for AlphaTest.One" "$d" run timing "$d/timing.xml"

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\ttiming/AlphaTest.One'
cat > "$d/timing.xml" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<assemblies schema-version="3">
  <assembly name="/build/Oddin.OddsFeedSdk.TimingTests.dll">
    <collection name="Test collection">
      <test id="1" name="Oddin.OddsFeedSdk.TimingTests.AlphaTest.One" type="Oddin.OddsFeedSdk.TimingTests.AlphaTest" method="One" result="Fail" />
    </collection>
  </assembly>
</assemblies>
EOF
run_case "run timing twin result fail" 1 "twin result is Fail, expected Pass" "$d" run timing "$d/timing.xml"

fresh
edit_file "$d/java-tests/map/mod.com.example.tsv" $'mod:com.example.AlphaTest#one\ttwin\t=' $'mod:com.example.AlphaTest#one\ttwin\tcompat/AlphaTest.One'
cat > "$d/compat.xml" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<assemblies schema-version="3">
  <assembly name="/build/Oddin.OddsFeedSdk.CompatibilityTests.dll">
    <collection name="Test collection">
      <test id="1" name="Oddin.OddsFeedSdk.CompatibilityTests.AlphaTest.One" type="Oddin.OddsFeedSdk.CompatibilityTests.AlphaTest" method="One" result="Pass" />
    </collection>
  </assembly>
</assemblies>
EOF
run_case "run compat target" 0 "" "$d" run compat "$d/compat.xml"

# parts --require-finished.
fresh
run_case "parts open part fails" 1 "feed-1" "$d" parts --require-finished

fresh
edit_file "$d/java-tests/parts.tsv" $'feed-1\topen' $'feed-1\tfinished'
run_case "parts all finished passes" 0 "" "$d" parts --require-finished

fresh
swap_rows "$d/java-tests/parts.tsv" 'feed-1' 'feed-2'
run_case "parts command reports parts error" 1 "not sorted" "$d" parts --require-finished

fresh
rm "$d/java-tests/parts.tsv"
run_case "parts command missing file" 1 "cannot read file" "$d" parts --require-finished

if [[ $failures -ne 0 ]]; then
  echo "$failures case(s) failed"
  exit 1
fi
echo "all $cases cases passed"
