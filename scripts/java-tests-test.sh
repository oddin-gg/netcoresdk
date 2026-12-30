#!/usr/bin/env bash
# Tests java-tests.py against scratch git repositories with Java files.
set -euo pipefail

script_dir=$(cd "$(dirname "$0")" && pwd)
src_script="$script_dir/java-tests.py"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

# Keep the test independent of the user's git config and environment.
export GIT_CONFIG_GLOBAL=/dev/null
export GIT_CONFIG_NOSYSTEM=1
export GIT_CONFIG_SYSTEM=/dev/null
export HOME="$tmp/home"
mkdir -p "$HOME"
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES

# The script resolves java-tests/ and java-reference.json beside itself.
root="$tmp/root"
mkdir -p "$root/scripts" "$root/java-tests"
cp "$src_script" "$root/scripts/java-tests.py"
script="$root/scripts/java-tests.py"

g() {
  git -c init.defaultBranch=main -c user.name=test -c user.email=test@example.com -c commit.gpgsign=false "$@"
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
  local dir="$tmp/$1"
  mkdir -p "$dir"
  g init -q "$dir"
  rm -f "$root/java-tests/counted.tsv" "$root/java-tests/list.tsv" "$root/java-reference.json"
  echo "$dir"
}

write_text() {
  local path=$1
  mkdir -p "$(dirname "$path")"
  cat > "$path"
}

commit_all() {
  local dir=$1
  g -C "$dir" add -A
  g -C "$dir" commit -q -m "${2:-commit}"
  g -C "$dir" rev-parse HEAD
}

rc=0
out=""

run_list() {
  local dir=$1
  shift
  rc=0
  out=$(python3 "$script" list "$dir" "$@" 2>&1) || rc=$?
}

expect_list_error() {
  local label=$1 pattern=$2 dir=$3
  local outfile="$tmp/out-$case_no.txt"
  printf 'sentinel\n' > "$outfile"
  rm -f "$tmp"/.out-*.tmp.*
  run_list "$dir" --out "$outfile"
  if [[ $rc -ne 2 ]]; then
    fail_case "$label (expected exit 2, got $rc: $out)"
    return
  fi
  if [[ "$out" != *"$pattern"* ]]; then
    fail_case "$label (expected message '$pattern', got '$out')"
    return
  fi
  if [[ "$(cat "$outfile")" != "sentinel" ]]; then
    fail_case "$label (output file changed)"
    return
  fi
  if compgen -G "$tmp/.out-*.tmp.*" > /dev/null; then
    fail_case "$label (temp file left)"
    return
  fi
  pass "$label"
}

# ---- positive: counting and the list format
repo=$(new_repo basic)
write_text "$repo/mod/src/test/java/pkg/BasicTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;
import org.junit.jupiter.params.provider.CsvSource;
import org.junit.jupiter.params.provider.NullSource;
import org.junit.jupiter.params.provider.EmptySource;
import org.junit.jupiter.params.provider.NullAndEmptySource;

class BasicTest {
    @Test
    void plain() {}

    @ParameterizedTest
    @ValueSource(ints = {1, 2, 3})
    void valuesArray(int x) {}

    @ParameterizedTest
    @ValueSource(strings = "one")
    void valueSingle(String s) {}

    @ParameterizedTest
    @CsvSource({"a, 1", "b, 2"})
    void csvArray(String s, int n) {}

    @ParameterizedTest
    @CsvSource(textBlock = """
        # comment
        a, 1

        b, 2
        c, 3
        """)
    void csvText(String s, int n) {}

    @ParameterizedTest
    @ValueSource(ints = {1, 2})
    @NullSource
    @EmptySource
    @NullAndEmptySource
    void added(int x) {}
}
EOF
sha=$(commit_all "$repo")
run_list "$repo"
if [[ $rc -ne 0 ]]; then
  fail_case "basic list (exit $rc: $out)"
else
  ok=1
  for want in \
    "class	mod:pkg.BasicTest	" \
    "test	mod:pkg.BasicTest#plain	1	-	" \
    "test	mod:pkg.BasicTest#valuesArray	3	@ValueSource(ints = {1, 2, 3})	" \
    "test	mod:pkg.BasicTest#valueSingle	1	@ValueSource(strings = \"one\")	" \
    "test	mod:pkg.BasicTest#csvArray	2	@CsvSource({\"a, 1\", \"b, 2\"})	" \
    "test	mod:pkg.BasicTest#csvText	3	@CsvSource(textBlock = \"\"\"" \
    "test	mod:pkg.BasicTest#added	6	@ValueSource(ints = {1, 2}) @NullSource @EmptySource @NullAndEmptySource	"
  do
    if [[ "$out" != *"$want"* ]]; then
      fail_case "basic list missing '$want'"
      ok=0
      break
    fi
  done
  if [[ $ok -eq 1 ]]; then
    if [[ "$out" != "# commit $sha"* ]]; then
      fail_case "basic list header"
    else
      pass "basic list: @Test, @ValueSource, @CsvSource, Null/Empty, sources add up"
    fi
  fi
fi

# ---- positive: the list is sorted by key, with each class before its tests
repo=$(new_repo sort)
write_text "$repo/mod/src/test/java/pkg/ZTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class ZTest {
    @Test void z() {}
    @Test void a() {}
}
EOF
write_text "$repo/mod/src/test/java/pkg/ATest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class ATest {
    @Test void m() {}
}
EOF
commit_all "$repo" > /dev/null
run_list "$repo"
if [[ $rc -ne 0 ]]; then
  fail_case "sorted list (exit $rc: $out)"
else
  keys=$(printf '%s\n' "$out" | grep -v '^#' | cut -f2 | tr '\n' ' ')
  want="mod:pkg.ATest mod:pkg.ATest#m mod:pkg.ZTest mod:pkg.ZTest#a mod:pkg.ZTest#z "
  if [[ "$keys" != "$want" ]]; then
    fail_case "sorted list: got '$keys'"
  else
    pass "list is sorted by key, class before its tests"
  fi
fi

# ---- positive: parser skips comments, strings, text blocks and char literals
repo=$(new_repo parser)
write_text "$repo/mod/src/test/java/pkg/ParserTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

// @Test void inLineComment() {}
/* @Test void inBlockComment() { } */
class ParserTest {
    String s = "@Test void inString() {}";
    char brace = '}';
    String block = """
        @Test void inTextBlock() {}
        """;

