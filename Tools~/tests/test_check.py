"""Tests of Tools~/check.py on small Unity projects in a temporary folder.

    python3 -m unittest discover -s Tools~/tests
    SHARPYC=/path/to/sharpyc python3 -m unittest discover -s Tools~/tests

Most use a stand-in for sharpyc that does what comments in the sources tell it.
With SHARPYC, RealCompiler runs the real one as well (CI does, on Linux, macOS
and Windows). No Unity needed, and only the standard library.
"""

import hashlib
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent.parent
CHECK = ROOT / "Tools~" / "check.py"

sys.dont_write_bytecode = True
sys.path.insert(0, str(CHECK.parent))
import check  # noqa: E402
from build_tools.check_metas import is_skipped_name  # noqa: E402
from build_tools.smoke_sample import read_cs_string_array, read_cs_verbatim_regex  # noqa: E402

# Obeys `#! <what> <argument>` lines in the .spy files: error, warning, lowercase
# (an error with its path in lower case), cs (a line of generated C#), exit, sleep,
# rebuild (writes a DLL, as Unity does when it compiles at the same moment).
STAND_IN = r'''
import os, sys, time, xml.etree.ElementTree as ET
from pathlib import Path
for stream in (sys.stdout, sys.stderr):
    stream.reconfigure(encoding="utf-8")
project = Path(sys.argv[2]); emit = Path(sys.argv[4])
assert sys.argv[1] == "project" and sys.argv[3] == "--emit-cs-to" and sys.argv[5:] == ["--no-deps"], sys.argv
(project.parent / "bin").mkdir(exist_ok=True)
root = ET.parse(project).getroot()
source_root = project.parent / root.findtext("PropertyGroup/SourceRoot")
code = 0
print("namespace", root.findtext("PropertyGroup/RootNamespace"))
for path in [item.get("Include") for item in root.iter("ModulePath")]:
    assert os.path.isdir(path), path
for spy in sorted(source_root.rglob("*.spy")):
    relative = spy.relative_to(source_root)
    if "bin" in relative.parts or spy.is_dir():
        continue
    lines, generated = spy.read_text(encoding="utf-8").splitlines(), ["// C#"]
    for number, line in enumerate(lines, 1):
        if not line.startswith("#! "):
            continue
        what, _, argument = line[3:].partition(" ")
        if what in ("error", "warning", "lowercase"):
            shown = str(spy).lower() if what == "lowercase" else str(spy)
            severity = "warning" if what == "warning" else "error"
            print(f"{severity}[SPY0200]: {argument}\n  --> {shown}:{number}:4\n    |\n",
                  file=sys.stdout if what == "warning" else sys.stderr)
            code = code or int(what != "warning")
        elif what == "cs":
            generated.append(argument)
        elif what == "exit":
            code = int(argument)
        elif what == "sleep":
            time.sleep(float(argument))
        elif what == "rebuild":
            Path(argument).write_text("another")
    target = emit / relative.with_suffix(".cs")
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text("\n".join(generated), encoding="utf-8")
sys.exit(code)
'''

MATH = "import math\n#! cs using math = global::Sharpy.MathModule.MathModuleModule;\n"


