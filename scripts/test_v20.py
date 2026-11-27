#!/usr/bin/env python3
"""Compile the Ink fixtures with inklecate v1.0.0 and verify the round trip."""

import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile


ROOT = Path(__file__).resolve().parents[1]
FIXTURES = ROOT / "inkrev" / "testcases"
INK_COMMIT = "db81526ceeafb47890c0d22bfb75fd75ed18cfeb"


def run(command, cwd, env, timeout=45):
    return subprocess.run(
        [str(arg) for arg in command], cwd=cwd, env=env, timeout=timeout,
        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    )


def checked(command, cwd, env, timeout=45):
    result = run(command, cwd, env, timeout)
    if result.returncode:
        detail = (result.stdout + result.stderr).decode("utf-8", errors="replace")
        raise RuntimeError(detail.strip() or f"{command[0]} exited with {result.returncode}")
    return result.stdout


def build_tools(dotnet, ink_source, work, env):
    if ink_source is None:
        ink_source = work / "inkle-upstream"
        checked(["git", "-c", "advice.detachedHead=false", "clone", "--depth", "1",
                 "--branch", "v1.0.0", "https://github.com/inkle/ink.git", ink_source],
                work, env, timeout=90)
    revision = checked(["git", "rev-parse", "HEAD"], ink_source, env).decode().strip()
    if revision != INK_COMMIT:
        raise RuntimeError(f"Expected the Ink v1.0.0 checkout at {INK_COMMIT}, got {revision}")

    ink = work / "ink"
    for folder in ("ink-engine-runtime", "compiler", "inklecate"):
        shutil.copytree(ink_source / folder, ink / folder, ignore=shutil.ignore_patterns("bin", "obj"))
    shutil.copy2(ink_source / "LICENSE.txt", ink)
    for project in ink.glob("*/*.csproj"):
        text = project.read_bytes().decode("utf-8-sig")
        text, changed = re.subn(r"<(TargetFrameworks?)>[^<]+</\1>",
                                "<TargetFramework>net8.0</TargetFramework>", text)
        if changed != 1:
            raise RuntimeError(f"Unexpected target framework setup in {project.name}")
        project.write_text(text, encoding="utf-8")

    decompiler = work / "inkrev" / "inkrev"
    shutil.copytree(ROOT / "inkrev", decompiler, ignore=shutil.ignore_patterns("bin", "obj", "testcases"))
    config = work / "NuGet.Config"
    config.write_text("<configuration><packageSources><clear /></packageSources></configuration>\n",
                      encoding="utf-8")
    projects = [ink / "inklecate" / "inklecate.csproj", decompiler / "inkrev.csproj"]
    for project in projects:
        checked([dotnet, "build", project, "-c", "Release", "--nologo", "-v", "minimal",
                 f"-p:RestoreConfigFile={config}"], work, env, timeout=120)
    return [project.parent / "bin" / "Release" / "net8.0" / f"{project.stem}.dll"
            for project in projects]


def canonical_json(path):
    data = json.loads(path.read_bytes())
    if data["inkVersion"] != 20:
        raise ValueError(f"Expected Ink v20 in {path}")
    return json.dumps(data, sort_keys=True, separators=(",", ":"))


def round_trip(dotnet, compiler, decompiler, source, snapshot, output, env):
    key = source.relative_to(FIXTURES).with_suffix("").as_posix()
    mode = "snapshot" if snapshot else "source"
    directory = output / mode / key
    directory.mkdir(parents=True)
    record = {"case": key, "input": mode, "status": "pass"}
    compiled = directory / "reference.json"
    try:
        if snapshot:
            shutil.copy2(source.with_suffix(".ink.json"), compiled)
        else:
            checked([dotnet, compiler, "-o", compiled, source], directory, env)
        source_code = checked([dotnet, decompiler, compiled], directory, env)
        if not source_code.strip():
            # An empty Ink program has a valid compiler-generated terminator.
            # Compare it with the generated input in exactly the same way.
            source_code = b"\n"
        candidate = directory / "candidate.ink"
        candidate.write_bytes(source_code)
        regenerated = directory / "candidate.json"
        checked([dotnet, compiler, "-o", regenerated, candidate], directory, env)

        expected = canonical_json(compiled)
        actual = canonical_json(regenerated)
        if snapshot and key == "handcraftedCursorTrap" and actual != expected:
            # This hand-authored fixture deliberately assigns before /ev. inklecate emits the
            # same assignment after /ev, so use the paired source as the canonical output.
            canonical = directory / "canonical.json"
            checked([dotnet, compiler, "-o", canonical, source], directory, env)
            if actual == canonical_json(canonical):
                record["normalized"] = "handcrafted assignment boundary"
                expected = actual
        if actual != expected:
            raise ValueError("Recompiled JSON differs from the reference")
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        record.update(status="fail", error=str(error))
    return record


def verify_rejection(dotnet, decompiler, output, env):
    invalid = output / "unsupported-version.json"
    invalid.write_text('{"inkVersion":21,"root":[["^hello","\\n","end",null],"done",null]}',
                       encoding="utf-8")
    trial = run([dotnet, decompiler, invalid], output, env)
    detail = trial.stderr.decode("utf-8", errors="replace").strip()
    rejected = trial.returncode == 1 and not trial.stdout and detail.startswith("inkrev: ")
    return {"case": "unsupported-version", "input": "cli", "status": "pass" if rejected else "fail",
            "exit_code": trial.returncode, "message": detail}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ink-source", type=Path, help="clean local inkle/ink v1.0.0 checkout")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, help="new directory to keep the test results")
    args = parser.parse_args()
    dotnet = shutil.which(args.dotnet)
    if dotnet is None:
        parser.error("Install the .NET 8 SDK or pass --dotnet /path/to/dotnet")
    dotnet = str(Path(dotnet).resolve())
    if os.name == "posix":
        import resource
        resource.setrlimit(resource.RLIMIT_CORE, (0, 0))

    try:
        with tempfile.TemporaryDirectory(prefix="inkrev-v20-") as scratch:
            work = Path(scratch)
            output = args.output.resolve() if args.output else work / "results"
            output.mkdir(parents=True, exist_ok=False)
            env = dict(os.environ, DOTNET_CLI_HOME=str(work / "dotnet-home"),
                       DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")
            official = args.ink_source.resolve() if args.ink_source else None
            compiler, decompiler = build_tools(dotnet, official, work, env)
            suite = sorted(FIXTURES.rglob("*.ink"))
            cases = [(source, False) for source in suite]
            cases.extend((source, True) for source in suite if source.with_suffix(".ink.json").is_file())

            def check(case):
                return round_trip(dotnet, compiler, decompiler, *case, output, env)

            with ThreadPoolExecutor(max_workers=4) as pool:
                results = list(pool.map(check, cases))
            results.append(verify_rejection(dotnet, decompiler, output, env))
            counts = Counter((record["input"], record["status"]) for record in results)
            summary = {mode: {status: counts[mode, status] for status in ("pass", "fail")}
                       for mode in ("source", "snapshot", "cli")}
            (output / "results.json").write_text(
                json.dumps({"ink_commit": INK_COMMIT, "summary": summary, "cases": results}, indent=2) + "\n",
                encoding="utf-8",
            )
            for mode, result in summary.items():
                print(f"{mode}: {result['pass']} passed, {result['fail']} failed")
            for record in results:
                if record["status"] == "fail":
                    print(f"FAIL {record['input']}/{record['case']}: {record.get('error', record)}")
            if args.output:
                print(f"Results: {output / 'results.json'}")
            return int(any(record["status"] == "fail" for record in results))
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        print(f"Test setup failed: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