    @Test
    @SuppressWarnings({"unchecked", "rawtypes"})
    @Deprecated
    void real() {
        char c = '{';
    }

    @ParameterizedTest
    @ValueSource(strings = {"a, b", "c"})
    void quotedComma(String s) {}
}
EOF
commit_all "$repo" > /dev/null
run_list "$repo"
if [[ $rc -ne 0 ]]; then
  fail_case "parser comments and strings (exit $rc: $out)"
elif [[ "$out" != *"test	mod:pkg.ParserTest#real	1	-	"* ]]; then
  fail_case "parser comments and strings: real test missing"
elif [[ "$out" != *"test	mod:pkg.ParserTest#quotedComma	2	@ValueSource(strings = {\"a, b\", \"c\"})	"* ]]; then
  fail_case "parser comments and strings: quoted comma count wrong"
elif [[ "$out" == *"inLineComment"* || "$out" == *"inBlockComment"* || "$out" == *"inString"* || "$out" == *"inTextBlock"* ]]; then
  fail_case "parser comments and strings: comment or string counted"
else
  pass "parser skips comments, strings, text blocks and char literals"
fi

# ---- positive: @EnumSource counts the enum, names and mode
repo=$(new_repo enum)
write_text "$repo/mod/src/main/java/pkg/Kind.java" <<'EOF'
package pkg;

public enum Kind { A, B, C }
EOF
write_text "$repo/mod/src/test/java/pkg/EnumTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;

class EnumTest {
    @ParameterizedTest
    @EnumSource(Kind.class)
    void all(Kind k) {}

    @ParameterizedTest
    @EnumSource(value = Kind.class, names = {"A", "C"})
    void include(Kind k) {}

    @ParameterizedTest
    @EnumSource(value = Kind.class, names = "B", mode = EnumSource.Mode.EXCLUDE)
    void exclude(Kind k) {}
}
EOF
commit_all "$repo" > /dev/null
run_list "$repo"
if [[ $rc -ne 0 ]]; then
  fail_case "enum source (exit $rc: $out)"
elif [[ "$out" != *"test	mod:pkg.EnumTest#all	3	@EnumSource(Kind.class)	"* ]]; then
  fail_case "enum source: default count"
elif [[ "$out" != *"test	mod:pkg.EnumTest#include	2	@EnumSource(value = Kind.class, names = {\"A\", \"C\"})	"* ]]; then
  fail_case "enum source: INCLUDE names"
elif [[ "$out" != *"test	mod:pkg.EnumTest#exclude	2	@EnumSource(value = Kind.class, names = \"B\", mode = EnumSource.Mode.EXCLUDE)	"* ]]; then
  fail_case "enum source: EXCLUDE names"
else
  pass "enum source: default, names INCLUDE and EXCLUDE"
fi

# ---- positive: @MethodSource count comes from counted.tsv and hash command matches
repo=$(new_repo method)
write_text "$repo/mod/src/test/java/pkg/MethodTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class MethodTest {
    @ParameterizedTest
    @MethodSource("inputs")
    void test(String s) {}

    static Stream<String> inputs() {
        return Stream.of("a", "b");
    }
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" hash "$repo" mod:pkg.MethodTest 2>&1) || rc=$?
if [[ $rc -ne 0 || ! "$out" =~ ^[0-9a-f]{12}$ ]]; then
  fail_case "hash command (exit $rc: $out)"
else
  file_hash=$out
  printf 'mod:pkg.MethodTest#test\t2\t%s\n' "$file_hash" > "$root/java-tests/counted.tsv"
  run_list "$repo"
  if [[ $rc -ne 0 ]]; then
    fail_case "method source with counted.tsv (exit $rc: $out)"
  elif [[ "$out" != *"test	mod:pkg.MethodTest#test	2	@MethodSource(\"inputs\")	"* ]]; then
    fail_case "method source: count from counted.tsv"
  else
    pass "method source: count from counted.tsv and hash command"
  fi
fi

# ---- positive: list reads the git tree, not the working directory or target
repo=$(new_repo tree)
write_text "$repo/mod/src/test/java/pkg/TreeTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class TreeTest {
    @Test
    void first() {}
}
EOF
first_sha=$(commit_all "$repo")
write_text "$repo/mod/src/test/java/pkg/TreeTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class TreeTest {
    @Test
    void first() {}

    @Test
    void uncommitted() {}
}
EOF
write_text "$repo/mod/target/Generated.java" <<'EOF'
package pkg;

class Generated {}
EOF
run_list "$repo"
if [[ $rc -ne 0 ]]; then
  fail_case "list reads git tree (exit $rc: $out)"
elif [[ "$out" == *"uncommitted"* ]]; then
  fail_case "list reads git tree: uncommitted working edit leaked"
else
  second_sha=$(commit_all "$repo")
  run_list "$repo" --commit "$first_sha"
  if [[ $rc -ne 0 ]]; then
    fail_case "list --commit (exit $rc: $out)"
  elif [[ "$out" == *"uncommitted"* || "$out" != "# commit $first_sha"* ]]; then
    fail_case "list --commit: old commit not used"
  else
    run_list "$repo"
    if [[ $rc -ne 0 || "$out" != *"uncommitted"* || "$out" != "# commit $second_sha"* ]]; then
      fail_case "list after commit: new test missing"
    else
      pass "list reads the git tree of the commit, not the working directory"
    fi
  fi
fi

# ---- positive: list --out writes atomically; an error leaves the target alone
repo=$(new_repo out)
write_text "$repo/mod/src/test/java/pkg/OutTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class OutTest {
    @Test
    void test() {}
}
EOF
commit_all "$repo" > /dev/null
outfile="$tmp/list-out.tsv"
run_list "$repo" --out "$outfile"
if [[ $rc -ne 0 ]]; then
  fail_case "list --out (exit $rc: $out)"
elif [[ ! -f "$outfile" || "$(head -n 1 "$outfile")" != "# commit "* ]]; then
  fail_case "list --out: file not written"
elif compgen -G "$tmp/.list-out.tsv.tmp.*" > /dev/null; then
  fail_case "list --out: temp file left"
else
  pass "list --out writes the list atomically"
fi

