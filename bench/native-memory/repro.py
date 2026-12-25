#!/usr/bin/env python3
"""Grow an fshw daemon outside the GC and name what holds the memory (macOS). See README.md.

repro.py gen TREE [--files N]
repro.py drive TREE OUT --cli FsHotWatch.Cli.dll --analyzers DIR [--analyzers DIR] [--cap-gb G]
"""

from __future__ import annotations

import argparse
import bisect
import json
import os
import re
import signal
import subprocess
import time
from collections import Counter, defaultdict
from dataclasses import dataclass
from pathlib import Path

GB = 2**30
PROJECTS = (("Core", 0.23), ("App", 0.23), ("UnitTests", 0.27), ("DbTests", 0.27))
TEST_PROJECTS = ("UnitTests", "DbTests")
BUILD_SECS = 600  # longer than --secs, so the whole re-check runs beside the build
QUIET_SECS = 30  # settled: this long without a check started or a record filed
WARM_ROUNDS = 5


def project_dir(name: str) -> str:
    return f"{'tests' if name in TEST_PROJECTS else 'src'}/{name}"


def source(project: str, i: int) -> str:
    """A small file, so that the compiler's own (managed) memory stays small."""
    prior = f"Synth.{project}.F{i // 2:04d}.f 1" if i else "1"
    return (
        f"module Synth.{project}.F{i:04d}\n\nopen Synth.DbTypes\n\n"
        f"let f (x: int) = x + {i}\n"
        f"let g (r: Row) = f r.Id + {prior}\n"
    )


def gen(tree: Path, files: int) -> None:
    done: list[str] = []
    for name, share in PROJECTS:
        d = tree / project_dir(name)
        d.mkdir(parents=True)
        n = round(files * share)
        compiled = [f"F{i:04d}.fs" for i in range(n)]
        for i, file in enumerate(compiled):
            (d / file).write_text(source(name, i))
        if name == "Core":
            compiled.insert(0, "DbTypes.fs")
            (d / "DbTypes.fs").write_text(
                "module Synth.DbTypes\n\ntype Row = { Id: int }\n"
            )
        items = [f'<Compile Include="{f}" />' for f in compiled]
        # a test project references the two src projects, App references Core
        refs = done[:2]
        items += [
            f'<ProjectReference Include="../../{project_dir(r)}/{r}.fsproj" />'
            for r in refs
        ]
        (d / f"{name}.fsproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk">\n<PropertyGroup><TargetFramework>net10.0'
            "</TargetFramework></PropertyGroup>\n<ItemGroup>\n"
            + "\n".join(items)
            + "\n</ItemGroup>\n</Project>\n"
        )
        done.append(name)
    projects = "\n".join(
        f'<Project Path="{project_dir(p)}/{p}.fsproj" />' for p in done
    )
    (tree / "Synth.slnx").write_text(f"<Solution>\n{projects}\n</Solution>\n")
    (tree / ".gitignore").write_text("bin/\nobj/\n.fshw/\n")


def configure(tree: Path, analyzers: list[Path], edited: Path, checks: int) -> None:
    """`edited` exists once the scan is over: the scan waits for its build, so that one is instant."""
    build = tree / "build.sh"
    build.write_text(f"if [ -e '{edited}' ]; then sleep {BUILD_SECS}; fi\n")
    tests = [
        {
            "project": p,
            "command": "true",
            "filterTemplate": "{classes}",
            "coverage": False,
        }
        for p in TEST_PROJECTS
    ]
    config = {
        "build": {"command": "sh", "args": "build.sh"},
        "format": False,
        "lint": False,
        "idleExitMin": False,
        "checkRecords": True,
        "optionsRecords": True,
        "checker": {"maxConcurrentChecks": checks},
        "analyzers": {"paths": [str(p.resolve()) for p in analyzers]},
        "tests": {"projects": tests},
    }
    (tree / ".fshw.json").write_text(json.dumps(config, indent=2) + "\n")


@dataclass(frozen=True)
class Sample:
    footprint: int
    malloc: int

    def show(self) -> str:
        return f"footprint {self.footprint / GB:6.2f} GB, malloc {self.malloc / GB:6.2f} GB"


def sample(pid: int, scratch: Path) -> Sample:
    while True:
        command = ["footprint", "-j", scratch, str(pid)]
        subprocess.run(command, check=True, capture_output=True)
        process = json.loads(scratch.read_text())["processes"][0]
        if "footprint" in process:
            break
        time.sleep(0.2)  # read in the middle of the dotnet shim's exec: no total
    malloc = sum(
        c["dirty"]  # includes what is swapped
        for name, c in process["categories"].items()
        if name.startswith("Malloc")
    )
    return Sample(process["footprint"], malloc)


