#!/usr/bin/env python3
"""Checks the Java-to-.NET test map and the xUnit reports of a test run."""

from __future__ import annotations

import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

PROJECTS = {
    "unit": "Oddin.OddsFeedSdk.Tests",
    "scenario": "Oddin.OddsFeedSdk.ScenarioTests",
    "timing": "Oddin.OddsFeedSdk.TimingTests",
    "compat": "Oddin.OddsFeedSdk.CompatibilityTests",
}

# A target without a prefix is in the unit tests.
TARGET_PREFIXES = tuple(project for project in PROJECTS if project != "unit")
TARGET_FORMS = "=, Class.Method, scenario/Class.Method, timing/Class.Method or compat/Class.Method"

IDENT = r"[A-Za-z_][A-Za-z0-9_]*"
CLASS_METHOD_RE = re.compile(rf"^{IDENT}\.{IDENT}$")
DIGITS_RE = re.compile(r"^[0-9]+$")
HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
LATER_RE = re.compile(r"\blater\s*\(([^)]+)\)\s*:")

# In these packages every test method has its own row: a new Java test must not pass under the row of its class.
METHOD_BY_METHOD = ("odds-feed:com.oddin.oddsfeedsdk.internal.recovery",)


class Errors:
    def __init__(self) -> None:
        self.items: list[tuple[str, str, str]] = []

    def add(self, key: str, what: str, todo: str) -> None:
        self.items.append((str(key), str(what), str(todo)))

    def emit(self) -> bool:
        if not self.items:
            return False
        for key, what, todo in sorted(set(self.items)):
            print(f"{key}: {what}; {todo}", file=sys.stderr)
        return True


def read_text(path: Path, errors: Errors, key: str) -> str | None:
    try:
        return path.read_text(encoding="utf-8")
    except OSError as exc:
        errors.add(key, f"cannot read file: {exc.strerror or exc}", "check the file exists and is readable")
    except UnicodeDecodeError as exc:
        errors.add(key, f"not valid UTF-8: {exc}", "save the file as UTF-8")
    return None


def parse_class_key(key: str) -> dict | None:
    if key.count(":") != 1:
        return None
    module, rest = key.split(":", 1)
    if not module or not rest:
        return None
    segments = rest.split(".")
    if len(segments) < 2 or any(not segment for segment in segments):
        return None
    return {
        "module": module,
        "package": ".".join(segments[:-1]),
        "class": segments[-1],
        "class_key": key,
    }


def parse_key(key: str) -> tuple | None:
    if "#" in key:
        if key.count("#") != 1:
            return None
        class_part, method = key.split("#", 1)
        if not method:
            return None
        parsed = parse_class_key(class_part)
        if parsed is None:
            return None
        return ("test", parsed["module"], parsed["package"], parsed["class"], method, class_part)
    if key.count(":") != 1:
        return None
    module, rest = key.split(":", 1)
    if not module or not rest:
        return None
    segments = rest.split(".")
    if any(not segment for segment in segments):
        return None
    return ("key", module, rest, segments)


def package_key_of_test(test: dict) -> str:
    return f"{test['module']}:{test['package']}"


def simple_name(full_name: str) -> str:
    return full_name.rsplit(".", 1)[-1]


def upper_first(text: str) -> str:
    return text[:1].upper() + text[1:]


def parse_target(target: str) -> tuple[str, object]:
    if target == "=":
        return ("default", None)
    if "/" in target:
        prefix, rest = target.split("/", 1)
        if prefix not in TARGET_PREFIXES:
            return ("error", f"unknown twin prefix '{prefix}/'")
        if not CLASS_METHOD_RE.match(rest):
            return ("error", f"invalid twin target '{target}'")
        cls, method = rest.split(".", 1)
        return ("ok", (prefix, cls, method))
    if not CLASS_METHOD_RE.match(target):
        return ("error", f"invalid twin target '{target}'")
    cls, method = target.split(".", 1)
    return ("ok", ("unit", cls, method))


