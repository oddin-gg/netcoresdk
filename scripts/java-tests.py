#!/usr/bin/env python3
"""Lists and checks the JUnit tests of the Java reference repository."""

import difflib
import hashlib
import json
import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
COUNTED_PATH = os.path.join(ROOT, "java-tests", "counted.tsv")
LIST_PATH = os.path.join(ROOT, "java-tests", "list.tsv")
REFERENCE_PATH = os.path.join(ROOT, "java-reference.json")

TEST_ANNOTATIONS = {"Test", "ParameterizedTest"}
OTHER_TEST_ANNOTATIONS = {"RepeatedTest", "TestFactory", "TestTemplate"}
COUNTED_TEST_ANNOTATIONS = TEST_ANNOTATIONS | OTHER_TEST_ANNOTATIONS
SOURCE_ANNOTATIONS = {
    "ValueSource",
    "CsvSource",
    "EnumSource",
    "NullSource",
    "EmptySource",
    "NullAndEmptySource",
    "MethodSource",
}
FORBIDDEN_EXACT = {
    "Nested",
    "ArgumentsSource",
    "CsvFileSource",
    "FieldSource",
} | OTHER_TEST_ANNOTATIONS
# The attributes that are known; any other asks for a manual count.
SOURCE_ATTRS = {
    "CsvSource": {"value", "textBlock", "nullValues"},
    "EnumSource": {"value", "names", "mode"},
}
MODIFIERS = {
    "public",
    "protected",
    "private",
    "static",
    "final",
    "abstract",
    "synchronized",
    "native",
    "strictfp",
    "default",
    "transient",
    "volatile",
    "sealed",
}


class ScriptError(Exception):
    pass


def fail(message):
    raise ScriptError(message)


class Token:
    __slots__ = ("kind", "text", "start", "end")

    def __init__(self, kind, text, start, end):
        self.kind = kind
        self.text = text
        self.start = start
        self.end = end


class Annotation:
    __slots__ = ("name", "simple", "args", "start", "end", "raw")

    def __init__(self, name, args, start, end, raw):
        self.name = name
        self.simple = name.split(".")[-1]
        self.args = args
        self.start = start
        self.end = end
        self.raw = raw


class Method:
    __slots__ = ("anns", "mods", "name", "start", "end", "body_open", "body_close", "params")

    def __init__(self, anns, mods, name, start, end, body_open, body_close, params):
        self.anns = anns
        self.mods = mods
        self.name = name
        self.start = start
        self.end = end
        self.body_open = body_open
        self.body_close = body_close
        self.params = params


class TypeDecl:
    __slots__ = (
        "kind",
        "name",
        "mods",
        "anns",
        "extends",
        "body_open",
        "body_close",
        "start",
        "end",
        "nested",
        "methods",
        "nested_types",
        "constants",
        "outer",
    )

    def __init__(self, kind, name, mods, anns, extends, body_open, body_close, start, end, nested, outer):
        self.kind = kind
        self.name = name
        self.mods = mods
        self.anns = anns
        self.extends = extends
        self.body_open = body_open
        self.body_close = body_close
        self.start = start
        self.end = end
        self.nested = nested
        self.methods = []
        self.nested_types = []
        self.constants = []
        self.outer = outer


class EnumInfo:
    __slots__ = ("qname", "simple", "package", "outer", "constants", "text")

    def __init__(self, qname, simple, package, outer, constants, text):
        self.qname = qname
        self.simple = simple
        self.package = package
        self.outer = outer
        self.constants = constants
        self.text = text


def is_forbidden_simple(name):
    return name in FORBIDDEN_EXACT or name.startswith("Disabled") or name.startswith("Enabled")


def is_test_path(path):
    if any(part == "target" for part in path.split("/")):
        return False
    return re.match(r"^[^/]+/src/test/java/.+\.java$", path) is not None


def tokenize(src, kotlin=False):
    tokens = []
    i = 0
    n = len(src)
    while i < n:
        c = src[i]
        if c.isspace():
            i += 1
            continue
        if c == "/" and i + 1 < n and src[i + 1] == "/":
            j = src.find("\n", i + 2)
            i = n if j < 0 else j + 1
            continue
        if c == "/" and i + 1 < n and src[i + 1] == "*":
            j = src.find("*/", i + 2)
            if j < 0:
                fail("unterminated block comment")
            i = j + 2
            continue
        if c == '"':
            if src.startswith('"""', i):
                j = i + 3
                while j < n:
                    if not kotlin and src[j] == "\\":
                        j += 2
                        continue
                    if src.startswith('"""', j):
                        j += 3
                        break
                    j += 1
                else:
                    fail("unterminated text block")
                tokens.append(Token("textblock", src[i:j], i, j))
                i = j
                continue
            j = i + 1
            while j < n:
                if not kotlin and src[j] == "\\":
                    j += 2
                    continue
                if src[j] == '"':
                    j += 1
                    break
                if not kotlin and src[j] == "\n":
                    fail("unterminated string")
                j += 1
            else:
                fail("unterminated string")
            tokens.append(Token("str", src[i:j], i, j))
            i = j
            continue
        if c == "'":
            j = i + 1
            while j < n:
                if not kotlin and src[j] == "\\":
                    j += 2
                    continue
                if src[j] == "'":
                    j += 1
                    break
                if not kotlin and src[j] == "\n":
                    fail("unterminated char literal")
                j += 1
            else:
                fail("unterminated char literal")
            tokens.append(Token("char", src[i:j], i, j))
            i = j
            continue
        if c.isalpha() or c == "_" or c == "$" or ord(c) > 127:
            j = i + 1
            while j < n and (src[j].isalnum() or src[j] in "_$" or ord(src[j]) > 127):
                j += 1
            tokens.append(Token("id", src[i:j], i, j))
            i = j
            continue
        if c.isdigit():
            j = i + 1
            while j < n and (src[j].isalnum() or src[j] in "._"):
                j += 1
            tokens.append(Token("num", src[i:j], i, j))
            i = j
            continue
        tokens.append(Token("punct", c, i, i + 1))
        i += 1
    return tokens


def tokens_text_list(src, toks):
    out = []
    prev_end = None
    for t in toks:
        if prev_end is not None and src[prev_end:t.start]:
            out.append(" ")
        out.append(t.text)
        prev_end = t.end
    return "".join(out)