repo=$(new_repo outlink)
write_text "$repo/mod/src/test/java/pkg/OutTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class OutTest {
    @Test
    void test() {}
}
EOF
commit_all "$repo" > /dev/null
printf 'real\n' > "$tmp/real-target.tsv"
ln -s "$tmp/real-target.tsv" "$tmp/link-out.tsv"
run_list "$repo" --out "$tmp/link-out.tsv"
if [[ $rc -ne 0 ]]; then
  fail_case "list --out rename (exit $rc: $out)"
elif [[ -L "$tmp/link-out.tsv" ]]; then
  fail_case "list --out rename: wrote through the symlink instead of renaming"
elif [[ "$(cat "$tmp/real-target.tsv")" != "real" ]]; then
  fail_case "list --out rename: symlink target changed"
elif [[ "$(head -n 1 "$tmp/link-out.tsv")" != "# commit "* ]]; then
  fail_case "list --out rename: file not written"
else
  pass "list --out replaces the target by rename, not by writing through"
fi

# ---- positive: diff groups new, removed, changed tests and changed classes
old_list="$tmp/old.tsv"
new_list="$tmp/new.tsv"
cat > "$old_list" <<'EOF'
# commit aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
class	mod:pkg.A	aaa
test	mod:pkg.A#same	1	-	111
test	mod:pkg.A#removed	1	-	222
test	mod:pkg.A#changedCases	1	-	333
test	mod:pkg.A#changedSource	1	@ValueSource(ints = {1})	444
test	mod:pkg.A#changedHash	1	-	555
class	mod:pkg.B	bbb
EOF
cat > "$new_list" <<'EOF'
# commit bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb
class	mod:pkg.A	ccc
test	mod:pkg.A#same	1	-	111
test	mod:pkg.A#new	1	-	666
test	mod:pkg.A#changedCases	2	-	333
test	mod:pkg.A#changedSource	1	@ValueSource(ints = {1, 2})	444
test	mod:pkg.A#changedHash	1	-	777
class	mod:pkg.B	bbb
EOF
rc=0
out=$(python3 "$script" diff "$old_list" "$new_list" 2>&1) || rc=$?
if [[ $rc -ne 0 ]]; then
  fail_case "diff (exit $rc: $out)"
elif [[ "$out" != *"new tests: 1"* || "$out" != *"mod:pkg.A#new"* ]]; then
  fail_case "diff: new tests"
elif [[ "$out" != *"removed tests: 1"* || "$out" != *"mod:pkg.A#removed"* ]]; then
  fail_case "diff: removed tests"
elif [[ "$out" != *"changed tests: 3"* || "$out" != *"cases 1 -> 2"* || "$out" != *"source @ValueSource(ints = {1}) -> @ValueSource(ints = {1, 2})"* || "$out" != *"hash 555 -> 777"* ]]; then
  fail_case "diff: changed tests"
elif [[ "$out" != *"changed classes: 1"* || "$out" != *"mod:pkg.A: aaa -> ccc"* ]]; then
  fail_case "diff: changed classes"
else
  pass "diff groups new, removed, changed tests and changed classes"
fi

# ---- positive: check succeeds on the recorded commit and list
repo=$(new_repo checkok)
write_text "$repo/mod/src/test/java/pkg/CheckTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class CheckTest {
    @Test
    void test() {}
}
EOF
sha=$(commit_all "$repo")
run_list "$repo" --out "$root/java-tests/list.tsv"
printf '{"commit": "%s"}\n' "$sha" > "$root/java-reference.json"
rc=0
out=$(python3 "$script" check "$repo" 2>&1) || rc=$?
if [[ $rc -ne 0 || -n "$out" ]]; then
  fail_case "check success (exit $rc: $out)"
else
  pass "check succeeds on the recorded commit and list"
fi

# ---- positive/negative: check prints a difference and exits 1
printf 'test\tmod:pkg.CheckTest#bogus\t1\t-\t000000000000\n' >> "$root/java-tests/list.tsv"
rc=0
out=$(python3 "$script" check "$repo" 2>&1) || rc=$?
if [[ $rc -ne 1 ]]; then
  fail_case "check difference (expected exit 1, got $rc: $out)"
elif [[ "$out" != *"list differs:"* || "$out" != *"bogus"* ]]; then
  fail_case "check difference: message"
else
  pass "check prints a difference and exits 1"
fi

# ---- positive: check caps the printed difference at 50 lines
{
  printf '# commit %s\n' "$sha"
  for i in $(seq 1 100); do
    printf 'test\tmod:pkg.CheckTest#extra%s\t1\t-\t000000000000\n' "$i"
  done
} > "$root/java-tests/list.tsv"
rc=0
out=$(python3 "$script" check "$repo" 2>&1) || rc=$?
lines=$(printf '%s\n' "$out" | wc -l)
if [[ $rc -ne 1 || $lines -gt 51 ]]; then
  fail_case "check difference cap (exit $rc, lines $lines)"
else
  pass "check caps the printed difference at 50 lines"
fi

# ---- negative: check refuses a different HEAD
printf '{"commit": "%s"}\n' "0000000000000000000000000000000000000000" > "$root/java-reference.json"
rc=0
out=$(python3 "$script" check "$repo" 2>&1) || rc=$?
if [[ $rc -ne 1 || "$out" != *"does not match java-reference.json"* ]]; then
  fail_case "check HEAD mismatch (exit $rc: $out)"
else
  pass "check refuses a HEAD that is not in java-reference.json"
fi

# ---- positive: hashes ignore comments and whitespace, change with code
repo=$(new_repo hash)
write_text "$repo/mod/src/test/java/pkg/HashTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class HashTest {
    @Test
    void test() {
        helper();
    }

    int helper() {
        return 1;
    }
}
EOF
commit_all "$repo" > /dev/null
run_list "$repo"
base_lines=$(printf '%s\n' "$out" | grep -v '^#')
write_text "$repo/mod/src/test/java/pkg/HashTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

// a comment before the method
class HashTest {
    @Test
    void test() {
        // a comment in the body
        helper();
    }