def load_list(root: Path, errors: Errors) -> dict | None:
    rel = "java-tests/list.tsv"
    text = read_text(root / rel, errors, rel)
    if text is None:
        return None
    commit = None
    classes: dict[str, dict] = {}
    tests: dict[str, dict] = {}
    order_keys: list[str] = []
    data_rows = 0
    for lineno, line in enumerate(text.splitlines(), 1):
        if line.startswith("#"):
            if line.startswith("# commit "):
                value = line[len("# commit "):]
                if commit is not None:
                    errors.add(rel, f"line {lineno}: more than one '# commit' header", "keep one header line")
                commit = value
            continue
        if line == "":
            errors.add(rel, f"line {lineno}: empty line", "remove the empty line")
            continue
        data_rows += 1
        fields = line.split("\t")
        kind = fields[0]
        if kind == "class":
            if len(fields) != 3:
                key = fields[1] if len(fields) > 1 and fields[1] else f"{rel}:{lineno}"
                errors.add(key, f"line {lineno}: class row has {len(fields)} fields, expected 3", "write class<TAB>class key<TAB>hash")
                continue
            _, class_key, class_hash = fields
            if any(value == "" or value.strip() == "" for value in (class_key, class_hash)):
                errors.add(class_key or f"{rel}:{lineno}", f"line {lineno}: empty value in class row", "fill every field")
                continue
            if parse_class_key(class_key) is None:
                errors.add(class_key, f"line {lineno}: malformed class key", "use <module>:<package>.<Class>")
                continue
            if class_key in classes:
                errors.add(class_key, f"line {lineno}: class key appears twice", "keep one class row")
                continue
            classes[class_key] = {"line": lineno}
            order_keys.append(class_key)
        elif kind == "test":
            if len(fields) != 5:
                key = fields[1] if len(fields) > 1 and fields[1] else f"{rel}:{lineno}"
                errors.add(key, f"line {lineno}: test row has {len(fields)} fields, expected 5", "write test<TAB>test key<TAB>cases<TAB>source<TAB>hash")
                continue
            _, test_key, cases_text, source, test_hash = fields
            if any(value == "" or value.strip() == "" for value in (test_key, cases_text, source, test_hash)):
                errors.add(test_key or f"{rel}:{lineno}", f"line {lineno}: empty value in test row", "fill every field")
                continue
            if not DIGITS_RE.match(cases_text) or int(cases_text) < 1:
                errors.add(test_key, f"line {lineno}: cases '{cases_text}' is not a positive integer", "write the number of cases")
                continue
            parsed = parse_key(test_key)
            if parsed is None or parsed[0] != "test":
                errors.add(test_key, f"line {lineno}: malformed test key", "use <class key>#<method>")
                continue
            _, module, package, cls, method, class_key = parsed
            if test_key in tests:
                errors.add(test_key, f"line {lineno}: test key appears twice", "keep one test row")
                continue
            tests[test_key] = {
                "cases": int(cases_text),
                "source": source,
                "class_key": class_key,
                "method": method,
                "line": lineno,
                "module": module,
                "package": package,
                "class": cls,
            }
            order_keys.append(test_key)
        else:
            errors.add(fields[0] or f"{rel}:{lineno}", f"line {lineno}: unknown row kind '{kind}'", "use class or test")
    if order_keys != sorted(order_keys):
        errors.add(rel, "rows are not sorted by key", "sort rows by key in ordinal order")
    for test_key, test in tests.items():
        if test["class_key"] not in classes:
            errors.add(test_key, "test has no class row in list.tsv", "add the class row before its tests")
    if data_rows == 0 or not tests:
        errors.add(rel, "the list is empty", "generate list.tsv with at least one test")
    if commit is None:
        errors.add(rel, "missing '# commit <sha>' header", "add the header line")
    elif not HEX40_RE.match(commit):
        errors.add(rel, f"header commit '{commit}' is not 40 lowercase hex", "write the Java commit hash")
    return {"commit": commit, "classes": classes, "tests": tests, "order": order_keys}