def tokens_text(src, tokens, i0, i1):
    return tokens_text_list(src, tokens[i0:i1])


def collapse_ws(s):
    return re.sub(r"\s+", " ", s).strip()


def sha12(s):
    return hashlib.sha256(s.encode("utf-8")).hexdigest()[:12]


def match_delim(tokens, i):
    open_ch = tokens[i].text
    close_ch = {"(": ")", "{": "}", "[": "]"}.get(open_ch)
    if close_ch is None:
        fail("internal error: not a delimiter")
    depth = 0
    for j in range(i, len(tokens)):
        t = tokens[j].text
        if t == open_ch:
            depth += 1
        elif t == close_ch:
            depth -= 1
            if depth == 0:
                return j
    if open_ch == "{":
        fail("unbalanced braces")
    fail("unbalanced " + open_ch)


def check_braces(tokens, path):
    depth = 0
    for t in tokens:
        if t.text == "{":
            depth += 1
        elif t.text == "}":
            depth -= 1
            if depth < 0:
                fail("unbalanced braces in " + path)
    if depth != 0:
        fail("unbalanced braces in " + path)


def parse_annotation(tokens, i, src=None):
    n = len(tokens)
    if i >= n or tokens[i].text != "@":
        fail("internal error: annotation does not start with @")
    j = i + 1
    if j >= n or tokens[j].kind != "id":
        fail("bad annotation")
    parts = [tokens[j].text]
    j += 1
    while j + 1 < n and tokens[j].text == "." and tokens[j + 1].kind == "id":
        parts.append(tokens[j + 1].text)
        j += 2
    name = ".".join(parts)
    args = None
    if j < n and tokens[j].text == "(":
        close = match_delim(tokens, j)
        args = tokens[j + 1:close]
        j = close + 1
    raw = tokens_text(src, tokens, i, j) if src is not None else ""
    return Annotation(name, args, i, j, raw), j


def split_args(args):
    if not args:
        return []
    parts = []
    cur = []
    depth = 0
    for t in args:
        if t.text in "([{":
            depth += 1
        elif t.text in ")]}":
            depth -= 1
        if t.text == "," and depth == 0:
            parts.append(cur)
            cur = []
        else:
            cur.append(t)
    if cur:
        parts.append(cur)
    return [p for p in parts if p]


def parse_named_args(args):
    result = []
    for part in split_args(args):
        depth = 0
        eq = None
        for idx, t in enumerate(part):
            if t.text in "([{":
                depth += 1
            elif t.text in ")]}":
                depth -= 1
            elif t.text == "=" and depth == 0:
                eq = idx
                break
        if eq is not None and eq == 1 and part[0].kind == "id":
            result.append((part[0].text, part[eq + 1:]))
        else:
            result.append((None, part))
    return result


def java_unescape(s):
    out = []
    i = 0
    n = len(s)
    while i < n:
        c = s[i]
        if c == "\\" and i + 1 < n:
            nxt = s[i + 1]
            if nxt == "n":
                out.append("\n")
                i += 2
            elif nxt == "t":
                out.append("\t")
                i += 2
            elif nxt == "r":
                out.append("\r")
                i += 2
            elif nxt == '"':
                out.append('"')
                i += 2
            elif nxt == "'":
                out.append("'")
                i += 2
            elif nxt == "\\":
                out.append("\\")
                i += 2
            elif nxt == "s":
                out.append(" ")
                i += 2
            elif nxt == "\n":
                i += 2
            elif nxt == "\r" and i + 2 < n and s[i + 2] == "\n":
                i += 3
            else:
                out.append(nxt)
                i += 2
        else:
            out.append(c)
            i += 1
    return "".join(out)


def literal_string(tokens):
    if len(tokens) == 1 and tokens[0].kind in ("str", "textblock"):
        tok = tokens[0]
        if tok.kind == "str":
            return java_unescape(tok.text[1:-1])
        inner = tok.text[3:-3]
        if "\n" in inner:
            first, rest = inner.split("\n", 1)
            if first.strip() == "":
                inner = rest
        return java_unescape(inner)
    return None


def array_elements(value_tokens):
    if not value_tokens:
        return None
    if value_tokens[0].text == "{" and value_tokens[-1].text == "}":
        # Find the matching close of the first brace to be sure it spans all tokens.
        depth = 0
        for idx, t in enumerate(value_tokens):
            if t.text == "{":
                depth += 1
            elif t.text == "}":
                depth -= 1
                if depth == 0:
                    if idx != len(value_tokens) - 1:
                        return None
                    break
        return split_args(value_tokens[1:-1])
    return None


def parse_enum_constants(tokens, body_open, body_close):
    consts = []
    j = body_open + 1
    while j < body_close:
        t = tokens[j]
        if t.text == ";":
            return consts, j + 1
        if t.text == "@":
            _, j = parse_annotation(tokens, j)
            continue
        if t.kind == "id":
            consts.append(t.text)
            j += 1
            depth = 0
            while j < body_close:
                tt = tokens[j].text
                if tt in "([{":
                    depth += 1
                elif tt in ")]}":
                    depth -= 1
                elif tt == ";" and depth == 0:
                    return consts, j + 1
                elif tt == "," and depth == 0:
                    j += 1
                    break
                j += 1
            continue
        if t.text == ",":
            j += 1
            continue
        j += 1
    return consts, body_close


def extract_package(tokens):
    depth = 0
    for i, t in enumerate(tokens):
        if t.text == "{":
            depth += 1
        elif t.text == "}":
            depth -= 1
        elif depth == 0 and t.text == "package":
            j = i + 1
            parts = []
            while j < len(tokens) and tokens[j].text != ";":
                if tokens[j].kind == "id":
                    parts.append(tokens[j].text)
                j += 1
            return ".".join(parts)
    return ""