class PerfMap:
    """The names .NET wrote for the code it compiled, by address."""

    def __init__(self, path: Path) -> None:
        rows = (r.split(" ", 2) for r in path.read_text(errors="replace").splitlines())
        methods = sorted(
            (int(start, 16), int(size, 16), name) for start, size, name in rows
        )
        self.starts = [m[0] for m in methods]
        self.methods = methods

    def name(self, address: int) -> str:
        i = bisect.bisect_right(self.starts, address) - 1
        if i < 0 or address >= self.methods[i][0] + self.methods[i][1]:
            return "(unnamed)"
        # "instance uint8[] [Assembly] Type::Method(args)[Tier]": keep "Type::Method"
        return self.methods[i][2].split("(")[0].split()[-1]


# `malloc_history -allBySize` offers its stacks only as this text; parsed once, here.
STACK = re.compile(r"(\d+) calls? for (\d+) bytes: (.*)")
FRAME = re.compile(r"(0x[0-9a-f]+) \((.*?)\) (.*)")


def allocators(history: Path, names: PerfMap) -> str:
    """Live malloc blocks by the function that allocated them, and who calls the largest one."""
    blocks: Counter[str] = Counter()
    held: Counter[str] = Counter()
    callers: dict[str, Counter[str]] = defaultdict(Counter)
    with history.open(errors="replace") as lines:
        for stack in filter(None, map(STACK.match, lines)):
            frames = [f.groups() for f in map(FRAME.match, stack[3].split(" | ")) if f]
            if not any(
                library == "libsystem_malloc.dylib" for _, library, _ in frames[-6:]
            ):
                continue  # a mapped region, not a malloc block
            called = [
                (
                    names.name(int(address, 16))
                    if library == "???"
                    else name.split("(")[0].strip()
                )
                for address, library, name in reversed(frames)
                if library != "libsystem_malloc.dylib"
                and not name.startswith("operator new")
            ]
            size, allocator = int(stack[2]), called[0]
            blocks[allocator] += int(stack[1])
            held[allocator] += size
            compiler = [
                c for c in called if c.startswith(("FSharp.Compiler", "Internal.Util"))
            ]
            callers[allocator][" < ".join(compiler[:3]) or "(no compiler frame)"] += (
                size
            )
    rows = [f"live malloc: {held.total() / GB:.2f} GB in {blocks.total():,} blocks"]
    rows += [f"{b / GB:6.2f} GB {blocks[a]:>12,}  {a}" for a, b in held.most_common(8)]
    largest = held.most_common(1)[0][0]
    rows.append(f"compiler frames that call {largest}:")
    rows += [f"{b / GB:6.2f} GB  {c}" for c, b in callers[largest].most_common(8)]
    return "\n".join(rows) + "\n"


class Daemon:
    """One daemon on the tree, sampled while it runs and killed at the end."""

    def __init__(
        self, cli: Path, tree: Path, out: Path, name: str, env: dict[str, str]
    ) -> None:
        self.name, self.tree = name, tree
        self.log, self.scratch = out / f"{name}.out", out / "footprint.json"
        # beside the tree, so that the measured daemon finds what the warming one filed
        self.env = (
            os.environ
            | {
                "FSHW_CACHE_HOME": f"{tree.resolve()}-cache",
                "FSHW_STATE_HOME": f"{tree.resolve()}-state",
            }
            | env
        )
        self.command = ["dotnet", str(cli)]
        self.began = time.monotonic()
        with self.log.open("w") as sink:
            self.process = subprocess.Popen(
                [*self.command, "start"],
                cwd=tree,
                env=self.env,
                stdout=sink,
                stderr=sink,
            )
        self.samples = (out / "samples.log").open("a")

    def note(self, phase: str) -> Sample:
        now = sample(self.process.pid, self.scratch)
        elapsed = time.monotonic() - self.began
        line = f"{self.name:8} {elapsed:4.0f}s {phase:5} {now.show()}"
        print(line, file=self.samples, flush=True)
        print(line, flush=True)
        return now

    def logged(self, text: str) -> int:
        return self.log.read_text(errors="replace").count(text)

    def wait_quiet(self) -> None:
        """Late file events start further rounds of checks after the scan."""
        seen, since = (-1, -1), time.monotonic()
        while time.monotonic() - since < QUIET_SECS:
            if self.process.poll() is not None or time.monotonic() - self.began > 1500:
                raise SystemExit(f"the daemon did not settle: see {self.log}")
            now = (self.logged("check start"), self.logged("check record(s) in"))
            if now != seen:
                seen, since = now, time.monotonic()
            time.sleep(1)

    def finish_scan(self, cap: float) -> None:
        while "Checked " not in self.log.read_text(errors="replace"):
            if self.process.poll() is not None or time.monotonic() - self.began > 1500:
                raise SystemExit(f"the scan did not finish: see {self.log}")
            if self.note("scan").footprint > cap * GB:
                raise SystemExit("the scan alone passed the cap")
            time.sleep(2)

    def stop(self) -> None:
        """Ask it to stop, so that it files its records."""
        subprocess.run([*self.command, "stop"], cwd=self.tree, env=self.env, check=True)
        self.process.wait(60)

    def kill(self) -> None:
        self.process.kill()
        self.process.wait()
        self.samples.close()