def load_parts(root: Path, errors: Errors) -> dict | None:
    rel = "java-tests/parts.tsv"
    text = read_text(root / rel, errors, rel)
    if text is None:
        return None
    parts: dict[str, dict] = {}
    order: list[str] = []
    for lineno, line in enumerate(text.splitlines(), 1):
        if line.startswith("#"):
            continue
        if line == "":
            errors.add(rel, f"line {lineno}: empty line", "remove the empty line")
            continue
        fields = line.split("\t")
        if len(fields) != 3:
            key = fields[0] if fields and fields[0] else f"{rel}:{lineno}"
            errors.add(key, f"line {lineno}: row has {len(fields)} fields, expected 3", "write part<TAB>open|finished<TAB>description")
            continue
        part, state, description = fields
        if any(value == "" or value.strip() == "" for value in (part, state, description)):
            errors.add(part or f"{rel}:{lineno}", f"line {lineno}: empty value in part row", "fill every field")
            continue
        if part in parts:
            errors.add(part, f"line {lineno}: part appears twice", "keep one row per part")
            continue
        if state not in ("open", "finished"):
            errors.add(part, f"line {lineno}: state '{state}' is not open or finished", "use open or finished")
        parts[part] = {"state": state, "description": description, "line": lineno}
        order.append(part)
    if order != sorted(order):
        errors.add(rel, "rows are not sorted by part", "sort rows by part in ordinal order")
    return parts