def extract_extends(tokens, start, end):
    res = []
    i = start
    angle = 0
    while i < end:
        t = tokens[i].text
        if t == "<":
            angle += 1
            i += 1
            continue
        if t == ">":
            angle = max(0, angle - 1)
            i += 1
            continue
        if angle == 0 and t == "extends":
            i += 1
            while i < end:
                if tokens[i].text in ("implements", "permits"):
                    break
                if tokens[i].kind == "id":
                    parts = [tokens[i].text]
                    i += 1
                    while i + 1 < end and tokens[i].text == "." and tokens[i + 1].kind == "id":
                        parts.append(tokens[i + 1].text)
                        i += 2
                    res.append(".".join(parts))
                    if i < end and tokens[i].text == "<":
                        d = 1
                        i += 1
                        while i < end and d:
                            if tokens[i].text == "<":
                                d += 1
                            elif tokens[i].text == ">":
                                d -= 1
                            i += 1
                    continue
                i += 1
            break
        i += 1
    return res


def count_test_annotations(tokens):
    count = 0
    i = 0
    n = len(tokens)
    while i < n:
        if tokens[i].text == "@" and i + 1 < n and tokens[i + 1].kind == "id":
            j = i + 1
            parts = [tokens[j].text]
            j += 1
            while j + 1 < n and tokens[j].text == "." and tokens[j + 1].kind == "id":
                parts.append(tokens[j + 1].text)
                j += 2
            if parts[-1] in COUNTED_TEST_ANNOTATIONS:
                count += 1
        i += 1
    return count


class GlobalScan:
    __slots__ = ("enums", "annotation_decls", "extends_pairs")

    def __init__(self):
        self.enums = []
        self.annotation_decls = []
        self.extends_pairs = []


def scan_java_global(path, src, tokens):
    package = extract_package(tokens)
    info = GlobalScan()
    stack = []
    pending_anns = []
    last_boundary = -1
    i = 0
    n = len(tokens)
    while i < n:
        while stack and i > stack[-1][1]:
            stack.pop()
        t = tokens[i]
        if t.text in (";", "{", "}"):
            pending_anns = []
            last_boundary = i
            i += 1
            continue
        if t.text == "@":
            if i + 1 < n and tokens[i + 1].text == "interface":
                if i + 2 < n and tokens[i + 2].kind == "id":
                    name = tokens[i + 2].text
                    info.annotation_decls.append((name, list(pending_anns)))
                    j = i + 3
                    while j < n and tokens[j].text != "{":
                        j += 1
                    if j < n:
                        close = match_delim(tokens, j)
                        stack.append((name, close))
                    pending_anns = []
                    i = i + 3
                    continue
            ann, j = parse_annotation(tokens, i, src)
            pending_anns.append(ann.simple)
            i = j
            continue
        if (
            t.kind == "id"
            and t.text in ("class", "interface", "enum", "record")
            and i + 1 < n
            and tokens[i + 1].kind == "id"
            and (i == 0 or tokens[i - 1].text != ".")
        ):
            kind = t.text
            name = tokens[i + 1].text
            j = i + 2
            while j < n and tokens[j].text != "{":
                j += 1
            if j < n:
                close = match_delim(tokens, j)
                outer = [s[0] for s in stack]
                qname = ".".join(([package] if package else []) + outer + [name])
                if kind == "enum":
                    consts, _ = parse_enum_constants(tokens, j, close)
                    start_tok = last_boundary + 1
                    text = tokens_text(src, tokens, start_tok, close + 1)
                    info.enums.append(EnumInfo(qname, name, package, outer, consts, text))
                if kind == "class":
                    for ext in extract_extends(tokens, i + 2, j):
                        info.extends_pairs.append((qname, ext))
                stack.append((name, close))
                pending_anns = []
                i = j
                continue
        i += 1
    return info