    int helper() {
        return 1;
    }
}
EOF
commit_all "$repo" > /dev/null
run_list "$repo"
comment_lines=$(printf '%s\n' "$out" | grep -v '^#')
write_text "$repo/mod/src/test/java/pkg/HashTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class HashTest {
    @Test
    void test() {
        helper();
    }

    int helper() {
        return 2;
    }
}
EOF
commit_all "$repo" > /dev/null
run_list "$repo"
helper_lines=$(printf '%s\n' "$out" | grep -v '^#')
write_text "$repo/mod/src/test/java/pkg/HashTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class HashTest {
    @Test
    void test() {
        helper();
        helper();
    }

    int helper() {
        return 2;
    }
}
EOF
commit_all "$repo" > /dev/null
run_list "$repo"
body_lines=$(printf '%s\n' "$out" | grep -v '^#')
if [[ "$base_lines" != "$comment_lines" ]]; then
  fail_case "hash ignores comments and whitespace"
elif [[ "$helper_lines" == "$base_lines" ]]; then
  fail_case "class hash changes with a helper"
elif [[ "$(printf '%s\n' "$helper_lines" | grep '^test')" != "$(printf '%s\n' "$base_lines" | grep '^test')" ]]; then
  fail_case "helper change must not change the test hash"
elif [[ "$(printf '%s\n' "$body_lines" | grep '^class')" != "$(printf '%s\n' "$helper_lines" | grep '^class')" ]]; then
  fail_case "test body change must not change the class hash"
elif [[ "$(printf '%s\n' "$body_lines" | grep '^test')" == "$(printf '%s\n' "$helper_lines" | grep '^test')" ]]; then
  fail_case "test hash changes with the method body"
else
  pass "hashes ignore comments/whitespace and split test from class code"
fi

