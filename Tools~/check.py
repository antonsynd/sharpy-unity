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
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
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

# SharpySettings.DefaultCompilerTimeoutSeconds.
DEFAULT_TIMEOUT = 30


class CannotCheck(Exception):
    """The question has no answer; the message says what to do about it."""


# ---------------------------------------------------------------------------
# The project and the plugin's settings
# ---------------------------------------------------------------------------


def find_project(start):
    """The Unity project that holds the folder."""
    for folder in [start, *start.parents]:
        if (folder / "Assets").is_dir() and (folder / "ProjectSettings").is_dir():
            return folder
    raise CannotCheck(f"{start} is not in a Unity project. Run this in one, or pass --project.")


def unquote(value):
    if len(value) >= 2 and value[0] == value[-1] == "'":
        return value[1:-1].replace("''", "'")
    if len(value) >= 2 and value[0] == value[-1] == '"':
        try:
            return json.loads(re.sub(r"\\x([0-9A-Fa-f]{2})", r"\\u00\1", value))
        except ValueError:
            return value[1:-1]
    return value


def read_settings(project):
    """ProjectSettings/SharpySettings.asset: each field a string or a list of them.

    Reads the little of YAML that Unity writes for this one flat object.
    """
    path = project / "ProjectSettings" / "SharpySettings.asset"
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

    # The first entry is what follows the colon, the others are list items.
    return {
        key: [unquote(value) for value in values[1:]] if len(values) > 1 else unquote(values[0])
        for key, values in fields.items()
    }


def text_setting(settings, name):
    value = settings.get(name, "")
    return value.strip() if isinstance(value, str) else ""


def list_setting(settings, name):
    value = settings.get(name)
    return [entry.strip() for entry in value if entry.strip()] if isinstance(value, list) else []


def timeout_setting(settings):
    """SharpySettings.EffectiveTimeout."""
    try:
        seconds = int(text_setting(settings, "compilerTimeoutSeconds"))
    except ValueError:
        return DEFAULT_TIMEOUT
    return seconds if seconds > 0 else DEFAULT_TIMEOUT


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


def read_references(project):
    """The assemblies the editor last compiled the .spy files against."""
    path = project / "Library" / "Sharpy" / "unity.spyproj"

    if not path.is_file():
        raise CannotCheck(
            f"There is no {path}. Open the project in Unity once, with at least one .spy file in Assets/; "
            "the plugin writes it when it compiles.")
    try:
        root = ET.parse(path).getroot()
    except ET.ParseError as error:
        raise CannotCheck(f"Cannot read {path} ({error}). Run Assets > Sharpy > Recompile All in Unity.")

    references = [(path.parent / item.get("Include", "")).resolve() for item in root.iter("Reference")]
    missing = [reference for reference in references if not reference.is_file()]

    if missing:
        raise CannotCheck(
            f"The project file names {len(missing)} assemblies that do not exist (any more), such as "
            f"{missing[0]}. Open the project in Unity, which writes a new one.")
    return references


# ---------------------------------------------------------------------------
# The sources
# ---------------------------------------------------------------------------


def is_in(path, folder):
    return (str(path).lower() + os.sep).startswith(str(folder).lower().rstrip(os.sep) + os.sep)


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


def outermost(folder, folders, project):
    """SharpyExternalSources.Outermost: the module path that already covers this one."""
    assets, library = project / "Assets", project / "Library"
    result = folder

    for other in folders:
        if (other != result and is_in(result, other) and not is_in(other, assets)
                and (is_in(other, library) or not is_in(folder, library))):
            result = other
    return result


def collect_sources(project, module_paths):
    """What to compile: {path in the copy: original file}, and the module paths in the copy.

    Assets/ is the root of the copy. As in SharpyExternalSources, a module path
    outside Assets/ is copied to External/<its name>.
    """
    assets = project / "Assets"
    sources = {path.as_posix(): assets / path for path in spy_files(assets)}
    folders = [Path(os.path.abspath(project / path)) for path in module_paths]
    names = {}

    def skip(parent, name):
        return (name.startswith(".")
                or (name.lower() == "library" and (parent == project or (parent / "ProjectSettings").is_dir()))
                or (name.lower() == "assets" and parent == project))

    for folder in folders:
        if is_in(folder, assets) or folder in names or outermost(folder, folders, project) != folder:
            continue
        if not folder.is_dir():
            raise CannotCheck(
                f"The Additional Module Path {folder} does not exist. Restore the folder, or remove it in "
                "Project Settings > Sharpy.")

        base = name = f"External/{folder.name or 'Root'}"
        number = 2
        while any((source.lower() + "/").startswith(name.lower() + "/") for source in sources):
            name, number = f"{base}_{number}", number + 1

        names[folder] = name
        sources.update({f"{name}/{path.as_posix()}": folder / path for path in spy_files(folder, skip)})

    in_copy = []
    for folder in folders:
        if is_in(folder, assets):
            in_copy.append(os.path.relpath(folder, assets))
        else:
            outer = outermost(folder, folders, project)
            in_copy.append(os.path.join(names[outer], os.path.relpath(folder, outer)))
    return sources, in_copy