def parse_type_decl(tokens, kw_i, anns, mods, src, path, module, package, outer_names, nested, decl_start, custom_anns):
    n = len(tokens)
    if tokens[kw_i].text == "@" and kw_i + 1 < n and tokens[kw_i + 1].text == "interface":
        kind = "annotation"
        if kw_i + 2 >= n or tokens[kw_i + 2].kind != "id":
            fail("bad annotation type declaration in " + path)
        name = tokens[kw_i + 2].text
        j = kw_i + 3
    else:
        kind = tokens[kw_i].text
        if kw_i + 1 >= n or tokens[kw_i + 1].kind != "id":
            fail("bad type declaration in " + path)
        name = tokens[kw_i + 1].text
        j = kw_i + 2
    full_name = ".".join(outer_names + [name])
    class_key = module + ":" + (package + "." if package else "") + full_name
    for ann in anns:
        if ann.simple in TEST_ANNOTATIONS:
            fail("test annotation @" + ann.simple + " on type " + class_key + " is not attached to a method")
        if is_forbidden_simple(ann.simple):
            fail("unsupported annotation @" + ann.simple + " on type " + class_key)
        if ann.simple in SOURCE_ANNOTATIONS:
            fail("source annotation @" + ann.simple + " on type " + class_key)
        if ann.simple in custom_anns:
            fail("custom test annotation @" + ann.simple + " on type " + class_key)
    if j < n and tokens[j].text == "<":
        depth = 1
        j += 1
        while j < n and depth:
            if tokens[j].text == "<":
                depth += 1
            elif tokens[j].text == ">":
                depth -= 1
            j += 1
    extends = []
    if j < n and tokens[j].text == "extends":
        extends = extract_extends(tokens, j, n)
    while j < n and tokens[j].text != "{":
        j += 1
    if j >= n:
        fail("unbalanced braces in " + path)
    body_open = j
    body_close = match_delim(tokens, j)
    decl = TypeDecl(kind, name, mods, anns, extends, body_open, body_close, decl_start, body_close, nested, outer_names)
    if kind == "enum":
        consts, member_start = parse_enum_constants(tokens, body_open, body_close)
        decl.constants = consts
    else:
        member_start = body_open + 1

    def check_member_anns(member_anns, what):
        for ann in member_anns:
            if ann.simple in TEST_ANNOTATIONS:
                fail("test annotation @" + ann.simple + " on " + what + " in " + class_key + " is not attached to a method")
            if is_forbidden_simple(ann.simple):
                fail("unsupported annotation @" + ann.simple + " on " + what + " in " + class_key)
            if ann.simple in SOURCE_ANNOTATIONS:
                fail("source annotation @" + ann.simple + " on " + what + " in " + class_key)
            if ann.simple in custom_anns:
                fail("custom test annotation @" + ann.simple + " on " + what + " in " + class_key)

    j = member_start
    while j < body_close:
        if tokens[j].text == ";":
            j += 1
            continue
        member_start_idx = j
        m_anns = []
        m_mods = []
        while j < body_close:
            t = tokens[j]
            if t.text == "@" and j + 1 < body_close and tokens[j + 1].text == "interface":
                break
            if t.text == "@":
                ann, j2 = parse_annotation(tokens, j, src)
                m_anns.append(ann)
                j = j2
                continue
            if t.kind == "id" and t.text in MODIFIERS:
                m_mods.append(t.text)
                j += 1
                continue
            if t.text == "non" and j + 2 < body_close and tokens[j + 1].text == "-" and tokens[j + 2].text == "sealed":
                m_mods.append("non-sealed")
                j += 3
                continue
            break
        if j >= body_close:
            break
        t = tokens[j]
        if (t.text == "@" and j + 1 < body_close and tokens[j + 1].text == "interface") or (
            t.kind == "id" and t.text in ("class", "interface", "enum", "record")
        ):
            nested_decl, j2 = parse_type_decl(
                tokens, j, m_anns, m_mods, src, path, module, package, outer_names + [name], True, member_start_idx, custom_anns
            )
            decl.nested_types.append(nested_decl)
            j = j2
            continue
        if t.text == "{":
            check_member_anns(m_anns, "an initializer block")
            close = match_delim(tokens, j)
            j = close + 1
            continue
        k = j
        paren = None
        while k < body_close:
            tk = tokens[k].text
            if tk == "@" and k + 1 < body_close and tokens[k + 1].text != "interface":
                _, k2 = parse_annotation(tokens, k, src)
                k = k2
                continue
            if tk == "(":
                paren = k
                break
            if tk in ("=", ";", "{"):
                break
            k += 1
        if paren is not None:
            close_paren = match_delim(tokens, paren)
            name_tok = tokens[paren - 1] if paren - 1 >= j else None
            mname = name_tok.text if (name_tok is not None and name_tok.kind == "id") else ""
            m = close_paren + 1
            while m < body_close and tokens[m].text not in ("{", ";"):
                m += 1
            if m >= body_close:
                fail("unbalanced braces in " + path)
            if tokens[m].text == ";":
                body_open_m = None
                body_close_m = None
                member_end = m
                next_j = m + 1
            else:
                body_open_m = m
                body_close_m = match_delim(tokens, m)
                member_end = body_close_m
                next_j = body_close_m + 1
            decl.methods.append(
                Method(m_anns, m_mods, mname, member_start_idx, member_end, body_open_m, body_close_m, tokens[paren:close_paren + 1])
            )
            j = next_j
        else:
            check_member_anns(m_anns, "a field")
            m = j
            depth = 0
            while m < body_close:
                tm = tokens[m].text
                if tm in ("(", "[", "{"):
                    depth += 1
                elif tm in (")", "]", "}"):
                    depth -= 1
                elif tm == ";" and depth == 0:
                    break
                m += 1
            j = m + 1
    return decl, body_close + 1


def parse_test_file(module, package, path, src, tokens, custom_anns):
    n = len(tokens)
    i = 0
    package = ""
    package_ranges = []
    top_types = []
    pending_anns = []
    pending_mods = []
    decl_start = 0
    while i < n:
        t = tokens[i]
        if t.text == ";":
            i += 1
            pending_anns = []
            pending_mods = []
            decl_start = i
            continue
        if t.text == "@" and i + 1 < n and tokens[i + 1].text == "interface":
            decl, i = parse_type_decl(
                tokens, i, pending_anns, pending_mods, src, path, module, package, [], False, decl_start, custom_anns
            )
            top_types.append(decl)
            pending_anns = []
            pending_mods = []
            decl_start = i
            continue
        if t.text == "@":
            ann, j = parse_annotation(tokens, i, src)
            pending_anns.append(ann)
            i = j
            continue
        if t.text == "package":
            start = i
            j = i + 1
            parts = []
            while j < n and tokens[j].text != ";":
                if tokens[j].kind == "id":
                    parts.append(tokens[j].text)
                j += 1
            package = ".".join(parts)
            package_ranges.append((start, min(j + 1, n)))
            i = j + 1
            pending_anns = []
            pending_mods = []
            decl_start = i
            continue
        if t.text == "import":
            j = i + 1
            while j < n and tokens[j].text != ";":
                j += 1
            i = j + 1
            pending_anns = []
            pending_mods = []
            decl_start = i
            continue
        if t.kind == "id" and t.text in MODIFIERS:
            pending_mods.append(t.text)
            i += 1
            continue
        if t.kind == "id" and t.text in ("class", "interface", "enum", "record"):
            decl, i = parse_type_decl(
                tokens, i, pending_anns, pending_mods, src, path, module, package, [], False, decl_start, custom_anns
            )
            top_types.append(decl)
            pending_anns = []
            pending_mods = []
            decl_start = i
            continue
        i += 1
    return package, package_ranges, top_types


def is_tracked(ann, custom_anns):
    return (
        ann.simple in TEST_ANNOTATIONS
        or ann.simple in SOURCE_ANNOTATIONS
        or is_forbidden_simple(ann.simple)
        or ann.simple in custom_anns
    )


class TestRow:
    __slots__ = ("class_key", "test_key", "cases", "source", "hash")

    def __init__(self, class_key, test_key, cases, source, test_hash):
        self.class_key = class_key
        self.test_key = test_key
        self.cases = cases
        self.source = source
        self.hash = test_hash


class ClassRecord:
    __slots__ = ("class_key", "simple_name", "qname", "tests", "class_hash")

    def __init__(self, class_key, simple_name, qname):
        self.class_key = class_key
        self.simple_name = simple_name
        self.qname = qname
        self.tests = []
        self.class_hash = None


def count_csv_textblock(text):
    count = 0
    for line in text.splitlines():
        s = line.strip()
        if not s or s.startswith("#"):
            continue
        count += 1
    return count


def is_class_literal(tokens):
    if not tokens:
        return False
    joined = "".join(t.text for t in tokens)
    return re.match(r"^[A-Za-z_$][A-Za-z0-9_$]*(\.[A-Za-z_$][A-Za-z0-9_$]*)*\.class$", joined) is not None