# ---- negative: annotations that are not attached to a method
repo=$(new_repo field-ann)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class BadTest {
    @Test int field;
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "test annotation on a field" "not attached to a method" "$repo"

repo=$(new_repo class-ann)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

@Test class BadTest {}
EOF
commit_all "$repo" > /dev/null
expect_list_error "test annotation on a class" "not attached to a method" "$repo"

repo=$(new_repo local-ann)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class BadTest {
    void helper() {
        @Test int x = 1;
    }
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "test annotation in a method body" "not attached to a test method" "$repo"

# ---- negative: forbidden annotations
for ann in TestFactory RepeatedTest TestTemplate Disabled DisabledOnOs EnabledIf ArgumentsSource CsvFileSource FieldSource; do
  repo=$(new_repo "forbidden-$ann")
  write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<EOF
package pkg;

import org.junit.jupiter.api.Test;

class BadTest {
    @Test
    @$ann
    void test() {}
}
EOF
  commit_all "$repo" > /dev/null
  expect_list_error "forbidden @$ann" "unsupported annotation @$ann" "$repo"
done

repo=$(new_repo nested-ann)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Nested;

@Nested
class BadTest {}
EOF
commit_all "$repo" > /dev/null
expect_list_error "forbidden @Nested on a class" "unsupported annotation @Nested" "$repo"

# ---- negative: custom annotation annotated with a test annotation
repo=$(new_repo custom-ann)
write_text "$repo/mod/src/main/java/pkg/MyTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

@Test @interface MyTest {}
EOF
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

class BadTest {
    @MyTest void test() {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "custom test annotation" "custom test annotation @MyTest on mod:pkg.BadTest#test" "$repo"

# ---- negative: parameterized test with no source
repo=$(new_repo no-source)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;

class BadTest {
    @ParameterizedTest
    void test() {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "parameterized test with no source" "parameterized test mod:pkg.BadTest#test has no source" "$repo"

# ---- negative: two test methods of one name in one class
repo=$(new_repo duplicate)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class BadTest {
    @Test void test() {}
    @Test void test(int x) {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "two test methods of one name" "two test methods named test in mod:pkg.BadTest" "$repo"

# ---- negative: test method in a nested type
repo=$(new_repo nested-type)
write_text "$repo/mod/src/test/java/pkg/Outer.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class Outer {
    static class Inner {
        @Test void test() {}
    }
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "test method in a nested type" "test method mod:pkg.Outer.Inner#test in a nested type" "$repo"

# ---- negative: test method in an abstract class and in an interface
repo=$(new_repo abstract)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

abstract class BadTest {
    @Test void test() {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "test method in an abstract class" "test method mod:pkg.BadTest#test in an abstract class or interface" "$repo"

repo=$(new_repo interface)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

interface BadTest {
    @Test default void test() {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "test method in an interface" "test method mod:pkg.BadTest#test in an abstract class or interface" "$repo"

# ---- negative: @MethodSource provider in another file
repo=$(new_repo method-other)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class BadTest {
    @ParameterizedTest
    @MethodSource("other.Provider#p")
    void test(String s) {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "MethodSource provider in another file" "MethodSource provider other.Provider#p in another file for mod:pkg.BadTest#test" "$repo"

# ---- negative: @MethodSource provider not found
repo=$(new_repo method-missing)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class BadTest {
    @ParameterizedTest
    @MethodSource("missing")
    void test(String s) {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "MethodSource provider not found" "MethodSource provider missing not found" "$repo"

# ---- negative: enum not found and found twice
repo=$(new_repo enum-missing)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;

class BadTest {
    @ParameterizedTest
    @EnumSource(Missing.class)
    void test(Missing m) {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "enum not found" "enum Missing not found for mod:pkg.BadTest#test" "$repo"

repo=$(new_repo enum-twice)
write_text "$repo/mod/src/main/java/pkg/Dup.java" <<'EOF'
package pkg;

enum Dup { A }
EOF
write_text "$repo/mod/src/main/java/other/Dup.java" <<'EOF'
package other;

enum Dup { B }
EOF
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;

class BadTest {
    @ParameterizedTest
    @EnumSource(Dup.class)
    void test(Object o) {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "enum found twice" "enum Dup found twice for mod:pkg.BadTest#test" "$repo"

# ---- negative: another EnumSource mode
repo=$(new_repo enum-mode)
write_text "$repo/mod/src/main/java/pkg/Kind.java" <<'EOF'
package pkg;

enum Kind { A, B }
EOF
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;

class BadTest {
    @ParameterizedTest
    @EnumSource(value = Kind.class, mode = EnumSource.Mode.MATCH_ALL)
    void test(Kind k) {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "unsupported EnumSource mode" "unsupported EnumSource mode MATCH_ALL for mod:pkg.BadTest#test" "$repo"

# ---- negative: source annotation on a non-parameterized test
repo=$(new_repo source-on-test)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.provider.ValueSource;

class BadTest {
    @Test
    @ValueSource(ints = {1})
    void test() {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "source on @Test" "source annotation @ValueSource on non-parameterized test mod:pkg.BadTest#test" "$repo"

# ---- negative: unbalanced braces
repo=$(new_repo braces)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class BadTest {
    @Test void test() { }
EOF
commit_all "$repo" > /dev/null
expect_list_error "unbalanced braces" "unbalanced braces in mod/src/test/java/pkg/BadTest.java" "$repo"

# ---- negative: counted.tsv hash mismatch and unused entry
repo=$(new_repo counted-hash)
write_text "$repo/mod/src/test/java/pkg/MethodTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class MethodTest {
    @ParameterizedTest
    @MethodSource("inputs")
    void test(String s) {}

    static Stream<String> inputs() {
        return Stream.of("a", "b");
    }
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" hash "$repo" mod:pkg.MethodTest 2>&1) || rc=$?
if [[ $rc -ne 0 ]]; then
  fail_case "counted hash mismatch setup (exit $rc: $out)"
else
  printf 'mod:pkg.MethodTest#test\t2\t000000000000\n' > "$root/java-tests/counted.tsv"
  expect_list_error "counted.tsv hash mismatch" "count again: mod:pkg.MethodTest#test, hash $out" "$repo"
fi

repo=$(new_repo counted-unused)
write_text "$repo/mod/src/test/java/pkg/PlainTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class PlainTest {
    @Test void test() {}
}
EOF
commit_all "$repo" > /dev/null
printf 'mod:pkg.Other#x\t2\t000000000000\n' > "$root/java-tests/counted.tsv"
expect_list_error "counted.tsv unused entry" "counted.tsv entry mod:pkg.Other#x is not needed" "$repo"

# ---- negative: second pass sees @Test in main Java and Kotlin files
repo=$(new_repo main-java)
write_text "$repo/mod/src/main/java/pkg/Main.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class Main {
    @Test void test() {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "second pass main java" "test annotation in mod/src/main/java/pkg/Main.java does not belong to a test row" "$repo"

repo=$(new_repo main-kotlin)
write_text "$repo/mod/src/main/kotlin/pkg/Main.kt" <<'EOF'
package pkg

import org.junit.jupiter.api.Test

class Main {
    @Test fun test() {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "second pass kotlin" "test annotation in mod/src/main/kotlin/pkg/Main.kt does not belong to a test row" "$repo"

# ---- negative: a class with tests that another class extends
repo=$(new_repo extends)
write_text "$repo/mod/src/test/java/pkg/BaseTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class BaseTest {
    @Test void test() {}
}
EOF
write_text "$repo/mod/src/test/java/pkg/SubTest.java" <<'EOF'
package pkg;

class SubTest extends BaseTest {}
EOF
commit_all "$repo" > /dev/null
expect_list_error "extends a test class" "class pkg.SubTest extends test class BaseTest" "$repo"

# ---- positive: diff sees a provider and an enum change the test hash
repo=$(new_repo provider-hash)
write_text "$repo/mod/src/main/java/pkg/Kind.java" <<'EOF'
package pkg;

enum Kind { A, B }
EOF
write_text "$repo/mod/src/test/java/pkg/ProviderTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;
import org.junit.jupiter.params.provider.MethodSource;

class ProviderTest {
    @ParameterizedTest
    @MethodSource("inputs")
    void method(String s) {}

    @ParameterizedTest
    @EnumSource(Kind.class)
    void enumTest(Kind k) {}

    static Stream<String> inputs() {
        return Stream.of("a");
    }
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" hash "$repo" mod:pkg.ProviderTest 2>&1) || rc=$?
printf 'mod:pkg.ProviderTest#method\t1\t%s\n' "$out" > "$root/java-tests/counted.tsv"
run_list "$repo" --out "$tmp/provider-old.tsv"
if [[ $rc -ne 0 ]]; then
  fail_case "provider hash setup (exit $rc: $out)"
else
  write_text "$repo/mod/src/main/java/pkg/Kind.java" <<'EOF'
package pkg;

enum Kind { A, C }
EOF
  write_text "$repo/mod/src/test/java/pkg/ProviderTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;
import org.junit.jupiter.params.provider.MethodSource;

class ProviderTest {
    @ParameterizedTest
    @MethodSource("inputs")
    void method(String s) {}

    @ParameterizedTest
    @EnumSource(Kind.class)
    void enumTest(Kind k) {}

    static Stream<String> inputs() {
        return Stream.of("b");
    }
}
EOF
  commit_all "$repo" > /dev/null
  rc=0
  out=$(python3 "$script" hash "$repo" mod:pkg.ProviderTest 2>&1) || rc=$?
  printf 'mod:pkg.ProviderTest#method\t1\t%s\n' "$out" > "$root/java-tests/counted.tsv"
  run_list "$repo" --out "$tmp/provider-new.tsv"
  if [[ $rc -ne 0 ]]; then
    fail_case "provider hash new list (exit $rc: $out)"
  else
    rc=0
    out=$(python3 "$script" diff "$tmp/provider-old.tsv" "$tmp/provider-new.tsv" 2>&1) || rc=$?
    if [[ $rc -ne 0 ]]; then
      fail_case "provider hash diff (exit $rc: $out)"
    elif [[ "$out" != *"changed tests: 2"* || "$out" != *"mod:pkg.ProviderTest#method"* || "$out" != *"mod:pkg.ProviderTest#enumTest"* ]]; then
      fail_case "provider/enum change must change the test hash ($out)"
    else
      pass "test hash includes the provider method and the enum"
    fi
  fi
fi

# ---- positive: a bare @MethodSource finds the provider named like the test
repo=$(new_repo method-bare)
write_text "$repo/mod/src/test/java/pkg/MethodTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class MethodTest {
    @ParameterizedTest
    @MethodSource
    void test(String s) {}

    static Stream<String> test() {
        return Stream.of("a", "b");
    }
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" hash "$repo" mod:pkg.MethodTest 2>&1) || rc=$?
if [[ $rc -ne 0 ]]; then
  fail_case "bare method source setup (exit $rc: $out)"
else
  printf 'mod:pkg.MethodTest#test\t2\t%s\n' "$out" > "$root/java-tests/counted.tsv"
  run_list "$repo" --out "$tmp/method-bare-old.tsv"
  if [[ $rc -ne 0 ]]; then
    fail_case "bare method source (exit $rc: $out)"
  elif ! grep -q $'^test\tmod:pkg.MethodTest#test\t2\t@MethodSource\t' "$tmp/method-bare-old.tsv"; then
    fail_case "bare method source: count from counted.tsv"
  else
    write_text "$repo/mod/src/test/java/pkg/MethodTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class MethodTest {
    @ParameterizedTest
    @MethodSource
    void test(String s) {}

    static Stream<String> test() {
        return Stream.of("a", "b", "c");
    }
}
EOF
    commit_all "$repo" > /dev/null
    rc=0
    out=$(python3 "$script" hash "$repo" mod:pkg.MethodTest 2>&1) || rc=$?
    printf 'mod:pkg.MethodTest#test\t3\t%s\n' "$out" > "$root/java-tests/counted.tsv"
    run_list "$repo" --out "$tmp/method-bare-new.tsv"
    old_hash=$(grep $'^test\tmod:pkg.MethodTest#test\t' "$tmp/method-bare-old.tsv" | cut -f5)
    new_hash=$(grep $'^test\tmod:pkg.MethodTest#test\t' "$tmp/method-bare-new.tsv" | cut -f5)
    if [[ $rc -ne 0 ]]; then
      fail_case "bare method source changed provider (exit $rc: $out)"
    elif [[ -z "$old_hash" || "$old_hash" == "$new_hash" ]]; then
      fail_case "bare method source: provider change must change the test hash"
    else
      pass "bare @MethodSource uses counted.tsv and its provider change changes the test hash"
    fi
  fi
fi

# ---- negative/positive: @CsvSource with an attribute the script does not evaluate
repo=$(new_repo csv-headers)
write_text "$repo/mod/src/test/java/pkg/CsvTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;

class CsvTest {
    @ParameterizedTest
    @CsvSource(useHeadersInDisplayName = true, textBlock = """
        a, 1
        b, 2
        """)
    void text(String s, int n) {}

    @ParameterizedTest
    @CsvSource(useHeadersInDisplayName = true, value = {"a, 1", "b, 2", "c, 3"})
    void values(String s, int n) {}
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" list "$repo" 2>&1) || rc=$?
if [[ $rc -ne 2 || "$out" != *"count again: mod:pkg.CsvTest#text, hash "* ]]; then
  fail_case "CsvSource useHeadersInDisplayName without counted.tsv (exit $rc: $out)"
else
  csv_hash=$(printf '%s\n' "$out" | sed -nE 's/.*, hash ([0-9a-f]{12}).*/\1/p')
  printf 'mod:pkg.CsvTest#text\t1\t%s\n' "$csv_hash" > "$root/java-tests/counted.tsv"
  printf 'mod:pkg.CsvTest#values\t2\t%s\n' "$csv_hash" >> "$root/java-tests/counted.tsv"
  run_list "$repo"
  if [[ $rc -ne 0 ]]; then
    fail_case "CsvSource useHeadersInDisplayName with counted.tsv (exit $rc: $out)"
  elif [[ "$out" != *"test	mod:pkg.CsvTest#text	1	@CsvSource(useHeadersInDisplayName = true, textBlock = \"\"\""* ]]; then
    fail_case "CsvSource useHeadersInDisplayName: textBlock count from counted.tsv"
  elif [[ "$out" != *"test	mod:pkg.CsvTest#values	2	@CsvSource(useHeadersInDisplayName = true, value = {\"a, 1\", \"b, 2\", \"c, 3\"})	"* ]]; then
    fail_case "CsvSource useHeadersInDisplayName: value count from counted.tsv"
  else
    pass "CsvSource with an unknown attribute needs counted.tsv"
  fi
fi

# ---- negative/positive: @EnumSource with from/to asks for a manual count
repo=$(new_repo enum-range)
write_text "$repo/mod/src/main/java/pkg/Kind.java" <<'EOF'
package pkg;

public enum Kind { A, B, C, D }
EOF
write_text "$repo/mod/src/test/java/pkg/EnumTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;

class EnumTest {
    @ParameterizedTest
    @EnumSource(value = Kind.class, from = "B", to = "C")
    void range(Kind k) {}

    @ParameterizedTest
    @EnumSource(value = Kind.class, from = "B", to = "D", mode = EnumSource.Mode.INCLUDE)
    void rangeInclude(Kind k) {}

    @ParameterizedTest
    @EnumSource(value = Kind.class, from = "B", to = "D", mode = EnumSource.Mode.EXCLUDE)
    void rangeExclude(Kind k) {}
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" list "$repo" 2>&1) || rc=$?
if [[ $rc -ne 2 || "$out" != *"count again: mod:pkg.EnumTest#range, hash "* ]]; then
  fail_case "enum range without counted.tsv (exit $rc: $out)"
else
  enum_hash=$(printf '%s\n' "$out" | sed -nE 's/.*, hash ([0-9a-f]{12}).*/\1/p')
  printf 'mod:pkg.EnumTest#range\t2\t%s\n' "$enum_hash" > "$root/java-tests/counted.tsv"
  printf 'mod:pkg.EnumTest#rangeInclude\t3\t%s\n' "$enum_hash" >> "$root/java-tests/counted.tsv"
  printf 'mod:pkg.EnumTest#rangeExclude\t2\t%s\n' "$enum_hash" >> "$root/java-tests/counted.tsv"
  run_list "$repo" --out "$tmp/enum-range-old.tsv"
  if [[ $rc -ne 0 ]]; then
    fail_case "enum range with counted.tsv (exit $rc: $out)"
  elif ! grep -q $'^test\tmod:pkg.EnumTest#range\t2\t' "$tmp/enum-range-old.tsv" \
    || ! grep -q $'^test\tmod:pkg.EnumTest#rangeInclude\t3\t' "$tmp/enum-range-old.tsv" \
    || ! grep -q $'^test\tmod:pkg.EnumTest#rangeExclude\t2\t' "$tmp/enum-range-old.tsv"; then
    fail_case "enum range: manual counts from counted.tsv"
  else
    write_text "$repo/mod/src/main/java/pkg/Kind.java" <<'EOF'
package pkg;

public enum Kind { A, B, C, D, E }
EOF
    commit_all "$repo" > /dev/null
    rc=0
    out=$(python3 "$script" list "$repo" 2>&1) || rc=$?
    if [[ $rc -ne 2 || "$out" != *"count again: mod:pkg.EnumTest#range, hash "* ]]; then
      fail_case "enum range after enum change (exit $rc: $out)"
    else
      new_enum_hash=$(printf '%s\n' "$out" | sed -nE 's/.*, hash ([0-9a-f]{12}).*/\1/p')
      if [[ "$new_enum_hash" == "$enum_hash" ]]; then
        fail_case "enum range: enum change must change the fingerprint"
      else
        printf 'mod:pkg.EnumTest#range\t2\t%s\n' "$new_enum_hash" > "$root/java-tests/counted.tsv"
        printf 'mod:pkg.EnumTest#rangeInclude\t3\t%s\n' "$new_enum_hash" >> "$root/java-tests/counted.tsv"
        printf 'mod:pkg.EnumTest#rangeExclude\t2\t%s\n' "$new_enum_hash" >> "$root/java-tests/counted.tsv"
        run_list "$repo" --out "$tmp/enum-range-new.tsv"
        old_hash=$(grep $'^test\tmod:pkg.EnumTest#range\t' "$tmp/enum-range-old.tsv" | cut -f5)
        new_hash=$(grep $'^test\tmod:pkg.EnumTest#range\t' "$tmp/enum-range-new.tsv" | cut -f5)
        if [[ $rc -ne 0 ]]; then
          fail_case "enum range after new count (exit $rc: $out)"
        elif [[ -z "$old_hash" || "$old_hash" == "$new_hash" ]]; then
          fail_case "enum range: enum change must change the test hash"
        else
          pass "EnumSource with from/to needs counted.tsv, notices an enum change and hashes the enum"
        fi
      fi
    fi
  fi
fi

# ---- negative: a @MethodSource value that is not a string literal
repo=$(new_repo method-constant)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class BadTest {
    static final String INPUTS = "inputs";

    @ParameterizedTest
    @MethodSource(INPUTS)
    void test(String s) {}

    static java.util.stream.Stream<String> inputs() {
        return java.util.stream.Stream.of("a");
    }
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" hash "$repo" mod:pkg.BadTest 2>&1) || rc=$?
if [[ $rc -ne 0 ]]; then
  fail_case "MethodSource constant setup (exit $rc: $out)"
else
  printf 'mod:pkg.BadTest#test\t1\t%s\n' "$out" > "$root/java-tests/counted.tsv"
  expect_list_error "MethodSource constant" "MethodSource provider of mod:pkg.BadTest#test is not a string literal" "$repo"
fi

# ---- negative: @EnumSource without an enum class
repo=$(new_repo enum-no-class)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;

class BadTest {
    @ParameterizedTest
    @EnumSource(names = "A")
    void test(Kind k) {}
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" hash "$repo" mod:pkg.BadTest 2>&1) || rc=$?
if [[ $rc -ne 0 ]]; then
  fail_case "EnumSource no class setup (exit $rc: $out)"
else
  printf 'mod:pkg.BadTest#test\t1\t%s\n' "$out" > "$root/java-tests/counted.tsv"
  expect_list_error "EnumSource names no enum class" "EnumSource of mod:pkg.BadTest#test names no enum class" "$repo"
fi

# ---- negative: @RepeatedTest, @TestFactory and @TestTemplate outside test paths
for ann in RepeatedTest TestFactory TestTemplate; do
  repo=$(new_repo "main-java-$ann")
  write_text "$repo/mod/src/main/java/pkg/Main.java" <<EOF
package pkg;

import org.junit.jupiter.api.$ann;

class Main {
    @$ann void test() {}
}
EOF
  commit_all "$repo" > /dev/null
  expect_list_error "second pass main java @$ann" "test annotation in mod/src/main/java/pkg/Main.java does not belong to a test row" "$repo"
done

repo=$(new_repo main-kotlin-repeated)
write_text "$repo/mod/src/main/kotlin/pkg/Main.kt" <<'EOF'
package pkg

import org.junit.jupiter.api.RepeatedTest

class Main {
    @RepeatedTest(3) fun test() {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "second pass kotlin @RepeatedTest" "test annotation in mod/src/main/kotlin/pkg/Main.kt does not belong to a test row" "$repo"

# ---- positive: an import change changes the class hash only
repo=$(new_repo import-hash)
write_text "$repo/mod/src/test/java/pkg/ImportTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class ImportTest {
    @Test
    void test() {}
}
EOF
commit_all "$repo" > /dev/null
run_list "$repo" --out "$tmp/import-old.tsv"
if [[ $rc -ne 0 ]]; then
  fail_case "import hash setup (exit $rc: $out)"
else
  write_text "$repo/mod/src/test/java/pkg/ImportTest.java" <<'EOF'
package pkg;

import java.util.List;
import org.junit.jupiter.api.Test;

class ImportTest {
    @Test
    void test() {}
}
EOF
  commit_all "$repo" > /dev/null
  run_list "$repo" --out "$tmp/import-new.tsv"
  if [[ $rc -ne 0 ]]; then
    fail_case "import hash new list (exit $rc: $out)"
  else
    old_class=$(grep $'^class\tmod:pkg.ImportTest\t' "$tmp/import-old.tsv" | cut -f3)
    new_class=$(grep $'^class\tmod:pkg.ImportTest\t' "$tmp/import-new.tsv" | cut -f3)
    old_test=$(grep $'^test\tmod:pkg.ImportTest#test\t' "$tmp/import-old.tsv")
    new_test=$(grep $'^test\tmod:pkg.ImportTest#test\t' "$tmp/import-new.tsv")
    rc=0
    out=$(python3 "$script" diff "$tmp/import-old.tsv" "$tmp/import-new.tsv" 2>&1) || rc=$?
    if [[ $rc -ne 0 ]]; then
      fail_case "import hash diff (exit $rc: $out)"
    elif [[ -z "$old_class" || "$old_class" == "$new_class" ]]; then
      fail_case "import hash: class hash must change"
    elif [[ "$old_test" != "$new_test" ]]; then
      fail_case "import hash: test hash must not change"
    elif [[ "$out" != *"changed classes: 1"* || "$out" != *"mod:pkg.ImportTest"* ]]; then
      fail_case "import hash: diff must name the class ($out)"
    else
      pass "an import change changes the class hash only, and diff names the class"
    fi
  fi
fi

# ---- negative: @MethodSource provider found twice
repo=$(new_repo method-twice)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class BadTest {
    @ParameterizedTest
    @MethodSource("inputs")
    void test(String s) {}

    static Stream<String> inputs() {
        return Stream.of("a");
    }

    static Stream<String> inputs(int x) {
        return Stream.of("b");
    }
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "MethodSource provider found twice" "MethodSource provider inputs found twice in mod/src/test/java/pkg/BadTest.java for mod:pkg.BadTest#test" "$repo"

# ---- negative: unknown enum constant
repo=$(new_repo enum-constant)
write_text "$repo/mod/src/main/java/pkg/Kind.java" <<'EOF'
package pkg;

enum Kind { A, B }
EOF
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;

class BadTest {
    @ParameterizedTest
    @EnumSource(value = Kind.class, names = "Z")
    void test(Kind k) {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "unknown enum constant" "enum constant Z not found in Kind for mod:pkg.BadTest#test" "$repo"

# ---- negative: parameterized test with no cases
repo=$(new_repo no-cases)
write_text "$repo/mod/src/test/java/pkg/BadTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

class BadTest {
    @ParameterizedTest
    @ValueSource(ints = {})
    void test(int x) {}
}
EOF
commit_all "$repo" > /dev/null
expect_list_error "parameterized test with no cases" "test mod:pkg.BadTest#test has no cases" "$repo"

# ---- negative: counted.tsv rules
repo=$(new_repo counted-rules)
write_text "$repo/mod/src/test/java/pkg/PlainTest.java" <<'EOF'
package pkg;

import org.junit.jupiter.api.Test;

class PlainTest {
    @Test void test() {}
}
EOF
commit_all "$repo" > /dev/null
printf 'mod:pkg.Other#x\t2\t000000000000\nmod:pkg.Other#x\t3\t000000000000\n' > "$root/java-tests/counted.tsv"
expect_list_error "counted.tsv duplicate key" "counted.tsv duplicate key mod:pkg.Other#x" "$repo"
printf 'mod:pkg.Other#x\t0\t000000000000\n' > "$root/java-tests/counted.tsv"
expect_list_error "counted.tsv zero cases" "counted.tsv line 1: case count must be at least 1" "$repo"
printf 'mod:pkg.Other#x\t2\n' > "$root/java-tests/counted.tsv"
expect_list_error "counted.tsv two fields" "counted.tsv line 1: expected 3 fields" "$repo"

# ---- negative: no counted.tsv entry for a @MethodSource test
repo=$(new_repo counted-missing)
write_text "$repo/mod/src/test/java/pkg/MethodTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class MethodTest {
    @ParameterizedTest
    @MethodSource("inputs")
    void test(String s) {}

    static Stream<String> inputs() {
        return Stream.of("a", "b");
    }
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" hash "$repo" mod:pkg.MethodTest 2>&1) || rc=$?
if [[ $rc -ne 0 ]]; then
  fail_case "counted missing setup (exit $rc: $out)"
else
  expect_list_error "counted.tsv missing MethodSource entry" "count again: mod:pkg.MethodTest#test, hash $out" "$repo"
fi

# ---- negative: a changed provider with the old counted.tsv
repo=$(new_repo counted-stale-provider)
write_text "$repo/mod/src/test/java/pkg/ProviderTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class ProviderTest {
    @ParameterizedTest
    @MethodSource("inputs")
    void method(String s) {}

    static Stream<String> inputs() {
        return Stream.of("a");
    }
}
EOF
commit_all "$repo" > /dev/null
rc=0
out=$(python3 "$script" hash "$repo" mod:pkg.ProviderTest 2>&1) || rc=$?
if [[ $rc -ne 0 ]]; then
  fail_case "changed provider setup (exit $rc: $out)"
else
  printf 'mod:pkg.ProviderTest#method\t1\t%s\n' "$out" > "$root/java-tests/counted.tsv"
  run_list "$repo"
  if [[ $rc -ne 0 ]]; then
    fail_case "changed provider old counted.tsv setup (exit $rc: $out)"
  else
    write_text "$repo/mod/src/test/java/pkg/ProviderTest.java" <<'EOF'
package pkg;

import java.util.stream.Stream;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class ProviderTest {
    @ParameterizedTest
    @MethodSource("inputs")
    void method(String s) {}

    static Stream<String> inputs() {
        return Stream.of("a", "b");
    }
}
EOF
    commit_all "$repo" > /dev/null
    rc=0
    out=$(python3 "$script" hash "$repo" mod:pkg.ProviderTest 2>&1) || rc=$?
    if [[ $rc -ne 0 ]]; then
      fail_case "changed provider new hash (exit $rc: $out)"
    else
      new_file_hash=$out
      expect_list_error "changed provider with old counted.tsv" "count again: mod:pkg.ProviderTest#method, hash $new_file_hash" "$repo"
      printf 'mod:pkg.ProviderTest#method\t2\t%s\n' "$new_file_hash" > "$root/java-tests/counted.tsv"
      run_list "$repo"
      if [[ $rc -ne 0 || "$out" != *"test	mod:pkg.ProviderTest#method	2	@MethodSource(\"inputs\")	"* ]]; then
        fail_case "changed provider after new count (exit $rc: $out)"
      else
        pass "a changed provider needs a new counted.tsv entry"
      fi
    fi
  fi
fi

# ---- ci.yml: every git fetch has -- before the repository
ci="$script_dir/../.github/workflows/ci.yml"
fetch_count=0
ci_ok=1
while IFS= read -r line; do
  if [[ "$line" =~ git[[:space:]].*fetch ]]; then
    fetch_count=$((fetch_count + 1))
    before="${line%%\"\$repository\"*}"
    if [[ "$before" == "$line" || "$before" != *" -- "* ]]; then
      ci_ok=0
    fi
  fi
done < "$ci"
if [[ $fetch_count -eq 0 ]]; then
  fail_case "ci.yml has at least one git fetch line"
elif [[ $ci_ok -ne 1 ]]; then
  fail_case "ci.yml git fetch has -- before the repository"
else
  pass "ci.yml git fetch lines have -- before the repository"
fi

if [[ $failures -ne 0 ]]; then
  echo "$failures case(s) failed"
  exit 1
fi
echo "all $case_no cases passed"
