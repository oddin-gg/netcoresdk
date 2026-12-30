# The tests of the Java SDK and what became of them

Version 2.0 is a port of the Java SDK at the commit in `java-reference.json`. The files here say, for every test of
that commit, where its .NET twin is, which later part of the port brings it, or why there will be none. CI checks them.

All files are tab-separated, sorted by the first field; `#` starts a comment.

| File | Made by | Holds |
|---|---|---|
| `list.tsv` | `scripts/java-tests.py list` | every Java test class and method, the number of its cases and a hash of its text |
| `counted.tsv` | hand | the number of cases where the text alone does not tell it (`@MethodSource`, an attribute or a range the script does not evaluate), valid for one hash of the test file and the text of its enums |
| `parts.tsv` | hand | the parts of the port, `open` or `finished` |
| `map/<module>.<package>.tsv` | hand | one row for every Java test, class or package |

## Rows of the map

The first field is a test (`module:package.Class#method`), a class or a package. The most specific row counts.
The recovery package is mapped method by method, there a class or package row is an error.

- `part <part>`: the part of the port that will bring it. It must be `open`.
- `twin <target>`: the .NET test, `Class.Method` in the unit tests, `scenario/Class.Method`, `timing/Class.Method` or
  `compat/Class.Method`; `=` is the unit test of the same class and the same method with a capital letter. Only on a test.
  The twin must have passed with exactly as many cases as the Java test. Cases left out are written as two more fields,
  their number and the reason.
- `difference <reason>`: there will be no twin. Only on a test, so that a new Java test does not disappear under its
  class or package.

A .NET test may be skipped only with the reason `waits for <part>`, and only while that part is `open`.

The PR that finishes a part turns its `part` rows into twins or differences and sets the part to `finished`.

## Traces of the recovery

`trace/expected` holds what the Java recovery machine does in three scenarios, one line per request, reset and event.
`RecoveryTraceTests` runs the same steps on the .NET machine and compares. `scripts/java-traces.sh <clone>` writes the
files again. The clone must be at the pinned commit without changed files; the script builds in a fresh copy of it, so
untracked files and an old `target` stay out. It needs Java and Maven, so CI runs only `scripts/java-traces-test.sh`.

## Moving to another Java commit

1. Keep the old list: `cp java-tests/list.tsv /tmp/old.tsv`.
2. Set the commit in `java-reference.json` and check that commit out in a clone of the Java SDK.
3. `scripts/java-tests.py list <clone> --out java-tests/list.tsv`. It stops at a test whose cases have to be counted
   again; count them and update `counted.tsv`. Its hash covers the text of the test file and the text of its enums, so a
   changed enum is noticed; cases from a resource or a constant in another file are not, count them again by hand.
4. `scripts/java-tests.py diff /tmp/old.tsv java-tests/list.tsv` shows the new, removed and changed tests. Go through
   each: the twin of a changed test may need the same change, and a changed class may mean a changed helper. Files
   without a test (shared helpers, resources) are not in the list: see `git diff --stat <old> <new> -- '*/src/test/*'`.
5. `scripts/java-traces.sh <clone>` writes the traces again; a difference is a change of the recovery to port.
6. `scripts/java-test-map.py rules` names what the map still lacks.