def load_map(root: Path, errors: Errors) -> tuple[list[dict], dict[str, dict]] | None:
    map_dir = root / "java-tests" / "map"
    if not map_dir.is_dir():
        errors.add("java-tests/map", "no map file", "create java-tests/map/<module>.<package>.tsv")
        return None
    files = sorted(
        (path for path in map_dir.iterdir() if path.is_file() and path.name.endswith(".tsv")),
        key=lambda path: path.name,
    )
    if not files:
        errors.add("java-tests/map", "no map file", "create java-tests/map/<module>.<package>.tsv")
        return None
    rows: list[dict] = []
    rows_by_key: dict[str, dict] = {}
    for path in files:
        rel = f"java-tests/map/{path.name}"
        stem = path.name[:-4]
        file_module = file_package = None
        if "." not in stem:
            errors.add(rel, "malformed map file name", "name the file <module>.<package>.tsv")
        else:
            module, package = stem.split(".", 1)
            if not module or not package or any(segment == "" for segment in package.split(".")):
                errors.add(rel, "malformed map file name", "name the file <module>.<package>.tsv")
            else:
                file_module, file_package = module, package
        text = read_text(path, errors, rel)
        if text is None:
            continue
        data_lines = 0
        file_keys: list[str] = []
        for lineno, line in enumerate(text.splitlines(), 1):
            if line.startswith("#"):
                continue
            if line == "":
                errors.add(f"{rel}:{lineno}", f"line {lineno}: empty line", "remove the empty line")
                continue
            data_lines += 1
            fields = line.split("\t")
            key = fields[0] if fields else ""
            key_for_error = key if key else f"{rel}:{lineno}"
            file_keys.append(key)
            if len(fields) < 2:
                errors.add(key_for_error, f"{rel}:{lineno}: row has {len(fields)} fields, expected key and kind", "write key<TAB>kind<TAB>...")
                continue
            if any(value == "" or value.strip() == "" for value in fields):
                errors.add(key_for_error, f"{rel}:{lineno}: empty value in row", "fill every field or remove the row")
                continue
            kind = fields[1]
            if kind not in ("part", "difference", "twin"):
                errors.add(key_for_error, f"{rel}:{lineno}: unknown kind '{kind}'", "use part, difference or twin")
                continue
            parsed = parse_key(key)
            if parsed is None:
                errors.add(key_for_error, f"{rel}:{lineno}: malformed key '{key}'", "use a class, package or test key")
                continue
            is_test_key = parsed[0] == "test"
            row: dict = {
                "key": key,
                "kind": kind,
                "file": rel,
                "line": lineno,
                "is_test_key": is_test_key,
                "parsed": parsed,
            }
            ok = True
            if kind == "part":
                if len(fields) != 3:
                    errors.add(key, f"{rel}:{lineno}: part row has {len(fields)} fields, expected 3", "write key<TAB>part<TAB>part name")
                    ok = False
                else:
                    row["part"] = fields[2]
            elif kind == "difference":
                if not is_test_key:
                    # Under a class or a package a new Java test would disappear without a word.
                    errors.add(key, f"{rel}:{lineno}: difference row must use a test key", "give each test its own row")
                    ok = False
                if len(fields) != 3:
                    errors.add(key, f"{rel}:{lineno}: difference row has {len(fields)} fields, expected 3", "write key<TAB>difference<TAB>reason")
                    ok = False
                else:
                    row["reason"] = fields[2]
            elif kind == "twin":
                if not is_test_key:
                    errors.add(key, f"{rel}:{lineno}: twin row must use a test key", "use <class key>#<method>")
                    ok = False
                if len(fields) not in (3, 5):
                    errors.add(key, f"{rel}:{lineno}: twin row has {len(fields)} fields, expected 3 or 5", "write key<TAB>twin<TAB>target[<TAB>cases left out<TAB>reason]")
                    ok = False
                elif is_test_key:
                    row["target"] = fields[2]
                    if len(fields) == 5:
                        if not DIGITS_RE.match(fields[3]):
                            errors.add(key, f"{rel}:{lineno}: cases left out '{fields[3]}' is not a number", "write the number of cases left out")
                            ok = False
                        else:
                            row["left_out"] = int(fields[3])
                            row["reason"] = fields[4]
                    else:
                        row["left_out"] = 0
                        row["reason"] = None
            if not ok:
                continue
            if file_module is not None:
                if is_test_key:
                    class_key = parsed[5]
                    module, rest = class_key.split(":", 1)
                    prefix = file_package + "."
                    belongs = (
                        module == file_module
                        and rest.startswith(prefix)
                        and rest[len(prefix):] != ""
                        and "." not in rest[len(prefix):]
                    )
                else:
                    module, rest = key.split(":", 1)
                    belongs = (
                        module == file_module
                        and (
                            rest == file_package
                            or (
                                rest.startswith(file_package + ".")
                                and rest[len(file_package) + 1:] != ""
                                and "." not in rest[len(file_package) + 1:]
                            )
                        )
                    )
                if not belongs:
                    errors.add(key, f"{rel}:{lineno}: key belongs to another package than the file '{path.name}'", "move the row to the file of its own package or fix the key")
            if key in rows_by_key:
                previous = rows_by_key[key]
                errors.add(key, f"{rel}:{lineno}: key appears twice (first at {previous['file']}:{previous['line']})", "keep one row per key")
                continue
            rows_by_key[key] = row
            rows.append(row)
        if data_lines == 0:
            errors.add(rel, "file has no row", "add at least one row or remove the file")
        if file_keys != sorted(file_keys):
            errors.add(rel, "rows are not sorted by key", "sort rows by key in ordinal order")
    return rows, rows_by_key


