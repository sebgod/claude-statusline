# claude-statusline

A status line for [Claude Code](https://code.claude.com): a NativeAOT C# console exe that reads Claude Code's
status JSON on stdin and prints one line. A native exe starts in tens of milliseconds, so it keeps up with every
repaint; the PowerShell version it replaced took about 2.7 s a refresh.

What it shows, left to right:

- the folder, as a clickable `file://` link
- the git branch, linked to GitHub, and the branch's PR coloured by its checks, or 🔀 and purple once it is merged
  (🚫 and grey if it was closed without merging), or 📝 and grey while it is a draft; not looked up on the default branch. It comes from pilot's
  `pr-heads.json` when the node read the repo in the last 3 minutes (`STATUSLINE_PR_HEADS` names another file, for
  checks). A fresh read also says merged and closed (the file keeps 7 days of them),
  and no entry means no PR. `gh pr view` runs in the background only as the fallback (no node, a stale read, a repo
  missing from the file, a file version other than 2, a non-GitHub origin); the answer is cached per branch, so the
  line never waits on the network
- the model, and its `/effort` level as a five-bar meter, `▁▃▅▇░` at xhigh
- 💬 the context window: a bar with its %, and a `┃` where auto-compact runs
- 🔥 peak hours or 💤 off-peak, with the time to the next change
- ⏳ the 5-hour and 📅 the 7-day usage windows: bars with their % (drawn by Console.Lib's `CellMeter`: under Windows Terminal on a track tinted from the tab's own colours, elsewhere on a `░` track; under Windows Terminal the edge cell under the % or the `┃` is shaded by the eighths of it the fill covers), a `┃` where an even pace would be, and 🔄 the
  reset time once it matters
- `$` spend (pay-as-you-go sessions only), lines added and removed, and the time of the last turn

The header comment of [Statusline.cs](Statusline.cs) is the full legend: every icon, colour and marker.

A line too wide for the terminal gives way in steps before anything is cut: the effort meter to one cell, then
📅, ⏳ and 💬 each to its % alone, in the bar's colour.

## Install

Every push to `main` makes a [release](https://github.com/sebgod/claude-statusline/releases/latest) with the
NativeAOT exe for both Windows architectures, `statusline-win-x64.exe` and `statusline-win-arm64.exe`, built and
smoke-tested on a runner of that architecture, with their `SHA256SUMS`. Clone the repo, then install the
latest release's exe for this machine:

```bash
git clone https://github.com/sebgod/claude-statusline ~/.claude/statusline
~/.claude/statusline/update.sh --release
```

`--release` takes the machine's own architecture from the registry (Git Bash may run as x64 on an arm64 machine),
checks the download against `SHA256SUMS` and needs only `curl`. To build the exe from the checkout instead, run
`./update.sh` with no argument: that needs the .NET 10 SDK and, on Windows, Visual Studio's C++ build tools (NativeAOT
links with MSVC).

## Updates

A release's exe updates itself. At most once an hour a repaint starts it in the background with `--self-update`,
which asks github.com for the latest release and, when that is newer, downloads the exe for its architecture beside
itself, checks it against the release's `SHA256SUMS` and has it draw a sample line. Windows will not overwrite or delete
an exe while it runs, but it will rename one, so the running exe becomes `statusline.exe.old` and the new one takes its
name; the next repaint runs it, and the `.old` goes at the next check. If a render that hung still runs the `.old` when
the next release comes, it is renamed `statusline.exe.old.<UTC time>` (a running exe can be renamed, not deleted) and goes
once that render is gone, so one hung render cannot hold updates back. Each check's outcome is a line in
`bin/statusline.update.txt`.

Only a release does this: CI builds it as `1.0.<run>`, a local build is `1.0.0`, so an exe you built yourself is never
replaced behind your back. `./update.sh --release` puts a release back, and updates at once without waiting for the
hour.

`gh`, signed in, feeds the PR segment. Then point Claude Code at the exe in `~/.claude/settings.json`:

```json
"statusLine": {
  "type": "command",
  "command": "C:/Users/<you>/.claude/statusline/bin/statusline.exe",
  "padding": 0
}
```

## Changing it

Edit the sources at the repo root (`Statusline.cs` is the render, the helpers are one class per area beside it) and run `./update.sh`. It publishes the exe and swaps it into `bin/statusline.exe`, retrying
for a few seconds while Claude Code has the old one open. That local build does not update itself until
`./update.sh --release` puts a release back. Then commit and push as usual; once the push has made its release, every
machine on a release takes it within the hour.

There are two kinds of test. The unit tests (`tests/Statusline.Tests`, xUnit) check the pure helpers in memory with
fixed inputs: `dotnet test tests/Statusline.Tests -c Release`. The root project never compiles them, so the exe and the
release are unchanged. CI runs them before the publish, on both architectures.

The output tests run the built exe over a table of payloads in an isolated environment (its own temp, config and
git fixture, never your `~/.claude`) and check what each line must and must not contain:
`pwsh tests/OutputTests.ps1` builds a Release exe and runs them; `-Exe <path>` tests one you already have. To prove a
refactor draws the same lines, `pwsh tests/OutputTests.ps1 -ReferenceRef origin/main` also builds that ref and requires
every line to be byte-identical between the two. CI runs the script on the published exe, on both architectures.

Written for and used on Windows, x64 and arm64: it reads the terminal's width through `CONOUT$` (with
[Console.Lib](https://github.com/SharpAstro/Console.Lib)'s `ConsoleSize`, which also draws the usage bars) and runs `git`, `gh` and a downloaded update's trial run through [Node.Lib](https://github.com/SharpAstro/Node.Lib)'s `ContainedProcess`, in a job that ends with it. Its history up to 2026-12-12 comes from the
[gist](https://gist.github.com/sebgod/62ad7e9aae0f93d4da19638cac3cf46a) it started in.