def enum_ref_from_tokens(tokens):
    if len(tokens) < 3 or tokens[-1].text != "class" or tokens[-2].text != ".":
        return None
    body = tokens[:-2]
    parts = []
    expect_id = True
    for t in body:
        if expect_id:
            if t.kind != "id":
                return None
            parts.append(t.text)
            expect_id = False
        else:
            if t.text != ".":
                return None
            expect_id = True
    if expect_id or not parts:
        return None
    return ".".join(parts)


def resolve_enum(ref, enums):
    if "." in ref:
        return [e for e in enums if e.qname == ref or e.qname.endswith("." + ref)]
    return [e for e in enums if e.simple == ref]


def parse_method_sources(ann, test_key, method_name, current_class_qname, current_class_simple, file_class_names, all_methods, path):
    if ann.args is None or not split_args(ann.args):
        names = [method_name]
    else:
        named = parse_named_args(ann.args)
        value_tokens = None
        for name, vt in named:
            if name == "value" or (name is None and value_tokens is None):
                value_tokens = vt
        if value_tokens is None:
            names = [method_name]
        else:
            elems = array_elements(value_tokens)
            if elems is not None:
                parts = elems
            else:
                parts = [value_tokens]
            names = []
            for part in parts:
                s = literal_string(part)
                if s is None:
                    fail("MethodSource provider of " + test_key + " is not a string literal")
                names.append(s)
    providers = []
    for s in names:
        if "#" in s:
            cls_part, mname = s.split("#", 1)
        else:
            cls_part, mname = None, s
        if cls_part is not None:
            if cls_part not in file_class_names and cls_part not in (current_class_simple, current_class_qname):
                fail("MethodSource provider " + s + " in another file for " + test_key)
        matches = [
            m
            for m in all_methods
            if m.name == mname and not any(a.simple in TEST_ANNOTATIONS for a in m.anns)
        ]
        if not matches:
            fail("MethodSource provider " + s + " not found in " + path + " for " + test_key)
        if len(matches) > 1:
            fail("MethodSource provider " + s + " found twice in " + path + " for " + test_key)
        providers.append(matches[0])
    return providers


def evaluate_sources(
    sources,
    test_key,
    method_name,
    current_class_qname,
    current_class_simple,
    file_class_names,
    all_methods,
    enums,
    path,
):
    total = 0
    uncountable = False
    provider_methods = []
    enum_texts = []
    for ann in sources:
        simple = ann.simple
        if simple in SOURCE_ATTRS:
            attrs = {name for name, _ in parse_named_args(ann.args) if name is not None}
            if attrs - SOURCE_ATTRS[simple]:
                uncountable = True
        if simple == "NullSource" or simple == "EmptySource":
            total += 1
        elif simple == "NullAndEmptySource":
            total += 2
        elif simple == "MethodSource":
            uncountable = True
            provider_methods += parse_method_sources(
                ann,
                test_key,
                method_name,
                current_class_qname,
                current_class_simple,
                file_class_names,
                all_methods,
                path,
            )
        elif simple == "ValueSource":
            named = parse_named_args(ann.args)
            named_only = [(n, v) for n, v in named if n is not None]
            if len(named_only) != 1:
                uncountable = True
                continue
            _, vt = named_only[0]
            elems = array_elements(vt)
            if elems is not None:
                total += len(elems)
            elif len(vt) == 1 and (vt[0].kind in ("str", "char", "num") or vt[0].text in ("true", "false")):
                total += 1
            elif len(vt) == 2 and vt[0].text == "-" and vt[1].kind == "num":
                total += 1
            elif is_class_literal(vt):
                total += 1
            else:
                uncountable = True
        elif simple == "CsvSource":
            named = parse_named_args(ann.args)
            textblock_val = None
            value_val = None
            for name, vt in named:
                if name == "textBlock":
                    textblock_val = vt
                elif name == "value":
                    value_val = vt
                elif name is None and value_val is None:
                    value_val = vt
            if textblock_val is not None:
                s = literal_string(textblock_val)
                if s is None:
                    uncountable = True
                else:
                    total += count_csv_textblock(s)
            elif value_val is not None:
                elems = array_elements(value_val)
                if elems is not None:
                    total += len(elems)
                elif literal_string(value_val) is not None:
                    total += 1
                else:
                    uncountable = True
            else:
                uncountable = True
        elif simple == "EnumSource":
            named = parse_named_args(ann.args)
            value_tokens = None
            names_tokens = None
            mode_tokens = None
            for name, vt in named:
                if name == "value" or (name is None and value_tokens is None):
                    value_tokens = vt
                elif name == "names":
                    names_tokens = vt
                elif name == "mode":
                    mode_tokens = vt
            if value_tokens is None:
                fail("EnumSource of " + test_key + " names no enum class")
            ref = enum_ref_from_tokens(value_tokens)
            if ref is None:
                fail("EnumSource of " + test_key + " names no enum class")
            candidates = resolve_enum(ref, enums)
            if not candidates:
                fail("enum " + ref + " not found for " + test_key)
            if len(candidates) > 1:
                fail("enum " + ref + " found twice for " + test_key)
            enum = candidates[0]
            enum_texts.append(enum.text)
            mode = "INCLUDE"
            if mode_tokens is not None:
                ids = [t.text for t in mode_tokens if t.kind == "id"]
                if not ids:
                    fail("unsupported EnumSource mode for " + test_key)
                mode = ids[-1]
                if mode not in ("INCLUDE", "EXCLUDE"):
                    fail("unsupported EnumSource mode " + mode + " for " + test_key)
            names = None
            names_bad = False
            if names_tokens is not None:
                elems = array_elements(names_tokens)
                if elems is not None:
                    names = []
                    for e in elems:
                        s = literal_string(e)
                        if s is None:
                            names_bad = True
                            break
                        names.append(s)
                else:
                    s = literal_string(names_tokens)
                    if s is None:
                        names_bad = True
                    else:
                        names = [s]
            if names_bad:
                uncountable = True
                continue
            consts = enum.constants
            if names is None:
                total += len(consts)
            else:
                for n in names:
                    if n not in consts:
                        fail("enum constant " + n + " not found in " + enum.simple + " for " + test_key)
                if mode == "INCLUDE":
                    total += len(names)
                else:
                    total += len(consts) - len(names)
        else:
            uncountable = True
    return total, uncountable, provider_methods, enum_texts