def check_later_markers(root: Path, parts: dict | None, errors: Errors) -> None:
    if parts is None:
        return
    src = root / "src"
    if not src.is_dir():
        return
    for path in sorted(src.rglob("*.cs")):
        rel = path.relative_to(root).as_posix()
        text = read_text(path, errors, rel)
        if text is None:
            continue
        for lineno, line in enumerate(text.splitlines(), 1):
            for match in LATER_RE.finditer(line):
                part = match.group(1).strip()
                if part not in parts:
                    errors.add(
                        f"{rel}:{lineno}",
                        f"line {lineno}: marker '// later ({part}):' names part '{part}' which is not in parts.tsv",
                        "name a part from parts.tsv",
                    )
                elif parts[part]["state"] == "finished":
                    errors.add(
                        f"{rel}:{lineno}",
                        f"line {lineno}: marker '// later ({part}):' names part '{part}' which is finished",
                        "finish the work or name an open part",
                    )


def cmd_rules(root: Path, errors: Errors) -> dict[str, int]:
    list_info = load_list(root, errors)
    parts = load_parts(root, errors)
    loaded = load_map(root, errors)
    rows, rows_by_key = loaded if loaded is not None else ([], {})
    check_later_markers(root, parts, errors)

    if list_info is not None:
        reference_path = root / "java-reference.json"
        reference_text = read_text(reference_path, errors, "java-reference.json")
        if reference_text is not None:
            try:
                reference = json.loads(reference_text)
            except json.JSONDecodeError as exc:
                errors.add("java-reference.json", f"cannot parse JSON: {exc}", "fix the JSON file")
                reference = None
            if reference is not None:
                reference_commit = reference.get("commit") if isinstance(reference, dict) else None
                if not isinstance(reference_commit, str):
                    errors.add("java-reference.json", "missing string 'commit'", "add the Java commit hash")
                elif list_info["commit"] is not None and list_info["commit"] != reference_commit:
                    errors.add(
                        "java-tests/list.tsv",
                        f"header commit '{list_info['commit']}' does not equal java-reference.json commit '{reference_commit}'",
                        "regenerate list.tsv for the pinned Java commit",
                    )

    tests = list_info["tests"] if list_info is not None else {}
    classes = list_info["classes"] if list_info is not None else {}
    tests_under_class: dict[str, list[str]] = {}
    tests_under_package: dict[str, list[str]] = {}
    for test_key, test in tests.items():
        tests_under_class.setdefault(test["class_key"], []).append(test_key)
        tests_under_package.setdefault(package_key_of_test(test), []).append(test_key)

    for row in rows:
        key = row["key"]
        if list_info is None:
            row["key_type"] = None
            continue
        if row["is_test_key"]:
            if key in tests:
                row["key_type"] = "test"
            else:
                row["key_type"] = None
                errors.add(key, f"{row['file']}:{row['line']}: key matches nothing in list.tsv", "fix the key or add the test to list.tsv")
        elif key in classes:
            row["key_type"] = "class"
        elif key in tests_under_package:
            row["key_type"] = "package"
            own_file = f"{key.replace(':', '.', 1)}.tsv"
            if row["file"] != f"java-tests/map/{own_file}":
                errors.add(
                    key,
                    f"{row['file']}:{row['line']}: package row belongs to another package file, '{own_file}'",
                    "move the row to that file",
                )
        else:
            row["key_type"] = None
            errors.add(key, f"{row['file']}:{row['line']}: key matches nothing in list.tsv", "fix the key or add the test to list.tsv")

    winning: dict[str, dict] = {}
    if list_info is not None:
        for test_key, test in tests.items():
            class_key = test["class_key"]
            package_key = package_key_of_test(test)
            row = rows_by_key.get(test_key) or rows_by_key.get(class_key) or rows_by_key.get(package_key)
            if row is None:
                errors.add(test_key, "test is not covered by any map row", "add a part, difference or twin row for the test, its class or its package")
            else:
                winning[test_key] = row

    def tests_for_row(row: dict) -> list[str]:
        key_type = row.get("key_type")
        if key_type == "test":
            return [row["key"]] if row["key"] in tests else []
        if key_type == "class":
            return tests_under_class.get(row["key"], [])
        if key_type == "package":
            return tests_under_package.get(row["key"], [])
        return []

    def covered_count(row: dict) -> int:
        return sum(1 for test_key in tests_for_row(row) if winning.get(test_key) is row)

    for row in rows:
        if row.get("key_type") in ("class", "package"):
            test_keys = tests_for_row(row)
            if any(package_key_of_test(tests[test_key]) in METHOD_BY_METHOD for test_key in test_keys):
                errors.add(row["key"], f"{row['file']}:{row['line']}: this package is mapped method by method", "give each test method its own row")
            if not test_keys:
                errors.add(row["key"], f"{row['file']}:{row['line']}: row matches no test in list.tsv", "remove the row")
            elif all(winning.get(test_key) is not row for test_key in test_keys):
                errors.add(
                    row["key"],
                    f"{row['file']}:{row['line']}: row is redundant, all {len(test_keys)} test(s) it applies to are covered by more specific rows",
                    "remove the row",
                )

    for row in rows:
        if row["kind"] == "part":
            part = row["part"]
            if parts is None:
                continue
            if part not in parts:
                errors.add(row["key"], f"{row['file']}:{row['line']}: part '{part}' does not exist in parts.tsv", "add the part to parts.tsv or fix the part name")
            elif parts[part]["state"] != "open":
                count = covered_count(row)
                state = parts[part]["state"]
                if state == "finished":
                    errors.add(row["key"], f"{row['file']}:{row['line']}: part '{part}' is finished, {count} test(s) wait for it", "reopen the part or move the row to an open part")
                else:
                    errors.add(row["key"], f"{row['file']}:{row['line']}: part '{part}' is not open (state '{state}'), {count} test(s) wait for it", "fix the part state")
        elif row["kind"] == "difference":
            reason = row.get("reason", "")
            if len(reason) < 10:
                errors.add(row["key"], f"{row['file']}:{row['line']}: reason must be at least 10 characters", "explain the difference in at least 10 characters")

    resolved_targets: dict[tuple[str, str, str], list[str]] = {}
    for row in rows:
        if row["kind"] != "twin":
            continue
        target = row["target"]
        status, value = parse_target(target)
        if status == "error":
            errors.add(row["key"], f"{row['file']}:{row['line']}: {value}", f"use {TARGET_FORMS}")
            continue
        if row["reason"] is not None:
            if list_info is not None and row["key"] in tests:
                cases = tests[row["key"]]["cases"]
                if not (1 <= row["left_out"] <= cases - 1):
                    errors.add(row["key"], f"{row['file']}:{row['line']}: cases left out {row['left_out']} must be between 1 and {cases - 1}", "fix cases left out")
            if len(row["reason"]) < 10:
                errors.add(row["key"], f"{row['file']}:{row['line']}: reason must be at least 10 characters", "explain the cases left out in at least 10 characters")
        if status == "default":
            if row["is_test_key"] and list_info is not None and row["key"] in tests:
                test = tests[row["key"]]
                resolved = ("unit", test["class"], upper_first(test["method"]))
            else:
                resolved = None
        else:
            resolved = value
        if resolved is not None:
            resolved_targets.setdefault(resolved, []).append(row["key"])

    for (project, cls, method), keys in resolved_targets.items():
        if len(keys) > 1:
            errors.add(
                f"{project}:{cls}.{method}",
                f"two Java tests share one twin target: {', '.join(sorted(keys))}",
                "give each Java test its own target or =",
            )

    counts = {"twin": 0, "part": 0, "difference": 0}
    for test_key in tests:
        row = winning.get(test_key)
        if row is not None:
            counts[row["kind"]] += 1
    return counts