class ProjectTest(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory(prefix="sharpy check ")
        self.addCleanup(folder.cleanup)
        self.top = Path(folder.name).resolve()
        self.project = self.top / "My Game"
        self.temporary = self.top / "tmp"
        self.temporary.mkdir()
        self.reference = self.write("Library/ScriptAssemblies/Native.dll", "")
        self.settings()
        self.write_project_file(self.reference)
        self.write("Assets/Scripts/good.spy", "x: int = 1\n")

    def write(self, path, text, age=None):
        path = self.project / path
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
        if age is not None:
            self.set_age(path, age)
        return path

    @staticmethod
    def set_age(path, age):
        os.utime(path, (1_700_000_000 - age, 1_700_000_000 - age))

    def write_project_file(self, *references):
        items = "".join(f'<Reference Include="{path}" />' for path in references)
        self.write("Library/Sharpy/unity.spyproj",
                   '<?xml version="1.0" encoding="utf-8"?>\n<Project><PropertyGroup><RootNamespace>Before'
                   '</RootNamespace><OutputType>library</OutputType><TargetFramework>netstandard2.1</TargetFramework>'
                   '<AssemblyName>SharpyGenerated</AssemblyName><SourceRoot>../../Assets</SourceRoot></PropertyGroup><ItemGroup><SourceFile Include="../../Assets/**/*.spy" />'
                   f"</ItemGroup><ItemGroup>{items}</ItemGroup></Project>")

    def compiler(self):
        script = self.top / "stand_in.py"
        script.write_text(STAND_IN, encoding="utf-8")
        if os.name == "nt":
            launcher = self.top / "sharpyc.cmd"
            launcher.write_text(f'@"{sys.executable}" "{script}" %*\n')
        else:
            launcher = self.top / "sharpyc"
            launcher.write_text(f'#!/bin/sh\nexec "{sys.executable}" "{script}" "$@"\n')
            launcher.chmod(0o755)
        return launcher

    def settings(self, **fields):
        fields = {"compilerTimeoutSeconds": 60, "customCompilerPath": self.compiler(), **fields}
        lines = ["%YAML 1.1", "--- !u!114 &1", "MonoBehaviour:", "  m_Name: "]
        for name, value in fields.items():
            if isinstance(value, list):
                lines += [f"  {name}:"] + [f"  - {entry}" for entry in value]
            else:
                lines.append(f"  {name}: {value}")
        self.write("ProjectSettings/SharpySettings.asset", "\n".join(lines) + "\n")

    def run_check(self, *arguments, cwd=None):
        """(exit code, all output) of the command, run as a user does."""
        result = subprocess.run(
            [sys.executable, "-B", str(CHECK), *arguments], cwd=cwd or self.project,
            env=dict(os.environ, **dict.fromkeys(("TMPDIR", "TEMP", "TMP"), str(self.temporary))),
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8")
        return result.returncode, result.stdout

    def assert_check(self, code, *texts, arguments=(), cwd=None):
        actual, output = self.run_check(*arguments, cwd=cwd)
        self.assertEqual(code, actual, output)
        for text in texts:
            self.assertIn(text, output)
        return output


class Answers(ProjectTest):
    def test_good_project_is_ok_and_left_untouched(self):
        def state():
            return {path: path.stat().st_mtime_ns for path in self.project.rglob("*")}

        before = state()
        self.assert_check(0, "ok: 1 .spy files, 0 errors")
        self.assertEqual(before, state())

    def test_temporary_folder_is_removed(self):
        self.assert_check(0)
        self.write("Assets/crash.spy", "#! exit 3\n")
        self.assert_check(2)
        self.assertEqual([], list(self.temporary.iterdir()))

    def test_error_has_file_line_and_column(self):
        self.write("Assets/Scripts/bad.spy", "\n\n#! error Undefined identifier 'nmae'\n")
        output = self.assert_check(1, "FAILED: 2 .spy files, 1 errors")
        self.assertIn("Assets/Scripts/bad.spy:3:4: error SPY0200: Undefined identifier 'nmae'", output.splitlines())

    def test_paths_open_from_the_current_folder(self):
        self.write("Assets/Scripts/bad.spy", "#! error no\n")
        output = self.assert_check(1, cwd=self.project / "Assets")
        self.assertIn("Scripts/bad.spy:1:4: error SPY0200: no", output.splitlines())
        output = self.assert_check(1, arguments=["--project", str(self.project)], cwd=self.top.parent)
        path = (self.project / "Assets/Scripts/bad.spy").relative_to(self.top.parent).as_posix()
        self.assertIn(path + ":1:4: error SPY0200: no", output.splitlines())

    @unittest.skipIf(sys.platform == "linux", "there it is another folder")
    def test_project_named_in_another_case(self):
        self.write("Assets/bad.spy", "#! error no\n")
        self.assert_check(1, "Assets/bad.spy:1:4: error", arguments=["--project", str(self.top / "my game")])

    def test_path_in_lower_case_is_found(self):
        self.write("Assets/Scripts/Bad.spy", "#! lowercase circular import\n")
        self.assert_check(1, "Assets/Scripts/Bad.spy:1:4: error")

    def test_folder_named_like_a_source(self):
        self.write("Assets/Group.spy/bad.spy", "#! error no\n")
        self.assert_check(1, "Assets/Group.spy/bad.spy:1:4: error")

    def test_names_that_differ_only_in_case(self):
        sources = {name: Path("/project/Assets") / name for name in ("Bad.spy", "bad.spy")}
        text = check.name_originals("/copy/Bad.spy:1\n/copy/bad.spy:2", Path("/copy"), sources)
        self.assertEqual(f"{sources['Bad.spy']}:1\n{sources['bad.spy']}:2", text)

    def test_files_added_and_removed_since_the_project_file(self):
        (self.project / "Assets/Scripts/good.spy").unlink()
        self.write("Assets/New/one.spy", "")
        self.write("Assets/New/two.spy", "#! error new\n")
        self.assert_check(1, "Assets/New/two.spy:1:4", "2 .spy files")

    @unittest.skipIf(os.name == "nt", "links need a privilege on Windows")
    def test_linked_folder_is_compiled(self):
        self.write("../Elsewhere/linked.spy", "#! error no\n")
        (self.project / "Assets/Linked").symlink_to(self.top / "Elsewhere", target_is_directory=True)
        self.assert_check(1, "Assets/Linked/linked.spy:1:4: error")

    def test_warnings_are_counted_and_shown_when_asked(self):
        self.write("Assets/warn.spy", "#! warning unused\n")
        self.assertNotIn("unused", self.assert_check(0, "1 warnings (--warnings shows them)"))
        self.assert_check(0, "Assets/warn.spy:1:4: warning SPY0200: unused", arguments=["--warnings"])

    def test_no_sources_is_ok(self):
        (self.project / "Assets/Scripts/good.spy").unlink()
        self.assert_check(0, "no .spy files")

    def test_source_that_sharpyc_skips_is_named(self):
        self.write("Assets/bin/lost.spy", "")
        self.assert_check(0, 'Assets/bin/lost.spy: warning: was not compiled: sharpyc skips folders named "bin"',
                          "ok: 1 .spy files, 0 errors, 0 warnings, 1 files not compiled")


class CannotCheck(ProjectTest):
    def test_no_project_file(self):
        (self.project / "Library/Sharpy/unity.spyproj").unlink()
        self.assert_check(2, "could not check", "Open the project in Unity once")

    def test_no_compiler(self):
        self.settings(customCompilerPath="")
        self.assert_check(2, "Assets > Sharpy > Download Compiler")
        self.settings(customCompilerPath="nowhere/sharpyc")
        self.assert_check(2, "Custom Compiler Path")

    def test_reference_that_is_gone(self):
        self.reference.unlink()
        self.assert_check(2, "Native.dll", "Open the project in Unity")

    def test_compiler_crash_is_not_an_answer(self):
        self.write("Assets/crash.spy", "#! error internal\n#! exit 3\n")
        self.assert_check(2, "exit code 3", "internal")

    def test_failure_without_diagnostics_is_not_an_answer(self):
        self.write("Assets/odd.spy", "#! exit 1\n")
        self.assert_check(2, "exit code 1")

    def test_compiler_that_takes_too_long(self):
        self.write("Assets/slow.spy", "#! sleep 5\n")
        self.settings(compilerTimeoutSeconds=1)
        with mock.patch.object(check, "SHORTEST_TIMEOUT", 2):
            with self.assertRaisesRegex(check.CannotCheck, "sharpyc took longer than 2 seconds"):
                check.check(self.project, False)

    def test_assembly_rebuilt_at_the_same_moment(self):
        self.write("Assets/odd.spy", f"#! rebuild {self.reference}\n#! error Type 'Look' has no member 'focus'\n")
        self.assert_check(2, "Unity compiled at the same moment", "Native.dll")

    def test_crash_of_the_command_itself_is_not_an_error_in_the_sources(self):
        (self.project / "ProjectSettings/SharpySettings.asset").write_bytes(b"  rootNamespace: \xff\n")
        self.assert_check(2, "could not check", "UnicodeDecodeError")

    @unittest.skipIf(os.name == "nt", "Windows has no such signal")
    def test_temporary_folder_is_removed_when_told_to_stop(self):
        self.write("Assets/slow.spy", "#! sleep 60\n")
        process = subprocess.Popen(
            [sys.executable, "-B", str(CHECK)], cwd=self.project, env=dict(os.environ, TMPDIR=str(self.temporary)))
        for _ in range(200):
            # The stand-in has made this: it runs.
            if list(self.temporary.glob("*/bin")):
                break
            time.sleep(0.1)
        process.terminate()
        self.assertEqual(2, process.wait(30))
        self.assertEqual([], list(self.temporary.iterdir()))

    def test_folder_that_does_not_exist(self):
        self.assert_check(2, "Nowhere is not a folder", arguments=["--project", "Nowhere"])

    def test_not_a_unity_project(self):
        self.assert_check(2, "not in a Unity project", cwd=self.top)


class Compiler(ProjectTest):
    def install(self, folder):
        return self.write(f"Library/SharpyCompiler/{folder}/sharpyc", "")

    def test_managed_install_of_the_pinned_version(self):
        version = check.editor_constant("SharpyToolchain.cs", "Version")
        self.install("0.1.0/" + check.host_rid())
        self.install(f"{version}/{check.host_rid()}.staging-1")
        self.install(f"{version}/zz-platform")
        expected = self.install(f"{version}/{check.host_rid()}")
        self.assertEqual(expected, check.find_compiler(self.project, {}))
        expected.unlink()
        self.assertEqual("zz-platform", check.find_compiler(self.project, {}).parent.name)


class OutdatedAssembly(ProjectTest):
    def setUp(self):
        super().setUp()
        self.set_age(self.reference, 100)
        self.write("Assets/Native/Native.asmdef", '{ "name": "Native" }')
        self.write("Assets/Native/Native.asmdef.meta", "fileFormatVersion: 2\nguid: 0123abcd\n")

    def test_newer_script_is_named_and_the_answer_stays(self):
        self.write("Assets/Native/Sub/Look.cs", "", age=50)
        note = "Library/ScriptAssemblies/Native.dll is out of date with Assets/Native/Sub/Look.cs."
        self.assert_check(0, note, "let Unity compile first")
        self.write("Assets/bad.spy", "#! error Type 'Look' has no member 'focus'\n")
        self.assert_check(1, note)

    def test_current_assembly_is_not_mentioned(self):
        self.write("Assets/Native/Look.cs", "", age=150)
        self.assertNotIn("out of date", self.assert_check(0))

    def test_only_its_own_scripts_count(self):
        self.write("Assets/Other.cs", "", age=50)
        self.write("Assets/Native/Tests/Tests.asmdef", '{ "name": "Tests" }')
        self.write("Assets/Native/Tests/Test.cs", "", age=50)
        self.write("Assets/Native/Ignored~/Draft.cs", "", age=50)
        self.assertNotIn("out of date", self.assert_check(0))

    def test_generated_scripts_do_not_count(self):
        self.write("Assets/Native/Generated/good.cs", "", age=50)
        self.assert_check(0, "out of date with Assets/Native/Generated/good.cs")
        self.settings(generatedOutputPath="Assets/Native/Generated")
        self.assertNotIn("out of date", self.assert_check(0))

    def test_plugins_without_a_definition(self):
        self.write_project_file(self.write("Library/ScriptAssemblies/Assembly-CSharp-firstpass.dll", "", age=100))
        self.write("Assets/Plugins/Editor/Tool.cs", "", age=50)
        self.assertNotIn("out of date", self.assert_check(0))
        self.write("Assets/Plugins/Sound/Sound.cs", "", age=50)
        self.assert_check(0, "firstpass.dll is out of date with Assets/Plugins/Sound/Sound.cs.")

    def test_assembly_reference_adds_scripts(self):
        for number, reference in enumerate(("Native", "GUID:0123abcd")):
            with self.subTest(reference):
                self.write(f"Assets/More{number}/More.asmref", '{ "reference": "%s" }' % reference)
                script = self.write(f"Assets/More{number}/More.cs", "", age=50)
                self.assert_check(0, f"out of date with Assets/More{number}/More.cs")
                script.unlink()

    def test_second_checkout_that_uses_the_dll_of_the_first(self):
        first = self.top / "First"
        dll = first / "Library/ScriptAssemblies/Native.dll"
        script = first / "Assets/Native/Look.cs"
        for path in (dll, script):
            path.parent.mkdir(parents=True)
            path.write_text("one")
        self.set_age(dll, 100)
        self.set_age(script, 150)
        self.write_project_file(dll)

        self.write("Assets/Native/Look.cs", "one", age=50)
        self.assertNotIn("out of date", self.assert_check(0))
        # What counts is the text there, not the times here.
        for age in (50, 150):
            self.write("Assets/Native/Look.cs", "two", age=age)
            self.assert_check(0, "out of date with Assets/Native/Look.cs")
        self.write("Assets/Native/Look.cs", "one")
        self.write("Assets/Native/New.cs", "", age=150)
        self.assert_check(0, "out of date with Assets/Native/New.cs")

    def test_script_that_a_checkout_made_new(self):
        script = self.write("Assets/Native/Look.cs", "class Look { }\r\n", age=50)
        debug = self.reference.with_suffix(".pdb")
        debug.write_bytes(b"BSJB Look.cs " + hashlib.sha256(script.read_bytes()).digest() + b" more")
        self.assertNotIn("out of date", self.assert_check(0))
        self.write("Assets/Native/Look.cs", "class Look { int focus; }\n", age=50)
        self.assert_check(0, "out of date with Assets/Native/Look.cs")


class StandardLibrary(ProjectTest):
    def test_import_is_refused_where_it_stands(self):
        self.write("Assets/sums.spy", "# sums\n" + MATH)
        self.assert_check(1, "Assets/sums.spy:2:8: error: uses the Sharpy stdlib module 'math'",
                          "Assets > Sharpy > Install Stdlib (experimental)")

    def test_import_is_fine_when_installed(self):
        self.write("Assets/sums.spy", MATH)
        dll = self.write("Assets/Plugins/Sharpy.Stdlib/Sharpy.Stdlib.dll", "")
        self.assert_check(0)
        dll.unlink()
        self.assert_check(1)
        self.write("../shared/Sharpy.Stdlib.dll", "")
        self.write("Packages/manifest.json", '{ "dependencies": { "a": "1.0.0", "b": "file:../../shared" } }')
        self.assert_check(0)

    def test_dll_in_a_package_that_was_removed(self):
        self.write("Assets/sums.spy", MATH)
        self.write("Library/PackageCache/com.example.stdlib@0123/Sharpy.Stdlib.dll", "")
        self.assert_check(0)
        self.write("Packages/packages-lock.json", '{ "dependencies": { "com.example.stdlib": { "version": "1.0.0" } } }')
        self.assert_check(0)
        self.write("Packages/packages-lock.json", '{ "dependencies": { "com.example.other": { "version": "1.0.0" } } }')
        self.assert_check(1)

    def test_text_is_not_the_stdlib(self):
        self.write("Assets/text.spy", '#! cs return "a \\" Sharpy.Json" + \'"\' + "Sharpy.Json";\n')
        self.assert_check(0)
        self.write("Assets/text.spy", '#! cs return "a" + Sharpy.Json.Dumps("b") + $"{x}";\n')
        self.assert_check(1, "'json'")
        self.write("Assets/text.spy", '#! cs return $"{Sharpy.Json.Dumps(x)}";\n')
        self.assert_check(1, "'json'")

    def test_own_types_and_comments_are_not_the_stdlib(self):
        self.write("Assets/own.spy", "#! cs // Sharpy.Json\n#! cs new Game.Sharpy.Json(new Sharpy.List<int>());\n")
        self.assert_check(0)


class Settings(ProjectTest):
    def test_values_as_unity_writes_them(self):
        self.write("ProjectSettings/SharpySettings.asset", "\n".join((
            "MonoBehaviour:",
            "  m_Script: {fileID: 11500000, guid: d489, type: 3}",
            "  rootNamespace: ",
            "  generatedOutputPath: 'Assets/It''s'",
            '  customCompilerPath: "/a/\\xE9/\\u0111"',
            "  additionalModulePaths:",
            "  - ../Shared and",
            "    folded",
            "  - ",
            "  additionalReferences: []",
            "")))
        settings = check.read_settings(self.project)
        self.assertEqual("", check.text_setting(settings, "rootNamespace"))
        self.assertEqual("Assets/It's", check.text_setting(settings, "generatedOutputPath"))
        self.assertEqual("/a/\u00e9/\u0111", check.text_setting(settings, "customCompilerPath"))
        self.assertEqual(["../Shared and folded"], check.list_setting(settings, "additionalModulePaths"))
        self.assertEqual([], check.list_setting(settings, "additionalReferences"))

    def test_timeout_is_two_minutes_or_the_longer_one_of_the_settings(self):
        self.assertEqual(120, check.timeout_setting({}))
        for seconds, expected in ((0, 120), (30, 120), (300, 300)):
            with self.subTest(seconds):
                self.settings(compilerTimeoutSeconds=seconds)
                self.assertEqual(expected, check.timeout_setting(check.read_settings(self.project)))

    def test_escapes_in_double_quotes(self):
        for written, value in (
                (r'"D:\\xEd\\Spi\xEAle"', "D:\\xEd\\Spi\u00eale"),
                (r'"Tr\xE0 \u0111\U0001F600\uD83D\uDE00"', "Tr\u00e0 \u0111\U0001F600\U0001F600"),
                (r'"a\  \"b\"\t"', 'a  "b"\t')):
            with self.subTest(written):
                self.assertEqual(value, check.unquote(written))

    def test_timeout_that_is_too_long_for_the_system(self):
        self.settings(compilerTimeoutSeconds=2**31 - 1)
        self.assert_check(0)

    def test_root_namespace_reaches_the_compiler(self):
        self.write("Assets/odd.spy", "#! exit 3\n")
        self.assert_check(2, "namespace SharpyScripts")
        self.settings(rootNamespace="MyGame")
        self.assert_check(2, "namespace MyGame")


class ModulePaths(ProjectTest):
    def test_folder_outside_assets_is_compiled_and_named(self):
        self.write("../Shared/pkg/helper.spy", "#! error no\n")
        self.write("../Shared/.git/hidden.spy", "#! error hidden\n")
        self.settings(additionalModulePaths=["../Shared", "../Shared/pkg", "Assets/Scripts"])
        output = self.assert_check(1, "2 .spy files, 1 errors")
        self.assertIn((self.top / "Shared/pkg/helper.spy").as_posix() + ":1:4: error SPY0200: no", output.splitlines())

    def test_same_name_twice(self):
        for folder in ("a", "b"):
            self.write(f"../{folder}/Shared/{folder}.spy", "")
        sources, modules = check.collect_sources(self.project, ["../a/Shared", "../b/Shared"])
        self.assertIn("External/Shared/a.spy", sources)
        self.assertIn("External/Shared_2/b.spy", sources)
        self.assertEqual(["External/Shared", "External/Shared_2"], [Path(path).as_posix() for path in modules])

    def test_project_inside_a_module_path_is_not_compiled_twice(self):
        self.write("Library/Sharpy/src/copy.spy", "")
        self.write("Tools/tool.spy", "")
        sources, _ = check.collect_sources(self.project, ["."])
        self.assertEqual({"Scripts/good.spy", "External/My Game/Tools/tool.spy"}, set(sources))

    def test_missing_folder(self):
        self.settings(additionalModulePaths=["../Gone"])
        self.assert_check(2, "Gone does not exist")
        # Also inside another one, where the editor refuses it too.
        self.write("../Shared/helper.spy", "")
        self.settings(additionalModulePaths=["../Shared", "../Shared/Gone"])
        self.assert_check(2, "Gone does not exist")

    def test_same_folder_in_another_case(self):
        # Is one folder on macOS and Windows; the editor ignores case everywhere.
        self.write("../Shared/helper.spy", "")
        self.write("../shared/helper.spy", "")
        sources, modules = check.collect_sources(self.project, ["../Shared", "../shared"])
        self.assertEqual({"Scripts/good.spy", "External/Shared/helper.spy"}, set(sources))
        self.assertEqual(["External/Shared"] * 2, [Path(path).as_posix() for path in modules])

    def test_folder_inside_assets_in_another_case(self):
        _, modules = check.collect_sources(self.project, ["assets/Scripts", "Assets"])
        self.assertEqual(["Scripts", "."], modules)

    def test_letters_with_diacritics(self):
        shared = self.write("../Đồ chung/bánh.spy", "#! error no\n").resolve()
        self.write("Assets/Cảnh/phở.spy", "#! lowercase no\n")
        self.settings(additionalModulePaths=[r'"../\u0110\u1ED3 chung"'])
        self.assert_check(1, "Assets/Cảnh/phở.spy:1:4: error", shared.as_posix() + ":1:4: error")


class SameRulesAsTheEditor(unittest.TestCase):
    """What check.py repeats from the C# must not drift away from it."""

    def source(self, name):
        return (ROOT / "Editor" / name).read_text(encoding="utf-8")

    def test_patterns(self):
        for name, constant, pattern in (
                ("SharpyStdlibDetector.cs", "SharpyNamePattern", check.SHARPY_NAME),
                ("SharpyDiagnosticParser.cs", "HeaderPattern", check.HEADER),
                ("SharpyDiagnosticParser.cs", "LocationPattern", check.LOCATION)):
            with self.subTest(constant):
                self.assertEqual(read_cs_verbatim_regex(self.source(name), constant, name).pattern, pattern.pattern)

    def test_values(self):
        name = "SharpyProjectCompiler.cs"
        self.assertEqual(check.SKIPPED_FOLDERS, tuple(read_cs_string_array(self.source(name), "SkippedSegments", name)))
        timeout = re.search(r"DefaultCompilerTimeoutSeconds = (\d+);", self.source("SharpySettings.cs")).group(1)
        self.assertLessEqual(int(timeout), check.SHORTEST_TIMEOUT)
        self.assertIn(f'string generatedOutputPath = "{check.DEFAULT_OUTPUT}";', self.source("SharpySettings.cs"))

    def test_ignored_names(self):
        for name in ("a.cs", ".git", "Samples~", "CVS", "a.TMP", "tmp"):
            self.assertEqual(is_skipped_name(name), check.is_ignored(name), name)

    def test_module_paths(self):
        """collect_sources is a port of these methods. If this fails, the C# has
        changed: change collect_sources too, add a test, then put the new number here."""
        code = self.source("SharpyExternalSources.cs")
        code = code[code.index("public static SharpyExternalSources Find("):code.index("public bool Contains(")]
        code = re.sub(r"//.*", "", code)
        digest = hashlib.sha256("".join(code.split()).encode()).hexdigest()
        self.assertEqual("66b9eb1892834891", digest[:16])

    def test_command_line(self):
        self.assertIn('$"project \\"{spyprojPath}\\" --emit-cs-to \\"{outputDir}\\" --no-deps"',
                      self.source("SharpyCompilerBridge.cs"))


class Documentation(ProjectTest):
    def test_command_as_the_readme_has_it(self):
        """The line for this system, in the shell it is for, on a package in Library/PackageCache."""
        line = {"nt": "python (Resolve-Path Library/PackageCache/com.antonsynd.sharpy@*/Tools~/check.py)"}.get(
            os.name, "python3 Library/PackageCache/com.antonsynd.sharpy@*/Tools~/check.py")
        for page in ("README.md", "Documentation~/index.md"):
            self.assertIn(line, (ROOT / page).read_text(encoding="utf-8").splitlines())

        package = self.project / "Library/PackageCache/com.antonsynd.sharpy@0123456789ab"
        shutil.copytree(ROOT / "Editor", package / "Editor")
        (package / "Tools~").mkdir()
        shutil.copy(CHECK, package / "Tools~")
        before = sorted(package.rglob("*"))

        shell = ["powershell", "-NoProfile", "-Command"] if os.name == "nt" else ["sh", "-c"]
        path = os.path.dirname(sys.executable) + os.pathsep + os.environ["PATH"]
        result = subprocess.run([*shell, line], cwd=self.project, env=dict(os.environ, PATH=path),
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8")
        self.assertEqual((0, "ok: 1 .spy files, 0 errors, 0 warnings\n"), (result.returncode, result.stdout))
        self.assertEqual(before, sorted(package.rglob("*")))


@unittest.skipUnless(os.environ.get("SHARPYC"), "SHARPYC does not name a sharpyc")
class RealCompiler(ProjectTest):
    def compiler(self):
        return Path(os.environ["SHARPYC"]).resolve()

    def setUp(self):
        super().setUp()
        self.write_project_file()
        self.write("Assets/Scripts/Core/greeting.spy", 'def greet(name: str) -> str:\n    return "Hello, " + name\n')
        self.write("Assets/Scripts/hello.spy",
                   'from .Core.greeting import greet\n\ndef hello() -> str:\n    return greet("you")\n')

    def test_good_project(self):
        self.assert_check(0, "ok: 3 .spy files, 0 errors")

    def test_error_in_an_imported_file(self):
        self.write("Assets/Scripts/Core/greeting.spy", 'def greet(name: str) -> str:\n    return "Hello, " + nmae\n')
        self.assert_check(1, "Assets/Scripts/Core/greeting.spy:2:24: error SPY0200:")

    def test_letters_with_diacritics(self):
        self.write("Assets/Cảnh/phở.spy", "x: int = nmae\n")
        self.assert_check(1, "Assets/Cảnh/phở.spy:1:10: error SPY0200:")

    def test_standard_library(self):
        self.write("Assets/sums.spy", "import math\n\ndef root() -> float:\n    return math.sqrt(2.0)\n")
        self.assert_check(1, "Assets/sums.spy:1:8: error: uses the Sharpy stdlib module 'math'")

    def test_module_path_outside_assets(self):
        self.write("../Shared/pkg/helper.spy", "def one() -> int:\n    return 1\n")
        self.write("Assets/uses.spy", "from pkg.helper import one\n\ndef two() -> int:\n    return one() + 1\n")
        self.assert_check(1, "Assets/uses.spy:1:")
        self.settings(additionalModulePaths=["../Shared"])
        self.assert_check(0, "ok: 5 .spy files")


if __name__ == "__main__":
    unittest.main()
