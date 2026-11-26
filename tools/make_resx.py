# Generates the app's texts from locales/app/<code>.json: src/Baton.Core/Resources/Strings.resx (English, the neutral language)
# and Strings.<code>.resx for every language whose _meta.status is "complete". A key missing from a language falls back to English.
# Checks that every key used in code exists, lists unused ones and stops on mismatched {placeholders}.
# --check writes nothing and fails when the generated files differ from locales/ (the unit tests and CI run it).
# --pseudo also writes Strings.qps-ploc.resx (English stretched by 40%, accented, in brackets) to find truncated labels;
# it is never committed or shipped.
import re, sys, pathlib, shutil
from xml.sax.saxutils import escape

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import locales_common as common

root = pathlib.Path(sys.argv[1])
check = "--check" in sys.argv
pseudo_wanted = "--pseudo" in sys.argv
resources = root / "Baton.Core" / "Resources"


def placeholders(text):
    return sorted(set(re.sub(r":[^}]*", "", m) for m in re.findall(r"\{\d+(?::[^}]*)?\}", text)))


languages = common.load(root.parent / "locales" / "app", placeholders)
english = languages[0]
S = english.texts

used = set()
for p in list(root.rglob("*.cs")) + list(root.rglob("*.xaml")):
    if "obj" in p.parts or "bin" in p.parts:
        continue
    text = p.read_text(encoding="utf-8-sig")
    used |= set(re.findall(r"(?<![\w])Strings\.([A-Za-z0-9_]+)", text)) - {"Culture", "ResourceManager"}
    used |= set(re.findall(r"\{l:Loc ([A-Za-z0-9_]+)", text))
missing = sorted(used - S.keys())
unused = sorted(S.keys() - used)
if missing:
    sys.exit("missing: " + ", ".join(missing))
if unused:
    print("unused:", ", ".join(unused))

ACCENTS = str.maketrans("aceinousyACEINOUSY", "àçéîñöüšýÀÇÉÎÑÖÜŠÝ")


def pseudo(text):
    # Placeholders, format strings ("Programs (*.exe)|*.exe") and line breaks stay as they are; the rest grows by 40%.
    if "|" in text:
        return text
    parts = re.split(r"(\{[^}]*\}|\n)", text)
    body = "".join(p if re.fullmatch(r"\{[^}]*\}|\n", p) else p.translate(ACCENTS) for p in parts)
    return "[" + body + " " + "~" * max(1, round(len(text) * 0.4)) + "]"


def resx(values):
    out = ['<?xml version="1.0" encoding="utf-8"?>', "<root>",
           '  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>',
           '  <resheader name="version"><value>2.0</value></resheader>',
           '  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>',
           '  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>']
    for k in sorted(values):
        out.append(f'  <data name="{k}" xml:space="preserve"><value>{escape(values[k])}</value></data>')
    out.append("</root>")
    return ("\n".join(out) + "\n").encode("utf-8")


expected = {resources / "Strings.resx": resx(S)}
for language in languages[1:]:
    if language.complete:
        expected[resources / f"Strings.{language.code}.resx"] = resx(common.present(language, english))
if pseudo_wanted and not check:
    expected[resources / "Strings.qps-ploc.resx"] = resx({k: pseudo(v) for k, v in S.items()})

# Generated files of a language that is not complete (any more) go away; qps-ploc belongs to --pseudo alone.
kept = {p.name for p in expected} | {"Strings.qps-ploc.resx"}
stale = [p for p in resources.glob("Strings.*.resx") if p.name not in kept]
if not pseudo_wanted and not check:
    stale.append(resources / "Strings.qps-ploc.resx")

common.apply_or_check(expected, stale, check)
common.report_missing(languages)

if not check:
    # Also the satellite assemblies built from a removed language, so no build or test keeps using it.
    gone = {p.name.split(".")[1] for p in stale}
    for folder in [d for code in gone for d in root.parent.glob(f"*/**/{code}") if "bin" in d.parts or "obj" in d.parts]:
        shutil.rmtree(folder, ignore_errors=True)