def cmd_run(root: Path, project: str, report_path: Path, errors: Errors) -> None:
    list_info = load_list(root, errors)
    parts = load_parts(root, errors)
    loaded = load_map(root, errors)
    rows, _ = loaded if loaded is not None else ([], {})
    tests = list_info["tests"] if list_info is not None else {}

    twins: list[tuple[str, str, str, int | None]] = []
    for row in rows:
        if row["kind"] != "twin":
            continue
        key = row["key"]
        if list_info is not None and key not in tests:
            errors.add(key, f"{row['file']}:{row['line']}: key matches nothing in list.tsv", "fix the key or add the test to list.tsv")
            continue
        status, value = parse_target(row["target"])
        if status == "error":
            errors.add(key, f"{row['file']}:{row['line']}: {value}", f"use {TARGET_FORMS}")
            continue
        cases = tests[key]["cases"] if key in tests else None
        if row["reason"] is not None:
            if cases is not None and not (1 <= row["left_out"] <= cases - 1):
                errors.add(key, f"{row['file']}:{row['line']}: cases left out {row['left_out']} must be between 1 and {cases - 1}", "fix cases left out")
                continue
            if len(row["reason"]) < 10:
                errors.add(key, f"{row['file']}:{row['line']}: reason must be at least 10 characters", "explain the cases left out in at least 10 characters")
                continue
        if status == "default":
            if key not in tests:
                continue
            test = tests[key]
            twin_project, cls, method = "unit", test["class"], upper_first(test["method"])
        else:
            twin_project, cls, method = value
        if twin_project != project:
            continue
        expected = (cases - row["left_out"]) if cases is not None else None
        twins.append((key, cls, method, expected))

    report_key = str(report_path)
    try:
        tree = ET.parse(report_path)
    except OSError as exc:
        errors.add(report_key, f"cannot read report: {exc.strerror or exc}", "pass the path of the xUnit.net XML report")
        return
    except ET.ParseError as exc:
        errors.add(report_key, f"cannot parse XML: {exc}", "pass a valid xUnit.net v2+ XML report")
        return
    root_element = tree.getroot()
    if root_element.tag != "assemblies":
        errors.add(report_key, f"root element is <{root_element.tag}>, expected <assemblies>", "pass an xUnit.net v2+ XML report")
        return
    assemblies = root_element.findall("assembly")
    if len(assemblies) != 1:
        errors.add(report_key, f"report has {len(assemblies)} assemblies, expected exactly one", "run one test project per report")
        return
    assembly = assemblies[0]
    assembly_name = assembly.get("name")
    if not assembly_name:
        errors.add(report_key, "assembly has no name", "pass an xUnit.net v2+ XML report")
    else:
        base = assembly_name.replace("\\", "/").rsplit("/", 1)[-1]
        for suffix in (".dll", ".exe"):
            if base.lower().endswith(suffix):
                base = base[: -len(suffix)]
                break
        expected_assembly = PROJECTS[project]
        if base != expected_assembly:
            errors.add(report_key, f"assembly '{base}' does not fit project '{project}' (expected '{expected_assembly}')", "run the test project that matches the command argument")

    test_elements = assembly.findall(".//test")
    if not test_elements:
        errors.add(report_key, "report has no tests", "run the tests and pass the generated report")
        return
    report_tests: list[dict] = []
    for element in test_elements:
        name = element.get("name")
        test_type = element.get("type")
        method = element.get("method")
        result = element.get("result")
        if not name or not test_type or not method or not result:
            errors.add(name or report_key, "test result is missing name, type, method or result", "use an xUnit.net v2+ XML report")
            continue
        reason_element = element.find("reason")
        reason = None
        if reason_element is not None:
            reason = "".join(reason_element.itertext())
        elif element.get("reason") is not None:
            reason = element.get("reason")
        report_tests.append({
            "name": name,
            "type": test_type,
            "method": method,
            "result": result,
            "reason": reason,
        })

    for test in report_tests:
        result = test["result"]
        if result == "NotRun":
            errors.add(test["name"], "test result is NotRun (explicit test)", "remove Explicit = true or run the test explicitly")
        elif result == "Skip":
            reason = test["reason"]
            if reason is None or not reason.startswith("waits for "):
                errors.add(test["name"], f"skip reason {reason!r} is not 'waits for <part>'", "skip with 'waits for <part>' naming an open part")
            else:
                part = reason[len("waits for "):]
                if parts is None or part not in parts:
                    errors.add(test["name"], f"skip reason names unknown part '{part}'", "use a part from parts.tsv")
                elif parts[part]["state"] != "open":
                    errors.add(test["name"], f"skip reason names part '{part}' which is {parts[part]['state']}", "finish the test or use an open part")
        elif result not in ("Pass", "Fail"):
            errors.add(test["name"], f"unknown result '{result}'", "use an xUnit.net v2+ XML report")

    for key, cls, method, expected in twins:
        types_for_simple = {test["type"] for test in report_tests if simple_name(test["type"]) == cls}
        if len(types_for_simple) > 1:
            errors.add(
                key,
                f"simple class name '{cls}' stands for {len(types_for_simple)} types: {', '.join(sorted(types_for_simple))}",
                "rename one test class so simple names are unique",
            )
            continue
        matching = [test for test in report_tests if simple_name(test["type"]) == cls and test["method"] == method]
        if not matching:
            errors.add(key, f"no result for {cls}.{method} in the report", "run the test or fix the twin target")
            continue
        for test in matching:
            if test["result"] != "Pass":
                errors.add(test["name"], f"twin result is {test['result']}, expected Pass", "make the test pass")
        if expected is not None and len(matching) != expected:
            errors.add(key, f"expected {expected} result(s) for {cls}.{method} (Java cases minus cases left out), found {len(matching)}", "fix the test cases or the twin row")


