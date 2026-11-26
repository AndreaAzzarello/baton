# Shared by make_resx.py and make_locales.py: reads locales/<kind>/<code>.json and checks what both generators must refuse.
# Content rules (HTML, store limits, Chrome's table of codes, the 95 % coverage) live in the C# tests, not here.
import json, pathlib, re, sys

STATUSES = {"complete", "draft"}
SOURCES = {"human", "machine", "machine-reviewed"}
# en, pt-BR, zh-Hans, zh-Hans-CN is not accepted on purpose: a language tag with a script and a region is never needed here.
CODE = re.compile(r"^[a-z]{2,3}(-[A-Z][a-z]{3})?(-([A-Z]{2}|[0-9]{3}))?$")


class Language:
    def __init__(self, code, status, source, texts):
        self.code, self.status, self.source, self.texts = code, status, source, texts

    @property
    def complete(self):
        return self.status == "complete"


def _no_duplicates(pairs):
    seen = {}
    for key, value in pairs:
        if key in seen:
            raise ValueError(f"duplicate key {key!r}")
        seen[key] = value
    return seen


def load(folder: pathlib.Path, placeholders):
    """All languages of a folder; en first (the source of the keys), then the others by code. Stops on anything invalid."""
    errors = []
    languages = {}
    for path in sorted(folder.glob("*.json")):
        code = path.stem
        if not CODE.match(code):
            errors.append(f"{path.name}: the file name is not a language code like en, it, pt-BR, zh-Hans")
            continue
        try:
            data = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=_no_duplicates)
        except ValueError as problem:
            errors.append(f"{path.name}: {problem}")
            continue
        meta = data.pop("_meta", None)
        if not isinstance(meta, dict) or meta.get("status") not in STATUSES or meta.get("source") not in SOURCES:
            errors.append(f"{path.name}: _meta needs status ({'|'.join(sorted(STATUSES))}) and source ({'|'.join(sorted(SOURCES))})")
            continue
        bad = [k for k, v in data.items() if not isinstance(v, str)]
        if bad:
            errors.append(f"{path.name}: not a text: {', '.join(bad[:5])}")
            continue
        languages[code] = Language(code, meta["status"], meta["source"], data)

    english = languages.get("en")
    if english is None or not english.complete:
        errors.append("en.json must exist and be complete: it is the source of the keys")
    else:
        for code, language in languages.items():
            if code == "en":
                continue
            unknown = sorted(set(language.texts) - set(english.texts))
            if unknown:
                errors.append(f"{code}.json: keys that en.json does not have: {', '.join(unknown[:8])}")
            # Empty or blank counts as missing and is never written out: it would show a blank label instead of the English one.
            different = [k for k, v in language.texts.items()
                         if k in english.texts and v.strip() and placeholders(v) != placeholders(english.texts[k])]
            if different:
                errors.append(f"{code}.json: placeholders differ from English: {', '.join(different[:8])}")
    italian = languages.get("it")
    if italian is None or not italian.complete or any(not italian.texts.get(k, "").strip() for k in (english.texts if english else {})):
        errors.append("it.json must be complete and have every key: Italian is the author's language and always 100 %")
    if errors:
        sys.exit("locales: " + folder.as_posix() + "\n  " + "\n  ".join(errors))
    order = ["en"] + sorted(c for c in languages if c != "en")
    return [languages[c] for c in order]


def present(language: Language, english: Language):
    """The keys of English this language has with a non-blank text; the rest falls back to English at run time."""
    return {k: v for k, v in language.texts.items() if k in english.texts and v.strip()}


def report_missing(languages):
    english = languages[0]
    for language in languages[1:]:
        if not language.complete:
            continue
        missing = [k for k in english.texts if k not in present(language, english)]
        if missing:
            print(f"{language.code}: {len(missing)} missing (English is shown): {', '.join(missing[:12])}{' ...' if len(missing) > 12 else ''}")


def apply_or_check(expected: dict, stale: list, check: bool):
    """expected: {path: bytes}. Writes them (and removes the stale files), or with check=True only lists what differs."""
    different = []
    for path, body in expected.items():
        if not path.exists() or path.read_bytes() != body:
            different.append(path)
    different += [p for p in stale if p.exists()]
    if check:
        if different:
            sys.exit("generated files differ from locales/ (run the generator): " + ", ".join(p.as_posix() for p in different))
        print("generated files match locales/")
        return
    for path, body in expected.items():
        if path in different:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(body)  # bytes: LF as in the repository (.gitattributes), whatever the platform
            print(f"{len(body)} bytes -> {path}")
    for path in stale:
        if path.exists():
            path.unlink()
            print(f"removed {path} (the language is not complete)")
