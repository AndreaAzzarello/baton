# Writes extension/_locales/<code>/messages.json from locales/extension/<code>.json for every language whose _meta.status is
# "complete" (pt-BR becomes the folder pt_BR, as Chrome and Firefox want). A message missing from a language falls back to
# English through default_locale (manifest.json). --check writes nothing and fails when the generated files differ.
import json, pathlib, re, sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import locales_common as common

root = pathlib.Path(sys.argv[1])
check = "--check" in sys.argv


def placeholders(text):
    # $1, $2 … and the named $NAME$ of the WebExtensions messages
    return sorted(set(re.findall(r"\$\d+|\$[A-Za-z_][A-Za-z0-9_@]*\$", text)))


languages = common.load(root.parent / "locales" / "extension", placeholders)
english = languages[0]


def messages(language):
    data = {key: {"message": value} for key, value in common.present(language, english).items()}
    # English decides the order; json keeps the order of insertion
    data = {key: data[key] for key in english.texts if key in data}
    return (json.dumps(data, ensure_ascii=False, indent=2) + "\n").encode("utf-8")


def folder(language):
    return root / "_locales" / language.code.replace("-", "_")


expected = {folder(language) / "messages.json": messages(language) for language in languages if language.complete}
stale = [p for p in (root / "_locales").glob("*/messages.json") if p not in expected]

common.apply_or_check(expected, stale, check)
common.report_missing(languages)
if not check:
    for path in stale:
        try:
            path.parent.rmdir()  # the folder of a language that is no longer complete
        except OSError:
            pass
    print(len(english.texts), "messages")