def write_project(work, sources, module_paths, namespace, references):
    """The copy of the sources and a project file for it, like SharpyProjectFile.Build's."""
    copy = work / "src"

    for path, original in sources.items():
        target = copy / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(original.read_bytes())

    root = ET.Element("Project")
    properties = ET.SubElement(root, "PropertyGroup")
    for name, value in (
            ("RootNamespace", namespace or editor_constant("SharpyProjectFile.cs", "DefaultRootNamespace")),
            ("OutputType", "library"),
            ("TargetFramework", editor_constant("SharpyProjectFile.cs", "TargetFramework")),
            ("AssemblyName", editor_constant("SharpyProjectFile.cs", "AssemblyName")),
            ("SourceRoot", "src")):
        ET.SubElement(properties, name).text = value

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
            f"sharpyc took longer than {timeout} seconds. Raise Project Settings > Sharpy > Timeout, "
            "or try again when the computer is less busy.")
    except OSError as error:
        raise CannotCheck(f"Cannot run {compiler}: {error}.")


def name_originals(text, copy, sources):
    """The compiler's text with each path in the copy replaced by the original's."""
    originals = {path.lower(): str(original) for path, original in sources.items()}
    # Either slash, and any case: sharpyc lowercases the path in some errors (SPY0302).
    folder = r"[\\/]".join(re.escape(part) for part in re.split(r"[\\/]", str(copy)))

    def original(match):
        return originals.get(match.group(1).replace("\\", "/").lower(), match.group(0))

    return re.sub(folder + r"[\\/]([^\n]*?\.spy)\b", original, text, flags=re.IGNORECASE)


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
    return (path.relative_to(Path.cwd()) if is_in(path, Path.cwd()) else path).as_posix()


def format_diagnostic(severity, code, message, path="", line="", column=""):
    position = ":".join(part for part in (shown(path) if path else "", str(line), str(column)) if part)
    return f"{position + ': ' if position else ''}{severity}{' ' + code if code else ''}: {message}"


# ---------------------------------------------------------------------------
# What sharpyc cannot know: is the standard library there, are the DLLs current
# ---------------------------------------------------------------------------


def is_ignored(name):
    """Files and folders Unity does not import."""
    return name.startswith(".") or name.endswith("~")


def stdlib_modules(generated, table):
    """SharpyStdlibDetector.FindModules: the stdlib modules that generated C# needs."""
    modules = set()

    for line in generated.splitlines():
        if line.lstrip().startswith(("//", "#")):
            continue
        for name in SHARPY_NAME.findall(line):
            while name and name not in table:
                name = name.rpartition(".")[0]
            if name:
                modules.add(table[name])
    return sorted(modules)


def is_stdlib_installed(project):
    """Whether Sharpy.Stdlib.dll is in Assets/ or in a package."""
    packages = project / "Packages"
    places = [project / "Assets", packages, project / "Library" / "PackageCache"]

    try:
        manifest = json.loads((packages / "manifest.json").read_text(encoding="utf-8"))
        places += [packages / source[len("file:"):] for source in manifest.get("dependencies", {}).values()
                   if source.startswith("file:")]
    except (OSError, ValueError):
        pass

    for place in places:
        for _, folders, files in os.walk(place, followlinks=True):
            folders[:] = [name for name in folders if not is_ignored(name)]
            if any(name.lower() == "sharpy.stdlib.dll" for name in files):
                return True
    return False


def stdlib_errors(project, sources, emitted):
    """An error at each import that Unity could not compile."""
    tables = (EDITOR / "SharpyStdlibModules.cs").read_text(encoding="utf-8")
    table = dict(re.findall(r'\{ "([^"]+)", "([^"]+)" \}', tables))
    needed = {path: stdlib_modules(emitted[path], table) for path in sources if path in emitted}

    if not any(needed.values()) or is_stdlib_installed(project):
        return []

    menu = editor_constant("SharpyStdlibDetector.cs", "InstallMenuItem").replace("/", " > ")
    errors = []

    for path, modules in needed.items():
        lines = sources[path].read_text(encoding="utf-8", errors="replace").splitlines()
        for module in modules:
            name = re.escape(module)
            statement = re.compile(rf"\s*(?:from\s+|import\s+(?:.*,\s*)?)({name}|{name.partition('.')[0]})\b")
            found = ((number, match.start(1) + 1) for number, match in
                     enumerate(map(statement.match, lines), 1) if match)
            line, column = next(found, (1, 1))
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


def assembly_sources(project, generated_folder):
    """{assembly name: its .cs files}, for the asmdefs in Assets/ and in packages inside the project."""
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
        owner = next((folders_of[folder] for folder in script.parents if folder in folders_of), "")
        result.setdefault(guids.get(owner.lower(), owner), []).append(script)
    return result