def collect_file_tests(module, package, path, src, tokens, top_types, custom_anns, enums, counted, used_counted):
    file_text = tokens_text_list(src, tokens)
    all_methods = []
    file_class_names = set()

    def flatten(decl, outer_names):
        qname = ".".join(([package] if package else []) + outer_names + [decl.name])
        file_class_names.add(decl.name)
        file_class_names.add(qname)
        for m in decl.methods:
            all_methods.append(m)
        for nt in decl.nested_types:
            flatten(nt, outer_names + [decl.name])

    for d in top_types:
        flatten(d, [])

    consumed_starts = set()
    consumed_test_anns = 0
    test_method_ranges = []
    class_records = []
    test_rows = []

    def process_type(decl, outer_names, nested):
        nonlocal consumed_test_anns
        class_key = module + ":" + (package + "." if package else "") + ".".join(outer_names + [decl.name])
        class_simple = decl.name
        class_qname = ".".join(([package] if package else []) + outer_names + [decl.name])
        if nested:
            for m in decl.methods:
                for ann in m.anns:
                    if ann.simple in TEST_ANNOTATIONS:
                        fail("test method " + class_key + "#" + m.name + " in a nested type")
            for nt in decl.nested_types:
                process_type(nt, outer_names + [decl.name], True)
            return
        is_abstract = decl.kind == "interface" or "abstract" in decl.mods
        seen_test_names = set()
        record = ClassRecord(class_key, class_simple, class_qname)
        for m in decl.methods:
            test_anns = [a for a in m.anns if a.simple in TEST_ANNOTATIONS]
            forbidden = [a for a in m.anns if is_forbidden_simple(a.simple)]
            custom = [a for a in m.anns if a.simple in custom_anns]
            sources = [a for a in m.anns if a.simple in SOURCE_ANNOTATIONS]
            test_key = class_key + "#" + m.name
            if forbidden:
                fail("unsupported annotation @" + forbidden[0].simple + " on " + test_key)
            if custom:
                fail("custom test annotation @" + custom[0].simple + " on " + test_key)
            if test_anns:
                if len(test_anns) > 1:
                    fail("duplicate test annotation on " + test_key)
                if is_abstract:
                    fail("test method " + test_key + " in an abstract class or interface")
                if m.body_open is None:
                    fail("test method " + test_key + " has no body")
                if m.name in seen_test_names:
                    fail("two test methods named " + m.name + " in " + class_key)
                seen_test_names.add(m.name)
                t_ann = test_anns[0]
                providers = []
                enum_texts = []
                if t_ann.simple == "ParameterizedTest":
                    if not sources:
                        fail("parameterized test " + test_key + " has no source")
                    total, uncountable, providers, enum_texts = evaluate_sources(
                        sources,
                        test_key,
                        m.name,
                        class_qname,
                        class_simple,
                        file_class_names,
                        all_methods,
                        enums,
                        path,
                    )
                    if uncountable:
                        fingerprint = sha12("\n".join([file_text] + enum_texts))
                        entry = counted.get(test_key)
                        if entry is None or entry[1] != fingerprint:
                            fail("count again: " + test_key + ", hash " + fingerprint)
                        cases = entry[0]
                        used_counted.add(test_key)
                    else:
                        cases = total
                        if cases < 1:
                            fail("test " + test_key + " has no cases")
                    source_text = " ".join(collapse_ws(a.raw) for a in sources)
                else:
                    if sources:
                        fail("source annotation @" + sources[0].simple + " on non-parameterized test " + test_key)
                    cases = 1
                    source_text = "-"
                method_text = tokens_text(src, tokens, m.start, m.end + 1)
                hash_input = method_text
                for pm in providers:
                    hash_input += "\n" + tokens_text(src, tokens, pm.start, pm.end + 1)
                for et in enum_texts:
                    hash_input += "\n" + et
                test_hash = sha12(hash_input)
                for a in m.anns:
                    if is_tracked(a, custom_anns):
                        consumed_starts.add(a.start)
                consumed_test_anns += 1
                row = TestRow(class_key, test_key, cases, source_text, test_hash)
                record.tests.append(row)
                test_rows.append(row)
                test_method_ranges.append((m.start, m.end))
            else:
                if sources:
                    fail("source annotation @" + sources[0].simple + " on " + test_key + " is not attached to a parameterized test")
        if record.tests:
            class_records.append(record)
        for nt in decl.nested_types:
            process_type(nt, outer_names + [decl.name], True)

    for d in top_types:
        process_type(d, [], False)
    return class_records, test_rows, consumed_starts, consumed_test_anns, test_method_ranges


def find_tracked_annotations(tokens, custom_anns):
    occ = []
    i = 0
    n = len(tokens)
    while i < n:
        if tokens[i].text == "@" and i + 1 < n and tokens[i + 1].kind == "id":
            j = i + 1
            parts = [tokens[j].text]
            j += 1
            while j + 1 < n and tokens[j].text == "." and tokens[j + 1].kind == "id":
                parts.append(tokens[j + 1].text)
                j += 2
            simple = parts[-1]
            if (
                simple in TEST_ANNOTATIONS
                or simple in SOURCE_ANNOTATIONS
                or is_forbidden_simple(simple)
                or simple in custom_anns
            ):
                occ.append((simple, i))
        i += 1
    return occ


def load_counted(path):
    if not os.path.exists(path):
        return {}
    res = {}
    with open(path, encoding="utf-8") as f:
        for lineno, line in enumerate(f, 1):
            line = line.rstrip("\n")
            if not line or line.startswith("#"):
                continue
            parts = line.split("\t")
            if len(parts) != 3:
                fail("counted.tsv line " + str(lineno) + ": expected 3 fields")
            key, cases_s, hash_s = parts
            try:
                cases = int(cases_s)
            except ValueError:
                fail("counted.tsv line " + str(lineno) + ": bad case count")
            if cases < 1:
                fail("counted.tsv line " + str(lineno) + ": case count must be at least 1")
            if key in res:
                fail("counted.tsv duplicate key " + key)
            res[key] = (cases, hash_s)
    return res


