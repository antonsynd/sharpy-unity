#!/usr/bin/env python3
"""Do my .spy files compile? Answers without the Unity editor.

    python3 <package>/Tools~/check.py [--project FOLDER] [--warnings]

Run it in the Unity project, or name the project with --project. The editor
must have opened the project once: the references come from the project file it
wrote (Library/Sharpy/unity.spyproj) and sharpyc from Library/SharpyCompiler.
Nothing is written into the project; sharpyc works in a temporary folder, on a
copy of the sources.

Exit code: 0 all is well, 1 errors, 2 it could not check.

One file and only the standard library, for Python 3.9 and newer: it runs from
Library/PackageCache, where nothing may be installed or written.
"""

import argparse
import hashlib
import json
import os
import platform
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import traceback
import xml.etree.ElementTree as ET
from pathlib import Path

OK, ERRORS, NOT_CHECKED = 0, 1, 2

EDITOR = Path(__file__).resolve().parent.parent / "Editor"

# SharpyDiagnosticParser's patterns.
HEADER = re.compile(r"^(error|warning|info|hint)(?:\[([^\]\s]+)\])?: (.*)$")
LOCATION = re.compile(r"^\s*-->\s+(.+?)(?::(\d+)(?::(\d+))?)?\s*$")

# SharpyStdlibDetector.SharpyNamePattern.
SHARPY_NAME = re.compile(r"(?<![\w.])(?:global::)?(Sharpy(?:\.[A-Za-z_][A-Za-z0-9_]*)+)")

# SharpyProjectCompiler.SkippedSegments.
SKIPPED_FOLDERS = ("bin", "obj", ".sharpy-crash")

# Seconds that sharpyc gets at least. In the editor a compile blocks the window, so
# the plugin stops it sooner; here a busy computer only makes the answer late.
SHORTEST_TIMEOUT = 120

# SharpySettings.generatedOutputPath.
DEFAULT_OUTPUT = "Assets/SharpyGenerated"


class CannotCheck(Exception):
    """The question has no answer; the message says what to do about it."""


# ---------------------------------------------------------------------------
# The project and the plugin's settings
# ---------------------------------------------------------------------------


def find_project(start):
    """The Unity project that holds the folder."""
    if not start.is_dir():
        raise CannotCheck(f"{start} is not a folder.")
    for folder in [start, *start.parents]:
        if (folder / "Assets").is_dir() and (folder / "ProjectSettings").is_dir():
            return folder
    raise CannotCheck(f"{start} is not in a Unity project. Run this in one, or pass --project.")


# \xE9, \u0111, \U0001F600, or one letter. Unity writes any text with a diacritic so.
ESCAPE = re.compile(r"\\(?:x([0-9A-Fa-f]{2})|u([0-9A-Fa-f]{4})|U([0-9A-Fa-f]{8})|(.))")


def unescape(match):
    code = match.group(1) or match.group(2) or match.group(3)
    return chr(int(code, 16)) if code else {"n": "\n", "t": "\t", "r": "\r"}.get(match.group(4), match.group(4))


def unquote(value):
    if len(value) >= 2 and value[0] == value[-1] == "'":
        return value[1:-1].replace("''", "'")
    if len(value) >= 2 and value[0] == value[-1] == '"':
        # Two \u can be the halves of one character.
        text = ESCAPE.sub(unescape, value[1:-1])
        return text.encode("utf-16", "surrogatepass").decode("utf-16", "replace")
    return value


def read_settings(project):
    """ProjectSettings/SharpySettings.asset: {field: [what follows the colon, list items...]}.

    Reads the little of YAML that Unity writes for this one flat object.
    """
    path = project / editor_constant("SharpySettings.cs", "AssetPath")
    fields, key = {}, None

    for line in path.read_text(encoding="utf-8").splitlines() if path.is_file() else []:
        field = re.match(r"  (\w+):(?: (.*))?$", line)
        item = re.match(r"  -(?: (.*))?$", line)

        if field:
            key = field.group(1)
            fields[key] = [field.group(2) or ""]
        elif item and key:
            fields[key].append(item.group(1) or "")
        elif line.startswith("    ") and key:
            # Unity folds a long value at a space.
            fields[key][-1] += " " + line.strip()
    return fields


def text_setting(settings, name):
    return unquote(settings.get(name, [""])[0]).strip()