def warm(tree: Path, out: Path, cli: Path, analyzers: list[Path], cap: float) -> None:
    """Run daemons until one finds every check record, so that the measured one does too.

    One check at a time: with two, the digests already outran the finalizer thread.
    """
    out.mkdir(parents=True)
    configure(tree, analyzers, out / "edited", checks=1)
    for n in range(1, WARM_ROUNDS + 1):
        daemon = Daemon(cli, tree, out, f"warm-{n}", {})
        try:
            daemon.finish_scan(cap)
            daemon.wait_quiet()
            checks = daemon.logged("check start")
            daemon.stop()
        finally:
            daemon.kill()
        print(f"warm round {n}: {checks} checks started", flush=True)
        if checks == 0:
            return
    raise SystemExit(f"still checking files after {WARM_ROUNDS} rounds: see {out}")


def drive(
    tree: Path, out: Path, cli: Path, analyzers: list[Path], cap: float, secs: int
) -> None:
    out.mkdir(parents=True)
    configure(tree, analyzers, out / "edited", checks=os.cpu_count() or 1)
    stacks = {
        "MallocStackLogging": "lite",
        "DOTNET_PerfMapEnabled": "3",  # the map alone, without a jitdump
        "DOTNET_PerfMapJitDumpPath": str(out),
    }
    edited = tree / "src/Core/DbTypes.fs"
    original = edited.read_text()
    daemon = Daemon(cli, tree, out, "measured", stacks)
    pid = daemon.process.pid
    try:
        daemon.finish_scan(cap)
        if daemon.logged("check start"):
            raise SystemExit("the scan checked files: run warm on this tree first")
        settled = daemon.logged("settled epoch=")
        (out / "edited").touch()
        edited.write_text(original + "\ntype Extra = { X: int }\n")
        began = time.monotonic()
        end = "time ran out before the re-check settled"
        while time.monotonic() - began < secs:
            if daemon.note("edit").footprint > cap * GB:
                end = "the footprint passed the cap"
                break
            if daemon.logged("settled epoch=") > settled:
                end = "the re-check settled"
                break
            time.sleep(1)
        checks = daemon.logged("check start")
        ended = (
            f"end: {end} after {time.monotonic() - began:.0f}s, {checks} checks started"
        )
        print(ended, file=daemon.samples, flush=True)
        print(ended, flush=True)
        os.kill(pid, signal.SIGSTOP)  # it must not grow while it is read
        daemon.note("read")
        readings = {
            "vmmap.txt": ["vmmap", "-summary", str(pid)],
            "history.txt": ["malloc_history", str(pid), "-allBySize"],
        }
        running = []
        for name, command in readings.items():
            with (out / name).open("w") as f:
                running.append(subprocess.Popen(command, stdout=f, stderr=f))
        for reading in running:
            reading.wait()
    finally:
        daemon.kill()
        edited.write_text(original)
    report = allocators(out / "history.txt", PerfMap(out / f"perf-{pid}.map"))
    (out / "allocators.txt").write_text(report)
    print(report)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    verbs = parser.add_subparsers(dest="verb", required=True)
    g = verbs.add_parser("gen")
    g.add_argument("tree", type=Path)
    g.add_argument("--files", type=int, default=3000)
    for verb in ("warm", "drive"):
        d = verbs.add_parser(verb)
        d.add_argument("tree", type=Path)
        d.add_argument("out", type=Path)
        d.add_argument("--cli", type=Path, required=True)
        d.add_argument("--analyzers", type=Path, action="append", required=True)
        d.add_argument("--cap-gb", type=float, default=17)
        if verb == "drive":
            d.add_argument("--secs", type=int, default=500)
    a = parser.parse_args()
    if a.verb == "gen":
        gen(a.tree, a.files)
        return
    out, cli = a.out.resolve(), a.cli.resolve()
    if a.verb == "warm":
        warm(a.tree, out, cli, a.analyzers, a.cap_gb)
    else:
        drive(a.tree, out, cli, a.analyzers, a.cap_gb, a.secs)


if __name__ == "__main__":
    main()
