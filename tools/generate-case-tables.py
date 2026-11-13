#!/usr/bin/env python3
"""Generate UnityGameTranslator.Core/TextShaping/CaseTables.g.cs from the Unicode Character Database.

What a LINK needs of the case of a letter: the sentence « Pas assez de [!g*0] ! » writes a term in
lower case where the term's own line is written with a capital (and the other way round), and the
first letter of a text is all that changes (analyse/edition-glossaire-conception.md: measured, 9 to
56 % of the links, never at the head of a sentence). The socle holds no case mapping on purpose —
Unicode's is not the machine's culture, nor char.ToUpper of the game's runtime — so the mod brings its
own, from the UCD, like every other Unicode fact it uses.

  Titlecase   what the FIRST letter of a text becomes when it is written as a capital: Unicode's
              titlecase (a digraph « ǆ » becomes « ǅ », not « Ǆ »), else its uppercase
  Lowercase   what the first letter becomes when it is written as a small letter — and, letter by letter,
              what a whole text becomes in small letters
  Uppercase   what a whole text becomes in capitals (« ß » gives « SS »)

Both are the UNCONDITIONAL mappings only: UnicodeData.txt's simple ones, with SpecialCasing.txt's
unconditional multi-letter ones laid over them (« ß » → « Ss »). A mapping that depends on the
language (Turkish dotted I, Lithuanian) or on the context (the final sigma) is not here, on purpose:
nothing of the mod is written for one language, and these are the answers every language shares.

Inputs: UnicodeData.txt and SpecialCasing.txt of the PINNED version below (downloaded unless a dir is
given). ⚠ Never from Python's unicodedata, which is the Unicode of the Python that runs this.

Usage:  python tools/generate-case-tables.py [dir-with-the-two-txt-files]
"""
import io
import os
import sys
import urllib.request

# ⚠ PINNED with generate-shaping-tables.py, generate-indic-tables.py and tools/generate-bidi-trie:
# one Unicode for the whole mod, moved to in all of them at once.
UCD = "https://www.unicode.org/Public/18.0.0/ucd/"
VERSION = "18.0.0"
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "UnityGameTranslator.Core",
                   "TextShaping", "CaseTables.g.cs")


def load(name, src_dir):
    if src_dir:
        path = os.path.join(src_dir, name)
        if os.path.exists(path):
            with io.open(path, encoding="utf-8") as f:
                return f.read()
    with urllib.request.urlopen(UCD + name) as r:
        return r.read().decode("utf-8")


def code_points(field):
    return [int(x, 16) for x in field.split()] if field else []


def text_of(cps):
    return "".join(chr(c) for c in cps)


def main():
    src_dir = sys.argv[1] if len(sys.argv) > 1 else None
    data = load("UnicodeData.txt", src_dir)
    special = load("SpecialCasing.txt", src_dir)

    upper, lower, title = {}, {}, {}
    first = None
    for line in data.splitlines():
        f = line.split(";")
        if len(f) < 15:
            continue
        cp = int(f[0], 16)
        # Ranges (« First> » … « Last> ») are scripts' blocks of letters with no case.
        if f[1].endswith(", First>"):
            first = cp
            continue
        if f[12]:
            upper[cp] = chr(int(f[12], 16))
        if f[13]:
            lower[cp] = chr(int(f[13], 16))
        if f[14]:
            title[cp] = chr(int(f[14], 16))

    # SpecialCasing: code; lower; title; upper; (condition;) # comment — unconditional lines only.
    for line in special.splitlines():
        body = line.split("#")[0].strip()
        if not body:
            continue
        f = [x.strip() for x in body.split(";")]
        if len(f) < 4 or (len(f) > 4 and f[4]):
            continue
        cp = int(f[0], 16)
        lo, ti, up = code_points(f[1]), code_points(f[2]), code_points(f[3])
        if lo:
            lower[cp] = text_of(lo)
        if ti:
            title[cp] = text_of(ti)
        if up:
            upper[cp] = text_of(up)

    # The first letter written as a capital: titlecase, else uppercase.
    capital = {}
    for cp in set(upper) | set(title):
        capital[cp] = title.get(cp, upper.get(cp))
    capital = {cp: v for cp, v in capital.items() if v != chr(cp)}
    lower = {cp: v for cp, v in lower.items() if v != chr(cp)}
    upper = {cp: v for cp, v in upper.items() if v != chr(cp)}

    def esc(s):
        return "".join("\\u%04X" % ord(c) if ord(c) < 0x10000 else
                       "\\U%08X" % ord(c) for c in s)

    def emit(w, name, table):
        keys = sorted(table)
        w("        public static readonly int[] %sKeys = {" % name)
        for i in range(0, len(keys), 12):
            w("            " + ", ".join("0x%X" % k for k in keys[i:i + 12]) + ",")
        w("        };")
        w("        public static readonly string[] %sValues = {" % name)
        for i in range(0, len(keys), 6):
            w("            " + ", ".join('"%s"' % esc(table[k]) for k in keys[i:i + 6]) + ",")
        w("        };")

    out = []
    w = out.append
    w("// <auto-generated>")
    w("// Generated by tools/generate-case-tables.py from the Unicode Character Database %s" % VERSION)
    w("// (UnicodeData, SpecialCasing — unconditional mappings only). Do not edit: change the generator.")
    w("// </auto-generated>")
    w("namespace UnityGameTranslator.Core.TextShaping")
    w("{")
    w("    internal static class CaseTables")
    w("    {")
    w('        public const string UnicodeVersion = "%s";' % VERSION)
    w("")
    w("        // What the first letter of a text becomes when it is written as a capital (titlecase, else uppercase).")
    emit(w, "Capital", capital)
    w("")
    w("        // What the first letter of a text becomes when it is written as a small letter.")
    emit(w, "Small", lower)
    w("")
    w("        // What a whole text is written in capitals with: the full unconditional uppercase (a text in capitals).")
    emit(w, "Upper", upper)
    w("    }")
    w("}")
    with io.open(OUT, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(out) + "\n")
    print("wrote %s: %d capitals, %d small letters, %d uppercase" % (os.path.normpath(OUT), len(capital), len(lower), len(upper)))


if __name__ == "__main__":
    main()