def is_older(dll, script, project):
    """Whether the DLL was built before the script had its present text."""
    built = dll.stat().st_mtime

    if script.stat().st_mtime <= built:
        return False

    # In a second git worktree the project file can name the DLLs of the first,
    # and a checkout makes every file new. Then the text there decides.
    other = dll.parent.parent.parent
    twin = other / script.relative_to(project)
    return not (other != project and twin.is_file() and twin.stat().st_mtime <= built
                and twin.read_bytes() == script.read_bytes())


def outdated_assemblies(project, references, generated_folder):
    """A note for each C# assembly that Unity has not rebuilt since its scripts changed."""
    dlls = [path for path in references if path.parent.name == "ScriptAssemblies"]
    scripts_of = assembly_sources(project, generated_folder) if dlls else {}
    notes = []

    for dll in dlls:
        newer = [script for script in scripts_of.get(dll.stem, []) if is_older(dll, script, project)]
        if newer:
            newest = max(newer, key=lambda script: script.stat().st_mtime)
            others = f" and {len(newer) - 1} more" if len(newer) > 1 else ""
            notes.append(
                f"note: {shown(dll)} is older than {shown(newest)}{others}. sharpyc reads the DLL, so what it says about "
                f"the types in {dll.stem} can be wrong: let Unity compile first, then check again.")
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


def check(project, show_warnings):
    settings = read_settings(project)
    sources, module_paths = collect_sources(project, list_setting(settings, "additionalModulePaths"))

    if not sources:
        print("ok: there are no .spy files")
        return OK

    references = read_references(project)
    compiler = find_compiler(project, settings)
    work = Path(tempfile.mkdtemp(prefix="sharpy-check-")).resolve()

    try:
        project_file = write_project(
            work, sources, module_paths, text_setting(settings, "rootNamespace"), references)
        result = run_compiler(compiler, project_file, timeout_setting(settings))
        stderr, stdout = (name_originals(text, work / "src", sources) for text in (result.stderr, result.stdout))
        # A generated file is named after its source: Greeting.SPY gives Greeting.cs.
        stems = {os.path.splitext(path)[0]: path for path in sources}
        emitted = {}
        for path in (work / "emit").rglob("*.cs"):
            stem = path.relative_to(work / "emit").with_suffix("").as_posix()
            if stem in stems:
                emitted[stems[stem]] = path.read_text(encoding="utf-8")
    finally:
        shutil.rmtree(work, ignore_errors=True)

    diagnostics = parse_diagnostics(stderr) + parse_diagnostics(stdout)
    errors = [format_diagnostic(*each) for each in diagnostics if each[0] == "error"]
    warnings = [format_diagnostic(*each) for each in diagnostics if each[0] == "warning"]
    remarks = []

    # 1: Sharpy errors. 2: the generated C# does not compile. Anything else is a crash.
    if result.returncode not in (0, 1, 2) or (result.returncode and not errors):
        hint = ("This sharpyc is older than 0.23.0, which this package needs.\n"
                if "Unrecognized command or argument '--no-deps'" in stderr + stdout else "")
        raise CannotCheck(f"sharpyc failed (exit code {result.returncode}).\n{hint}{stderr.strip() or stdout.strip()}")

    if result.returncode == 0:
        errors = stdlib_errors(project, sources, emitted)
        remarks += not_compiled(sources, emitted)

    generated = text_setting(settings, "generatedOutputPath") or "Assets/SharpyGenerated"
    remarks += outdated_assemblies(project, references, Path(os.path.abspath(project / generated)))

    for line in (warnings if show_warnings else []) + errors + remarks:
        print(line)

    hidden = "" if show_warnings or not warnings else " (--warnings shows them)"
    counts = f"{len(sources)} .spy files, {len(errors)} errors, {len(warnings)} warnings{hidden}"
    print(f"{'FAILED' if errors else 'ok'}: {counts}")
    return ERRORS if errors else OK


def main(arguments=None):
    parser = argparse.ArgumentParser(
        description="Compile every .spy file of a Unity project without the editor, writing nothing into it.",
        epilog="Exit code: 0 all is well, 1 errors, 2 it could not check.")
    parser.add_argument("--project", type=Path, help="the Unity project (default: the one around the current folder)")
    parser.add_argument("--warnings", action="store_true", help="also show sharpyc's warnings")
    options = parser.parse_args(arguments)

    for stream in (sys.stdout, sys.stderr):
        # A Windows pipe may not know every letter of a message.
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(errors="backslashreplace")

    try:
        project = find_project(Path.cwd()) if options.project is None else Path(os.path.abspath(options.project))
        if not (project / "Assets").is_dir():
            raise CannotCheck(f"{project} is not a Unity project: it has no Assets folder.")
        return check(project, options.warnings)
    except CannotCheck as reason:
        print(f"could not check: {reason}", file=sys.stderr)
    except OSError as error:
        print(f"could not check: {error}", file=sys.stderr)
    return NOT_CHECKED


if __name__ == "__main__":
    sys.exit(main())
