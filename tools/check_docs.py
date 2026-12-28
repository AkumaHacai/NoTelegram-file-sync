"""Check repository links, release metadata and the four desktop languages offline."""

import posixpath
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from urllib.parse import unquote, urlsplit

ROOT = Path(__file__).resolve().parents[1]
LANGUAGES = {"README.md", "README.ru.md", "README.fa.md", "README.zh-CN.md"}
LINK = re.compile(r"\]\(([^)\s]+)\)")
PLACEHOLDER = re.compile(r"\{\d+[^}]*\}")


def read(name):
    return (ROOT / name).read_text(encoding="utf-8-sig")


def markdown(source):
    """Keep the original line numbers, skipping fenced examples."""
    fence = None
    for number, line in enumerate(source.splitlines(), 1):
        marker = re.match(r"^ {0,3}([~`]{3,})", line)
        if marker:
            if not fence:
                fence = marker[1]
            elif marker[1].startswith(fence):
                fence = None
        elif not fence:
            yield number, line


def anchors(lines):
    ids = set()
    for _, line in lines:
        heading = re.match(r"^#{1,6}\s+(.+)$", line)
        if heading:
            slug = re.sub(r"[^\w -]", "", heading[1].strip().lower()).replace(" ", "-")
            suffix = 0
            candidate = slug
            while candidate in ids:
                suffix += 1
                candidate = f"{slug}-{suffix}"
            ids.add(candidate)
    return ids


def check_links(files, errors):
    docs = {f: list(markdown(read(f))) for f in files if f.endswith(".md")}
    headings = {f: anchors(lines) for f, lines in docs.items()}
    paths = files | {p.as_posix() for f in files for p in Path(f).parents}
    count = 0
    for name in sorted(docs):
        linked = {name}
        for number, line in docs[name]:
            for target in LINK.findall(line):
                link = urlsplit(target)
                if link.scheme or link.netloc:
                    continue
                count += 1
                path = unquote(link.path)
                if path:
                    path = posixpath.normpath(posixpath.join(posixpath.dirname(name), path))
                else:
                    path = name
                linked.add(path)
                anchor = unquote(link.fragment)
                if path not in paths:
                    errors.append(f"{name}:{number}: missing file or wrong case in {target}")
                elif anchor and path in docs and anchor not in headings[path]:
                    errors.append(f"{name}:{number}: missing heading in {target}")
        if name in LANGUAGES and LANGUAGES - linked:
            errors.append(f"{name}: missing language links {sorted(LANGUAGES - linked)}")
    if LANGUAGES - files:
        errors.append(f"Missing guides: {sorted(LANGUAGES - files)}")
    return len(docs), count


def check_product(files, errors):
    project = ET.fromstring(read("desktop/TfsDesktop.csproj"))
    version = project.findtext("PropertyGroup/Version")
    if not version or not re.fullmatch(r"\d+\.\d+\.\d+", version):
        errors.append("Expected desktop version X.Y.Z")
    manifest = ET.fromstring(read("desktop/app.manifest"))
    if manifest.find("{*}assemblyIdentity").get("version") != f"{version}.0":
        errors.append("Desktop manifest and assembly versions differ")
    workspace = read("Cargo.toml").split("[workspace.package]", 1)[-1].split("[", 1)[0]
    if not re.search(rf'^version\s*=\s*"{re.escape(version or "")}"\s*$', workspace, re.M):
        errors.append("Cargo and desktop versions differ")
    for prop in ("AssemblyTitle", "Product", "Company"):
        if project.findtext(f"PropertyGroup/{prop}") != "NoTFS":
            errors.append(f"Expected NoTFS in {prop}")

    labels = 0
    keys = set()
    lookups = []
    decorative = re.compile(r"[·•‧∙⋅●—←→]")
    for name in sorted(files):
        if (name.startswith("desktop/") and name.endswith((".cs", ".xaml"))
                and "/tests/" not in name and not name.endswith("Checks.cs")):
            for number, line in enumerate(read(name).splitlines(), 1):
                if name.endswith(".cs"):
                    for key in re.findall(r'\bT\("([^"\\]+)"', line):
                        if re.search(r"[А-Яа-яЁё]", key):
                            lookups.append((name, number, key))
                if '"' in line and decorative.search(line):
                    errors.append(f"{name}:{number}: use separate fields and plain instructions")
        if not (name.startswith("desktop/") and name.endswith(".txt")):
            continue
        for number, line in enumerate(read(name).splitlines(), 1):
            if not line.strip():
                continue
            labels += 1
            fields = line.split("|")
            if decorative.search(line) or "  " in line or " . " in line:
                errors.append(f"{name}:{number}: decorative separator or spacing in translation")
            if fields[0] in keys:
                errors.append(f"{name}:{number}: duplicate translation key")
            keys.add(fields[0])
            tokens = [sorted(PLACEHOLDER.findall(f)) for f in fields]
            if len(fields) != 4 or not all(f.strip() for f in fields):
                errors.append(f"{name}:{number}: expected four translations")
            elif any(t != tokens[0] for t in tokens[1:]):
                errors.append(f"{name}:{number}: translation placeholders differ")
    for name, number, key in lookups:
        if key not in keys:
            errors.append(f"{name}:{number}: translation missing for {key}")
    return version, labels


def main():
    tracked = subprocess.check_output(["git", "ls-files", "-z"], cwd=ROOT)
    files = set(tracked.decode("utf-8").split("\0")) - {""}
    errors = []
    docs, links = check_links(files, errors)
    version, labels = check_product(files, errors)
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    print(f"NoTFS {version}: {docs} documents, {links} local links, {labels} four-language labels.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