def list_setting(settings, name):
    entries = [unquote(value).strip() for value in settings.get(name, [])[1:]]
    return [entry for entry in entries if entry]


def timeout_setting(settings):
    """The plugin's timeout where it is longer than SHORTEST_TIMEOUT, capped as in SharpySettings."""
    try:
        seconds = int(text_setting(settings, "compilerTimeoutSeconds"))
    except ValueError:
        return SHORTEST_TIMEOUT
    return max(SHORTEST_TIMEOUT, min(seconds, (2**31 - 1) // 1000))


def editor_constant(file_name, name):
    """A `const string` of the package's C#, so that no value is kept twice."""
    match = re.search(
        rf'\bconst\s+string\s+{name}\s*=\s*"([^"\\]*)"', (EDITOR / file_name).read_text(encoding="utf-8"))
    if match is None:
        raise CannotCheck(f"This package is damaged: no {name} in {EDITOR / file_name}.")
    return match.group(1)


def host_rid():
    arm = platform.machine().lower() in ("arm64", "aarch64")
    system = {"darwin": "osx", "win32": "win"}.get(sys.platform, "linux")
    return f"{system}-{'arm64' if arm else 'x64'}"


def find_compiler(project, settings):
    custom = text_setting(settings, "customCompilerPath")

    if custom:
        path = project / custom
        if not path.is_file():
            raise CannotCheck(
                f"There is no sharpyc at {path}. Correct Project Settings > Sharpy > Custom Compiler Path, "
                "or clear it to use the managed compiler.")
        return path

    version = editor_constant("SharpyToolchain.cs", "Version")
    installs = project / "Library" / "SharpyCompiler" / version
    # A name with a dot is an install that was interrupted. This computer's own
    # platform first; another one is there when an x64 Python runs on an Arm Mac,
    # or the other way round.
    found = sorted(
        (path for path in installs.glob("*/sharpyc*")
         if path.name in ("sharpyc", "sharpyc.exe") and "." not in path.parent.name),
        key=lambda path: (path.parent.name != host_rid(), path.parent.name))

    if not found:
        raise CannotCheck(
            f"sharpyc {version} is not installed in {installs.parent}. Open the project in Unity and run "
            "Assets > Sharpy > Download Compiler.")
    return found[0]


def read_project_file(project):
    """The project file of the editor's last compile, and the assemblies it names."""
    path = (project / editor_constant("SharpyProjectCompiler.cs", "LibraryFolder")
            / editor_constant("SharpyProjectCompiler.cs", "ProjectFileName"))

    if not path.is_file():
        raise CannotCheck(
            f"There is no {path}. Open the project in Unity once, with at least one .spy file in Assets/; "
            "the plugin writes it when it compiles.")
    try:
        root = ET.parse(path).getroot()
    except ET.ParseError as error:
        raise CannotCheck(f"Cannot read {path} ({error}). If Unity is compiling now, try again; "
                          "otherwise run Assets > Sharpy > Recompile All in Unity.")

    references = [(path.parent / item.get("Include", "")).resolve() for item in root.iter("Reference")]
    missing = [reference for reference in references if not reference.is_file()]

    if missing:
        raise CannotCheck(
            f"The project file names {len(missing)} assemblies that do not exist (any more), such as "
            f"{missing[0]}. Open the project in Unity, which writes a new one.")
    return root, references


# ---------------------------------------------------------------------------
# The sources
# ---------------------------------------------------------------------------


def is_in(path, folder):
    """Whether a path is a folder or in it, ignoring case as the editor does."""
    return (str(path).lower() + os.sep).startswith(str(folder).lower().rstrip(os.sep) + os.sep)


def below(path, folder):
    """A path relative to a folder that it is_in; relative_to minds the case."""
    return Path(*path.parts[len(folder.parts):])


def spy_files(folder, skip=lambda parent, name: False):
    """Every .spy in a folder, relative to it."""
    def stop(error):
        raise CannotCheck(f"Cannot read {error.filename}: {error.strerror}.")

    # Linked folders too, as sharpyc and Unity do.
    for parent, folders, files in os.walk(folder, onerror=stop, followlinks=True):
        folders[:] = sorted(name for name in folders if not skip(Path(parent), name))
        for name in sorted(files):
            if name.lower().endswith(".spy") and not skip(Path(parent), name):
                yield (Path(parent) / name).relative_to(folder)


def key(folder):
    """What the editor compares folders by: it ignores case, on every system."""
    return str(folder).lower()


def outermost(folder, folders, project):
    """SharpyExternalSources.Outermost: the module path that already covers this one."""
    assets, library = project / "Assets", project / "Library"
    result = folder

    for other in folders:
        if (key(other) != key(result) and is_in(result, other) and not is_in(other, assets)
                and (is_in(other, library) or not is_in(folder, library))):
            result = other
    return result


def collect_sources(project, module_paths):
    """What to compile: {path in the copy: original file}, and the module paths in the copy.

    Assets/ is the root of the copy. The rest is a port of SharpyExternalSources
    (Find and AddFiles): a module path outside Assets/ is copied to
    External/<its name>. A test fails when the C# changes.
    """
    assets = project / "Assets"
    sources = {path.as_posix(): assets / path for path in spy_files(assets)}
    folders = [Path(os.path.abspath(project / path)) for path in module_paths]
    names = {}

    def skip(parent, name):
        return (name.startswith(".")
                or (name.lower() == "library" and (key(parent) == key(project) or (parent / "ProjectSettings").is_dir()))
                or (name.lower() == "assets" and key(parent) == key(project)))

    for folder in folders:
        if is_in(folder, assets) or key(folder) in names:
            continue
        if not folder.is_dir():
            raise CannotCheck(
                f"The Additional Module Path {folder} does not exist. Restore the folder, or remove it in "
                "Project Settings > Sharpy.")
        if outermost(folder, folders, project) != folder:
            continue

        base = name = f"External/{folder.name or 'Root'}"
        number = 2
        while any(is_in(used, Path(name)) for used in [*names.values(), *map(Path, sources)]):
            name, number = f"{base}_{number}", number + 1

        names[key(folder)] = Path(name)
        sources.update({f"{name}/{path.as_posix()}": folder / path for path in spy_files(folder, skip)})

    in_copy = []
    for folder in folders:
        if is_in(folder, assets):
            in_copy.append(str(below(folder, assets)))
        else:
            outer = outermost(folder, folders, project)
            in_copy.append(str(names[key(outer)] / below(folder, outer)))
    return sources, in_copy


def write_project(work, root, sources, module_paths, namespace, references):
    """The copy of the sources, and the editor's project file changed to compile that."""
    copy = work / "src"

    for path, original in sources.items():
        target = copy / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(original.read_bytes())

    properties = root.find("PropertyGroup")
    if properties is None:
        properties = ET.SubElement(root, "PropertyGroup")
    for name, value in (
            ("RootNamespace", namespace or editor_constant("SharpyProjectFile.cs", "DefaultRootNamespace")),
            ("SourceRoot", "src")):
        element = properties.find(name)
        (ET.SubElement(properties, name) if element is None else element).text = value

    for group in root.findall("ItemGroup"):
        root.remove(group)
    items = ET.SubElement(root, "ItemGroup")
    ET.SubElement(items, "SourceFile", Include="src/**/*.spy")
    for path in module_paths:
        ET.SubElement(items, "ModulePath", Include=os.path.normpath(copy / path))
    for reference in references:
        ET.SubElement(items, "Reference", Include=str(reference))

    project_file = work / "unity.spyproj"
    ET.ElementTree(root).write(project_file, encoding="utf-8", xml_declaration=True)
    return project_file


# ---------------------------------------------------------------------------
# sharpyc and what it says
# ---------------------------------------------------------------------------


def run_compiler(compiler, project_file, timeout):
    command = [str(compiler), "project", str(project_file),
               "--emit-cs-to", str(project_file.parent / "emit"), "--no-deps"]
    try:
        return subprocess.run(
            command, cwd=project_file.parent, env=dict(os.environ, NO_COLOR="1"), timeout=timeout,
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            encoding="utf-8", errors="replace")
    except subprocess.TimeoutExpired:
        raise CannotCheck(
            f"sharpyc took longer than {timeout} seconds. Try again when the computer is less busy, "
            "or set Project Settings > Sharpy > Timeout to more than that.")
    except OSError as error:
        raise CannotCheck(f"Cannot run {compiler}: {error}.")


def name_originals(text, copy, sources):
    """The compiler's text with each path in the copy replaced by the original's."""
    originals = {path.lower(): str(original) for path, original in sources.items()}
    originals.update((path, str(original)) for path, original in sources.items())
    # Either slash, and any case: sharpyc lowercases the path in some errors (SPY0302).
    folder = r"[\\/]".join(re.escape(part) for part in re.split(r"[\\/]", str(copy)))

    def original(match):
        path = match.group(1).replace("\\", "/")
        return originals.get(path) or originals.get(path.lower(), match.group(0))

    return re.sub(folder + r"[\\/]([^\n]*?\.spy)\b(?![\\/])", original, text, flags=re.IGNORECASE)


def parse_diagnostics(text):
    """[severity, code, message, path, line, column] of each; SharpyDiagnosticParser's rules."""
    diagnostics, pending = [], None

    for line in text.splitlines():
        header, location = HEADER.match(line), LOCATION.match(line)

        if header:
            pending = [header.group(1), header.group(2) or "", header.group(3), "", "", ""]
            diagnostics.append(pending)
        elif pending and location:
            if location.group(1) != "<source>":
                pending[3:] = [group or "" for group in location.groups()]
            pending = None
        elif not line.strip():
            pending = None
        elif pending:
            pending[2] += "\n    " + line.strip()
    return diagnostics


def shown(path):
    """A path as an editor or a terminal opens it from here."""
    path = Path(path)
    return (below(path, Path.cwd()) if is_in(path, Path.cwd()) else path).as_posix()


def format_diagnostic(severity, code, message, path="", line="", column=""):
    position = [str(part) for part in (path and shown(path), line, column) if part]
    label = f"{severity} {code}".rstrip()
    return ": ".join([*filter(None, [":".join(position)]), label, message])


# ---------------------------------------------------------------------------
# What sharpyc cannot know: is the standard library there, are the DLLs current
# ---------------------------------------------------------------------------


def is_ignored(name):
    """Files and folders Unity does not import (as in build_tools/check_metas.py)."""
    return name.startswith(".") or name.endswith("~") or name.lower() == "cvs" or name.lower().endswith(".tmp")


def without_text(line):
    """A line of C# with its strings emptied, except interpolated ones, which hold code."""
    return re.sub(r"""'(?:[^'\\]|\\.)'|\$?"(?:[^"\\]|\\.)*\"""", lambda text: text[0] if text[0][0] == "$" else '""', line)


def stdlib_modules(generated, table):
    """SharpyStdlibDetector.FindModules: the stdlib modules that generated C# needs."""
    modules = set()

    for line in generated.splitlines():
        if line.lstrip().startswith(("//", "#")):
            continue
        for name in SHARPY_NAME.findall(without_text(line)):
            while name and name not in table:
                name = name.rpartition(".")[0]
            if name:
                modules.add(table[name])
    return sorted(modules)


def is_stdlib_installed(project):
    """Whether Sharpy.Stdlib.dll is in Assets/ or in a package."""
    dll = editor_constant("SharpyStdlibInstaller.cs", "StdlibDllName").lower()
    packages = project / "Packages"
    # The cache can still hold a package that was removed.
    active = read_json(packages / "packages-lock.json").get("dependencies")
    places = [project / "Assets", packages]
    places += [folder for folder in (project / "Library" / "PackageCache").glob("*")
               if active is None or folder.name.partition("@")[0] in active]
    places += [packages / source[len("file:"):]
               for source in read_json(packages / "manifest.json").get("dependencies", {}).values()
               if source.startswith("file:")]

    for place in places:
        for _, folders, files in os.walk(place, followlinks=True):
            folders[:] = [name for name in folders if not is_ignored(name)]
            if any(name.lower() == dll for name in files):
                return True
    return False


def find_import(lines, module):
    """(line, column) of the first import of a module, or the top of the file."""
    name = re.escape(module)
    statement = re.compile(rf"\s*(?:from\s+|import\s+(?:.*,\s*)?)({name}|{name.partition('.')[0]})\b")

    for number, line in enumerate(lines, 1):
        match = statement.match(line)
        if match:
            return number, match.start(1) + 1
    return 1, 1


def stdlib_errors(project, sources, emitted):
    """An error at each import that Unity could not compile."""
    tables = (EDITOR / "SharpyStdlibModules.cs").read_text(encoding="utf-8")
    table = dict(re.findall(r'\{ "([^"]+)", "([^"]+)" \}', tables))
    needed = {path: stdlib_modules(generated, table) for path, generated in emitted.items()}

    if not any(needed.values()) or is_stdlib_installed(project):
        return []

    menu = editor_constant("SharpyStdlibDetector.cs", "InstallMenuItem").replace("/", " > ")
    errors = []

    for path, modules in needed.items():
        lines = sources[path].read_text(encoding="utf-8", errors="replace").splitlines()
        for module in modules:
            line, column = find_import(lines, module)
            errors.append(format_diagnostic(
                "error", "",
                f"uses the Sharpy stdlib module '{module}', but Sharpy.Stdlib.dll is not in this project, so Unity "
                f"cannot compile the generated C#. Install it with {menu}, or remove the import.",
                sources[path], line, column))
    return errors


def read_json(path):
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def predefined_assembly(script, assets):
    """Unity's assembly for a script without an assembly definition, if a .spy can use it."""
    folders = [name.lower() for name in script.parent.parts[len(assets.parts):]] if is_in(script, assets) else []
    is_first = folders[:1] in (["plugins"], ["standard assets"], ["pro standard assets"]) and "editor" not in folders
    return "Assembly-CSharp-firstpass" if is_first else ""


def assembly_sources(project, generated_folder):
    """{assembly name: its .cs files}, for the scripts in Assets/ and in packages inside the project."""
    folders_of, guids, scripts = {}, {}, []

    for top in (project / "Assets", project / "Packages"):
        for parent, folders, files in os.walk(top, followlinks=True):
            parent = Path(parent)
            folders[:] = [name for name in folders
                          if not is_ignored(name) and parent / name != generated_folder]
            for name in files:
                path = parent / name
                if name.endswith(".cs") and not is_ignored(name):
                    scripts.append(path)
                elif name.endswith(".asmdef"):
                    folders_of[parent] = read_json(path).get("name", "")
                    meta = Path(f"{path}.meta")
                    guid = re.search(r"^guid: (\w+)", meta.read_text(encoding="utf-8"), re.M) if meta.is_file() else None
                    if guid:
                        guids["guid:" + guid.group(1)] = folders_of[parent]
                elif name.endswith(".asmref"):
                    folders_of.setdefault(parent, read_json(path).get("reference", ""))

    result = {}
    for script in scripts:
        # The nearest one above a script owns it.
        owner = next((folders_of[folder] for folder in script.parents if folder in folders_of),
                     predefined_assembly(script, project / "Assets"))
        result.setdefault(guids.get(owner.lower(), owner), []).append(script)
    return result


def is_outdated(dll, debug_data, script, project):
    """Whether the DLL was built without the present text of the script."""
    built = dll.stat().st_mtime
    # In a second git worktree the project file can name the DLLs of the first.
    # The time of a file here says nothing about those.
    other = dll.parent.parent.parent
    is_own = other.samefile(project)

    if is_own and script.stat().st_mtime <= built:
        return False

    # A git checkout makes files new without changing them, and Unity does not
    # rebuild for that. The DLL's .pdb holds the SHA-256 of each script.
    text = script.read_bytes()
    if hashlib.sha256(text).digest() in debug_data:
        return False

    # Changed, or a script without any method, which the .pdb may leave out.
    twin = other / script.relative_to(project)
    return is_own or not (twin.is_file() and twin.stat().st_mtime <= built and twin.read_bytes() == text)


def outdated_assemblies(project, references, generated_folder):
    """A note for each C# assembly that Unity has not rebuilt since its scripts changed."""
    dlls = [path for path in references if path.parent.name == "ScriptAssemblies"]
    scripts_of = assembly_sources(project, generated_folder) if dlls else {}
    notes = []

    for dll in dlls:
        pdb = dll.with_suffix(".pdb")
        debug_data = pdb.read_bytes() if pdb.is_file() else b""
        changed = [script for script in scripts_of.get(dll.stem, []) if is_outdated(dll, debug_data, script, project)]
        if changed:
            newest = max(changed, key=lambda script: script.stat().st_mtime)
            others = f" and {len(changed) - 1} more" if len(changed) > 1 else ""
            notes.append(
                f"note: {shown(dll)} is out of date with {shown(newest)}{others}. sharpyc reads the DLL, so what it says "
                f"about the types in {dll.stem} can be wrong: let Unity compile first, then check again.")
    return notes


# ---------------------------------------------------------------------------


def not_compiled(sources, emitted):
    """SharpyProjectCompiler.MissingOutputWarnings."""
    for path, original in sources.items():
        if path not in emitted:
            skipped = next((part for part in path.split("/") if part.lower() in SKIPPED_FOLDERS), None)
            yield format_diagnostic(
                "warning", "",
                f'was not compiled: sharpyc skips folders named "{skipped}". Move it to another folder.' if skipped
                else "was not compiled: sharpyc produced no C# for it.", original)


def stamp(path):
    try:
        status = path.stat()
        return status.st_mtime_ns, status.st_size
    except OSError:
        return None


def check(project, show_warnings):
    settings = read_settings(project)
    sources, module_paths = collect_sources(project, list_setting(settings, "additionalModulePaths"))

    if not sources:
        print("ok: there are no .spy files")
        return OK

    root, references = read_project_file(project)
    compiler = find_compiler(project, settings)
    before = [stamp(path) for path in references]
    work = Path(tempfile.mkdtemp(prefix="sharpy-check-")).resolve()

    try:
        project_file = write_project(
            work, root, sources, module_paths, text_setting(settings, "rootNamespace"), references)
        result = run_compiler(compiler, project_file, timeout_setting(settings))
        stderr, stdout = (name_originals(text, work / "src", sources) for text in (result.stderr, result.stdout))
        # A generated file is named after its source: Greeting.SPY gives Greeting.cs.
        generated = {path: work / "emit" / (os.path.splitext(path)[0] + ".cs") for path in sources}
        emitted = {path: file.read_text(encoding="utf-8") for path, file in generated.items() if file.is_file()}
    finally:
        shutil.rmtree(work, ignore_errors=True)

    for path, old in zip(references, before):
        if stamp(path) != old:
            raise CannotCheck(f"Unity compiled at the same moment: {shown(path)} has changed. Check again.")

    diagnostics = parse_diagnostics(stderr) + parse_diagnostics(stdout)
    errors = [format_diagnostic(*each) for each in diagnostics if each[0] == "error"]
    warnings = [format_diagnostic(*each) for each in diagnostics if each[0] == "warning"]
    skipped = []

    # 1: Sharpy errors. 2: the generated C# does not compile. Anything else is a crash.
    if result.returncode not in (0, 1, 2) or (result.returncode and not errors):
        hint = ("This sharpyc is older than 0.23.0, which this package needs.\n"
                if "Unrecognized command or argument '--no-deps'" in stderr + stdout else "")
        raise CannotCheck(f"sharpyc failed (exit code {result.returncode}).\n{hint}{stderr.strip() or stdout.strip()}")

    if result.returncode == 0:
        errors = stdlib_errors(project, sources, emitted)
        skipped = list(not_compiled(sources, emitted))

    output = text_setting(settings, "generatedOutputPath") or DEFAULT_OUTPUT
    notes = outdated_assemblies(project, references, Path(os.path.abspath(project / output)))

    for line in (warnings if show_warnings else []) + errors + skipped + notes:
        print(line)

    hidden = "" if show_warnings or not warnings else " (--warnings shows them)"
    counts = f"{len(sources) - len(skipped)} .spy files, {len(errors)} errors, {len(warnings)} warnings{hidden}"
    if skipped:
        counts += f", {len(skipped)} files not compiled"
    print(f"{'FAILED' if errors else 'ok'}: {counts}")
    return ERRORS if errors else OK


def main(arguments=None):
    parser = argparse.ArgumentParser(
        description="Compile every .spy file of a Unity project without the editor, writing nothing into it.",
        epilog="Exit code: 0 all is well, 1 errors, 2 it could not check.")
    parser.add_argument("--project", type=Path, default=Path.cwd(),
                        help="the Unity project, or a folder in it (default: the current folder)")
    parser.add_argument("--warnings", action="store_true", help="also show sharpyc's warnings")
    options = parser.parse_args(arguments)

    for stream in (sys.stdout, sys.stderr):
        # A pipe on Windows has an old code page, without most letters of a path.
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding=None if stream.isatty() else "utf-8", errors="backslashreplace")

    # Without this a stopped command leaves its temporary folder behind.
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(NOT_CHECKED))

    try:
        return check(find_project(Path(os.path.abspath(options.project))), options.warnings)
    except (CannotCheck, OSError) as reason:
        print(f"could not check: {reason}", file=sys.stderr)
    except Exception:
        # Python's own exit code for this is 1, which here means errors in the sources.
        traceback.print_exc()
        print("could not check: this is a bug in check.py", file=sys.stderr)
    return NOT_CHECKED


if __name__ == "__main__":
    sys.exit(main())
