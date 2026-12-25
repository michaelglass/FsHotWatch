# Memory a daemon holds outside the GC

`repro.py` grows an fshw daemon on a generated solution and names, from malloc's own stack
records, what holds the memory the GC does not count. macOS only: it reads `footprint`, `vmmap` and
`malloc_history`.

```bash
R=bench/native-memory/repro.py; N=~/.nuget/packages; T=/path/to/tree
$R gen $T --files 3000                    # Core <- App <- (UnitTests, DbTests)
git -C $T init -q && git -C $T add -A && git -C $T commit -qm tree
dotnet build $T/Synth.slnx                # once: the daemon needs the restored projects
DAEMON="--cli $N/fshotwatch.cli/<version>/tools/net10.0/any/FsHotWatch.Cli.dll \
  --analyzers $N/g-research.fsharp.analyzers/<version>/analyzers/dotnet/fs \
  --analyzers $N/fsharplintanalyzershim/<version>/lib/net10.0"
$R warm  $T /path/to/out-warm  $DAEMON    # several minutes, one check at a time
$R drive $T /path/to/out-drive $DAEMON --cap-gb 16.2
```

- `warm` files the check records, so that the measured daemon's scan checks nothing. It runs one daemon
  after another until a daemon's scan and the quiet time after it start no check: file events of a tree
  just written arrive late and set off further rounds. It checks one file at a time to stay small.
- `drive` starts a second daemon with one check per processor, edits the file every other file
  depends on, and samples the re-check. The "build" is a `sleep` that outlasts it. Analyzers and
  test-prune are on; the test command is `true`.
- Once the re-check has settled, at the cap, or after `--secs`, `drive` writes which of them ended it as
  the `end:` line of `samples.log`, pauses the daemon with SIGSTOP so that it cannot grow,
  reads it, and kills it.

The cap is memory the machine must have free, and the reading needs more beside it. Try `--files 300` with
`--cap-gb 5` first.

The generated files are small on purpose: the compiler's managed memory then stays small beside what
it holds outside the GC.

The output folder holds `samples.log` (footprint and malloc over time), the daemon's output,
`vmmap.txt`, `history.txt` (every live malloc stack) and `allocators.txt` (those stacks summed by
allocating function, the managed callers named from .NET's perf map).