def git_run(repo_dir, args):
    p = subprocess.run(["git", "-C", repo_dir] + args, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    if p.returncode != 0:
        msg = p.stderr.decode("utf-8", "replace").strip()
        fail("git " + " ".join(args) + " failed: " + msg)
    return p.stdout


def resolve_commit(repo_dir, commit_arg):
    if commit_arg:
        out = git_run(repo_dir, ["rev-parse", "--verify", commit_arg + "^{commit}"])
    else:
        out = git_run(repo_dir, ["rev-parse", "HEAD"])
    return out.decode("utf-8", "replace").strip()


def ls_tree(repo_dir, commit):
    out = git_run(repo_dir, ["ls-tree", "-r", "-z", commit])
    entries = []
    for item in out.split(b"\0"):
        if not item:
            continue
        meta, path_b = item.split(b"\t", 1)
        parts = meta.decode("utf-8", "replace").split()
        if len(parts) >= 3 and parts[1] == "blob":
            entries.append((path_b.decode("utf-8"), parts[2]))
    return entries


def cat_batch(repo_dir, shas):
    unique = []
    seen = set()
    for sha in shas:
        if sha not in seen:
            seen.add(sha)
            unique.append(sha)
    if not unique:
        return {}
    p = subprocess.Popen(
        ["git", "-C", repo_dir, "cat-file", "--batch"],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    out, errout = p.communicate(("\n".join(unique) + "\n").encode("utf-8"))
    if p.returncode != 0:
        fail("git cat-file --batch failed: " + errout.decode("utf-8", "replace").strip())
    res = {}
    pos = 0
    for sha in unique:
        nl = out.find(b"\n", pos)
        if nl < 0:
            fail("git cat-file --batch: truncated output")
        header = out[pos:nl].decode("utf-8", "replace")
        pos = nl + 1
        parts = header.split()
        if len(parts) >= 3 and parts[1] == "blob":
            size = int(parts[2])
            content = out[pos:pos + size]
            pos += size
            if out[pos:pos + 1] == b"\n":
                pos += 1
            res[sha] = content
        else:
            res[sha] = None
    return res


def build_list_from_commit(repo_dir, commit):
    entries = ls_tree(repo_dir, commit)
    all_java = [(p, sha) for p, sha in entries if p.endswith(".java")]
    all_kt = [(p, sha) for p, sha in entries if p.endswith(".kt")]
    contents = cat_batch(repo_dir, [sha for p, sha in all_java + all_kt])
    enums = []
    custom_anns = set()
    extends_pairs = []
    test_ann_counts = {}
    test_file_data = {}
    for p, sha in sorted(all_java):
        raw = contents.get(sha)
        if raw is None:
            fail("missing blob for " + p)
        src = raw.decode("utf-8")
        tokens = tokenize(src)
        check_braces(tokens, p)
        info = scan_java_global(p, src, tokens)
        enums.extend(info.enums)
        for name, meta in info.annotation_decls:
            if any(m in TEST_ANNOTATIONS for m in meta):
                custom_anns.add(name)
        extends_pairs.extend(info.extends_pairs)
        test_ann_counts[p] = count_test_annotations(tokens)
        if is_test_path(p):
            test_file_data[p] = (src, tokens)
    for p, sha in sorted(all_kt):
        raw = contents.get(sha)
        if raw is None:
            fail("missing blob for " + p)
        src = raw.decode("utf-8")
        tokens = tokenize(src, kotlin=True)
        test_ann_counts[p] = count_test_annotations(tokens)
    counted = load_counted(COUNTED_PATH)
    used_counted = set()
    class_records_by_key = {}
    all_class_records = []
    consumed_test_anns_by_file = {}
    for p in sorted(test_file_data):
        src, tokens = test_file_data[p]
        module = p.split("/")[0]
        package, pkg_ranges, top_types = parse_test_file(module, "", p, src, tokens, custom_anns)
        class_records, test_rows, consumed_starts, consumed_test_anns, test_method_ranges = collect_file_tests(
            module, package, p, src, tokens, top_types, custom_anns, enums, counted, used_counted
        )
        occ = find_tracked_annotations(tokens, custom_anns)
        for simple, start in occ:
            if start not in consumed_starts:
                fail("annotation @" + simple + " in " + p + " is not attached to a test method")
        removed = set()
        for a, b in pkg_ranges:
            for idx in range(a, b):
                removed.add(idx)
        for a, b in test_method_ranges:
            for idx in range(a, b + 1):
                removed.add(idx)
        remaining = [t for idx, t in enumerate(tokens) if idx not in removed]
        class_hash = sha12(tokens_text_list(src, remaining))
        for cr in class_records:
            if cr.class_key in class_records_by_key:
                fail("duplicate class key " + cr.class_key)
            cr.class_hash = class_hash
            class_records_by_key[cr.class_key] = cr
        all_class_records.extend(class_records)
        consumed_test_anns_by_file[p] = consumed_test_anns
    for key in sorted(counted):
        if key not in used_counted:
            fail("counted.tsv entry " + key + " is not needed")
    for p, sha in sorted(all_java):
        total = test_ann_counts.get(p, 0)
        if is_test_path(p):
            consumed = consumed_test_anns_by_file.get(p, 0)
            if total != consumed:
                fail("test annotation in " + p + " does not belong to a test row")
        else:
            if total > 0:
                fail("test annotation in " + p + " does not belong to a test row")
    for p, sha in sorted(all_kt):
        if test_ann_counts.get(p, 0) > 0:
            fail("test annotation in " + p + " does not belong to a test row")
    test_class_simple = {cr.simple_name for cr in all_class_records}
    for sub_qname, super_name in extends_pairs:
        super_simple = super_name.split(".")[-1]
        if super_simple in test_class_simple:
            fail("class " + sub_qname + " extends test class " + super_name)
    rows = []
    for cr in all_class_records:
        rows.append((cr.class_key, "class\t" + cr.class_key + "\t" + cr.class_hash))
        for tr in cr.tests:
            rows.append(
                (tr.test_key, "test\t" + tr.test_key + "\t" + str(tr.cases) + "\t" + tr.source + "\t" + tr.hash)
            )
    rows.sort(key=lambda x: x[0])
    lines = ["# commit " + commit] + [line for _, line in rows]
    return "\n".join(lines) + "\n"


def write_atomic(path, content):
    directory = os.path.dirname(os.path.abspath(path))
    if not os.path.isdir(directory):
        fail("output directory does not exist: " + directory)
    tmp = os.path.join(directory, "." + os.path.basename(path) + ".tmp." + str(os.getpid()))
    try:
        with open(tmp, "w", encoding="utf-8", newline="\n") as f:
            f.write(content)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp, path)
    except OSError as e:
        try:
            os.unlink(tmp)
        except OSError:
            pass
        fail("cannot write " + path + ": " + str(e))


def parse_list_file(path):
    classes = {}
    tests = {}
    try:
        with open(path, encoding="utf-8") as f:
            lines = f.read().splitlines()
    except OSError as e:
        fail("cannot read " + path + ": " + str(e))
    for lineno, line in enumerate(lines, 1):
        if not line or line.startswith("#"):
            continue
        parts = line.split("\t")
        if parts[0] == "class" and len(parts) == 3:
            classes[parts[1]] = parts[2]
        elif parts[0] == "test" and len(parts) == 5:
            tests[parts[1]] = (parts[2], parts[3], parts[4])
        else:
            fail(path + " line " + str(lineno) + ": bad line")
    return classes, tests


def cmd_list(args):
    if not args:
        fail("usage: java-tests.py list <java repo dir> [--commit <sha>] [--out <file>]")
    repo_dir = args[0]
    commit_arg = None
    out = None
    i = 1
    while i < len(args):
        if args[i] == "--commit":
            i += 1
            if i >= len(args):
                fail("--commit needs a value")
            commit_arg = args[i]
        elif args[i] == "--out":
            i += 1
            if i >= len(args):
                fail("--out needs a value")
            out = args[i]
        else:
            fail("unknown argument " + args[i])
        i += 1
    commit = resolve_commit(repo_dir, commit_arg)
    content = build_list_from_commit(repo_dir, commit)
    if out is None or out == "-":
        sys.stdout.write(content)
    else:
        write_atomic(out, content)
    return 0


def cmd_check(args):
    if len(args) != 1:
        fail("usage: java-tests.py check <java repo dir>")
    repo_dir = args[0]
    head = resolve_commit(repo_dir, None)
    try:
        with open(REFERENCE_PATH, encoding="utf-8") as f:
            ref = json.load(f).get("commit")
    except (OSError, ValueError) as e:
        fail("cannot read java-reference.json: " + str(e))
    if head != ref:
        print("HEAD " + head + " does not match java-reference.json commit " + str(ref))
        return 1
    content = build_list_from_commit(repo_dir, head)
    if not os.path.exists(LIST_PATH):
        fail("java-tests/list.tsv not found")
    with open(LIST_PATH, encoding="utf-8") as f:
        existing = f.read()
    if existing == content:
        return 0
    print("list differs:")
    diff_lines = list(
        difflib.unified_diff(
            existing.splitlines(), content.splitlines(), fromfile="java-tests/list.tsv", tofile="generated", lineterm=""
        )
    )
    for line in diff_lines[:50]:
        print(line)
    return 1


def cmd_diff(args):
    if len(args) != 2:
        fail("usage: java-tests.py diff <old list> <new list>")
    old_classes, old_tests = parse_list_file(args[0])
    new_classes, new_tests = parse_list_file(args[1])
    new_keys = sorted(set(new_tests) - set(old_tests))
    removed_keys = sorted(set(old_tests) - set(new_tests))
    changed = []
    for k in sorted(set(old_tests) & set(new_tests)):
        if old_tests[k] != new_tests[k]:
            details = []
            if old_tests[k][0] != new_tests[k][0]:
                details.append("cases " + old_tests[k][0] + " -> " + new_tests[k][0])
            if old_tests[k][1] != new_tests[k][1]:
                details.append("source " + old_tests[k][1] + " -> " + new_tests[k][1])
            if old_tests[k][2] != new_tests[k][2]:
                details.append("hash " + old_tests[k][2] + " -> " + new_tests[k][2])
            changed.append((k, "; ".join(details)))
    changed_classes = []
    for k in sorted(set(old_classes) & set(new_classes)):
        if old_classes[k] != new_classes[k]:
            changed_classes.append((k, old_classes[k] + " -> " + new_classes[k]))
    print("new tests: " + str(len(new_keys)))
    for k in new_keys:
        print("  " + k)
    print("removed tests: " + str(len(removed_keys)))
    for k in removed_keys:
        print("  " + k)
    print("changed tests: " + str(len(changed)))
    for k, d in changed:
        print("  " + k + ": " + d)
    print("changed classes: " + str(len(changed_classes)))
    for k, d in changed_classes:
        print("  " + k + ": " + d)
    return 0


def cmd_hash(args):
    if len(args) != 2:
        fail("usage: java-tests.py hash <java repo dir> <class key>")
    repo_dir, class_key = args
    commit = resolve_commit(repo_dir, None)
    entries = ls_tree(repo_dir, commit)
    by_path = {p: sha for p, sha in entries}
    if ":" not in class_key:
        fail("bad class key " + class_key)
    module, rest = class_key.split(":", 1)
    if "." in rest:
        pkg, cls = rest.rsplit(".", 1)
        rel = module + "/src/test/java/" + pkg.replace(".", "/") + "/" + cls + ".java"
    else:
        rel = module + "/src/test/java/" + rest + ".java"
    sha = by_path.get(rel)
    if sha is None:
        fail("class " + class_key + " not found")
    raw = cat_batch(repo_dir, [sha]).get(sha)
    if raw is None:
        fail("missing blob for " + rel)
    src = raw.decode("utf-8")
    tokens = tokenize(src)
    print(sha12(tokens_text_list(src, tokens)))
    return 0


def main(argv):
    if len(argv) < 2:
        print("usage: java-tests.py <list|check|diff|hash> ...", file=sys.stderr)
        return 2
    cmd = argv[1]
    try:
        if cmd == "list":
            return cmd_list(argv[2:])
        if cmd == "check":
            return cmd_check(argv[2:])
        if cmd == "diff":
            return cmd_diff(argv[2:])
        if cmd == "hash":
            return cmd_hash(argv[2:])
        fail("unknown command " + cmd)
    except ScriptError as e:
        print("error: " + str(e), file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))



