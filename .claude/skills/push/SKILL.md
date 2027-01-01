---
name: push
description: Push current branch to remote with safety checks
argument-hint: "[--close-issues 123,456]"
---

Push the current branch to the remote after verifying it's safe to do so, and optionally close GitHub issues.

**Usage:**
- `/push` — push current branch
- `/push --close-issues 5,6` — push and close the specified issues

## Argument Handling

Parse `$ARGUMENTS` for:
- `--close-issues` — comma-separated list of issue numbers to close after pushing

## Steps

### 1. Pre-flight checks

Run these in parallel:
- `git status` — check for uncommitted changes
- `git branch --show-current` — get current branch name
- `git log @{u}..HEAD --oneline 2>/dev/null || echo "no upstream"` — show commits that will be pushed

### 2. Warn if needed

- If there are uncommitted changes, warn the user and suggest `/commit` first
- If the branch is `mainline`, **stop**: `mainline` takes pull requests only (CLAUDE.md, "Pull Requests and Reviews"). Push a branch and open a pull request
- If on `mainline` branch with force-push, refuse and explain the risk
- If no unpushed commits, report "Already up to date" and stop

### 2.5. Pre-push gates

Catch what CI would fail on **before** pushing. Pick the gates from the files the outgoing commits touch (`git diff --name-only @{u}..HEAD`, or `origin/mainline..HEAD` when there is no upstream):

| Commits touch | Run |
|---------------|-----|
| any `.cs` or `.asmdef` file, or `Plugins/` | `PYTHONPATH=Tools~ python3 -m build_tools smoke-compile` (CI's license-free `smoke` job — compiles every asmdef against Unity's DLLs; needs a local Unity editor install or `--unity-path`) |
| any `.cs` file | `PYTHONPATH=Tools~ python3 -m build_tools format --check` — whole repo, not just the files you touched: a file someone else created slips through per-file formatting |
| `Samples~/`, `Editor/SharpyProjectFile.cs`, `SharpyProjectCompiler.cs`, `SharpyReferenceProvider.cs`, `SharpyLineDirectives.cs` or `SharpyToolchain.cs` | `PYTHONPATH=Tools~ python3 -m build_tools smoke-sample` (CI's `smoke` job — compiles the sample with the pinned sharpyc, then Unity's csc; reads the spyproj constants, denylist and `#line` regex from those files) |
| `Tools~/check.py`, `Tools~/tests/` or any `Editor/*.cs` file | `SHARPYC=<path to the pinned sharpyc> python3 -m unittest discover -s Tools~/tests` (CI's `check-command` job — the check command repeats rules of the plugin and reads constants from `Editor/*.cs`; without `SHARPYC` the tests with the real compiler are skipped: say so) |
| any added, deleted or renamed file, or any `.meta` | `PYTHONPATH=Tools~ python3 -m build_tools check-metas` (CI's `validate` job — every asset Unity imports needs a tracked `.meta`, and no `.meta` may be orphaned) |
| `package.json` | `python3 -c "import json; json.load(open('package.json'))"` (CI's `validate` job) |
| `.github/workflows/*.yml` | `python3 -c "import yaml,sys; [yaml.safe_load(open(f)) for f in sys.argv[1:]]" .github/workflows/*.yml` |

- If a gate fails, stop: fix it (for formatting run `PYTHONPATH=Tools~ python3 -m build_tools format`), commit the fix with `/commit`, and re-run the gate.
- If smoke-compile cannot find a Unity install, say so and ask whether to push anyway — never report it as passed.

### 3. Push

```bash
git push -u origin <branch>
```

If the push fails due to diverged history, **do not force push**. Instead, report the error and suggest `git pull --rebase` or ask the user how to proceed.

### 4. Close issues (if requested)

If `--close-issues` was provided, close each issue:

```bash
gh issue close <number> --reason completed
```

Report which issues were closed.

### 5. Report

Show:
- Branch name pushed
- Number of commits pushed
- Remote URL
- Any issues closed