def cmd_parts(root: Path, errors: Errors) -> None:
    parts = load_parts(root, errors)
    if errors.emit():
        sys.exit(1)
    assert parts is not None
    open_parts = sorted(part for part, info in parts.items() if info["state"] == "open")
    if open_parts:
        for part in open_parts:
            print(f"{part}\topen\t{parts[part]['description']}", file=sys.stderr)
        sys.exit(1)


def usage(message: str | None = None) -> None:
    if message:
        print(f"usage error: {message}", file=sys.stderr)
    print(
        "usage: java-test-map.py [--root <dir>] rules | run <unit|scenario|timing|compat> <report.xml> | parts --require-finished",
        file=sys.stderr,
    )
    sys.exit(2)


def main() -> None:
    args = sys.argv[1:]
    root: Path | None = None
    rest: list[str] = []
    index = 0
    while index < len(args):
        arg = args[index]
        if arg == "--root":
            if index + 1 >= len(args):
                usage("--root needs a directory")
            root = Path(args[index + 1])
            index += 2
            continue
        if arg.startswith("--root="):
            root = Path(arg.split("=", 1)[1])
            index += 1
            continue
        rest.append(arg)
        index += 1
    if root is None:
        root = Path(__file__).resolve().parent.parent
    root = root.resolve()
    if not rest:
        usage()
    command = rest[0]
    if command == "rules":
        if len(rest) != 1:
            usage("rules takes no arguments")
        errors = Errors()
        counts = cmd_rules(root, errors)
        if errors.emit():
            sys.exit(1)
        print(f"twin={counts['twin']} part={counts['part']} difference={counts['difference']}")
    elif command == "run":
        if len(rest) != 3:
            usage("run needs <unit|scenario|timing|compat> <report.xml>")
        project = rest[1]
        if project not in PROJECTS:
            usage(f"unknown project '{project}' (expected unit, scenario, timing or compat)")
        errors = Errors()
        cmd_run(root, project, Path(rest[2]), errors)
        if errors.emit():
            sys.exit(1)
    elif command == "parts":
        if rest[1:] != ["--require-finished"]:
            usage("parts needs --require-finished")
        errors = Errors()
        cmd_parts(root, errors)
    else:
        usage(f"unknown command '{command}'")


if __name__ == "__main__":
    main()
