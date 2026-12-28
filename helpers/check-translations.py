# SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
# SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
# SPDX-License-Identifier: MIT
"""Checks that every English document has a translation that is not stale."""

# The English documents are README.md at the root and every Markdown file below docs/. Each has a translation beside it
# for every language given: README.fr.md for the README at the root, and docs/architecture_fr-FR.md for the others.
# The first line of a translation names the English file and the SHA-256 of the text it was translated from:
#
#     <!-- translation-of: README.md sha256:<64 hex digits> -->
#
# The check fails when an English document has no translation, when a translation's first line is missing or names
# another file, when the English document changed since it was translated (the hash differs), and when a translation
# has no English document. Line endings are read as LF, so a checkout with CRLF gives the same hash.
#
#     python3 helpers/check-translations.py --language fr-FR          # check
#     python3 helpers/check-translations.py --language fr-FR --stamp docs/architecture_fr-FR.md
#
# --stamp writes the current hash into a translation's first line. Run it only after the translation was brought up to
# date with its English document: the hash is what says that it was.

import argparse
import hashlib
import re
import sys
from pathlib import Path

LANGUAGE = re.compile(r"^[a-z]{2}-[A-Z]{2}$")
TRANSLATED = re.compile(r"_[a-z]{2}-[A-Z]{2}\.md$")
TRANSLATED_README = re.compile(r"^README\.[a-z]{2}\.md$")
HEADER = re.compile(r"^<!-- translation-of: (\S+) sha256:([0-9a-f]{64}) -->$")


def english_documents(root):
    """README.md and docs/**/*.md that are not themselves translations, relative to root."""
    found = [root / "README.md"] if (root / "README.md").is_file() else []
    docs = root / "docs"
    if docs.is_dir():
        found += sorted(path for path in docs.rglob("*.md") if not TRANSLATED.search(path.name))
    return found


def translations(root):
    """Every translation below root's README and docs/."""
    found = sorted(path for path in root.glob("README.*.md") if TRANSLATED_README.match(path.name))
    docs = root / "docs"
    if docs.is_dir():
        found += sorted(path for path in docs.rglob("*.md") if TRANSLATED.search(path.name))
    return found


def translation_of(root, english, language):
    if english.parent == root:
        return english.with_name(f"{english.stem}.{language[:2]}.md")
    return english.with_name(f"{english.stem}_{language}.md")


def english_of(translation):
    if TRANSLATED_README.match(translation.name):
        return translation.with_name("README.md")
    return translation.with_name(TRANSLATED.sub(".md", translation.name))


def digest(path):
    return hashlib.sha256(path.read_bytes().replace(b"\r\n", b"\n")).hexdigest()


def header(english):
    return f"<!-- translation-of: {english.name} sha256:{digest(english)} -->"


def check(root, languages):
    problems = []
    for english in english_documents(root):
        for language in languages:
            translation = translation_of(root, english, language)
            shown = translation.relative_to(root).as_posix()
            if not translation.is_file():
                problems.append(f"{shown}: missing; translate {english.relative_to(root).as_posix()}")
                continue
            first = translation.read_text(encoding="utf-8").replace("\r\n", "\n").split("\n", 1)[0]
            match = HEADER.match(first)
            if match is None:
                problems.append(f"{shown}: the first line is not '<!-- translation-of: {english.name} sha256:... -->'")
            elif match.group(1) != english.name:
                problems.append(f"{shown}: translates {match.group(1)}, not {english.name}")
            elif match.group(2) != digest(english):
                problems.append(f"{shown}: stale; {english.relative_to(root).as_posix()} changed since it was translated")
    for translation in translations(root):
        if not english_of(translation).is_file():
            problems.append(f"{translation.relative_to(root).as_posix()}: no English document beside it")
    return problems


def stamp(root, path):
    translation = (root / path).resolve()
    english = english_of(translation)
    if translation == english or not english.is_file() or not translation.is_file():
        raise SystemExit(f"{path}: not a translation beside its English document")
    lines = translation.read_text(encoding="utf-8").replace("\r\n", "\n").split("\n")
    if HEADER.match(lines[0]):
        lines[0] = header(english)
    else:
        lines.insert(0, header(english))
    translation.write_text("\n".join(lines), encoding="utf-8", newline="\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__.strip().split("\n\n", 1)[0])
    parser.add_argument("--root", type=Path, default=Path.cwd(), help="the repository (default: the working directory)")
    parser.add_argument("--language", action="append", required=True, help="a language, such as fr-FR; repeatable")
    parser.add_argument("--stamp", metavar="TRANSLATION", help="write the current hash into this translation")
    arguments = parser.parse_args()
    for language in arguments.language:
        if not LANGUAGE.match(language):
            parser.error(f"{language} is not a language such as fr-FR")
    root = arguments.root.resolve()
    if arguments.stamp:
        stamp(root, arguments.stamp)
        return 0
    problems = check(root, arguments.language)
    for problem in problems:
        print(problem, file=sys.stderr)
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
