# claude-statusline

A status line for [Claude Code](https://code.claude.com): a NativeAOT C# console exe that reads Claude Code's
status JSON on stdin and prints one line. A native exe starts in tens of milliseconds, so it keeps up with every
repaint; the PowerShell version it replaced took about 2.7 s a refresh.

What it shows, left to right:

- the folder, as a clickable `file://` link
- the git branch, linked to GitHub, and the branch's PR coloured by its checks (from `gh`, fetched in the
  background and cached per branch, so the line never waits on the network; not looked up on the default branch)
- the model, and its `/effort` level as a five-bar meter, `▁▃▅▇░` at xhigh
- 💬 the context window: a bar with its %, and a `┃` where auto-compact runs
- 🔥 peak hours or 💤 off-peak, with the time to the next change
- ⏳ the 5-hour and 📅 the 7-day usage windows: bars with their % (drawn by Console.Lib's `CellMeter`), a `┃` where an even pace would be (white on the fill), and 🔄 the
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
checks the download against `SHA256SUMS` and needs only `curl`. Run it again to update; it says so when the exe is
already the latest. To build the exe from the checkout instead, run `./update.sh` with no argument: that needs the
.NET 10 SDK and, on Windows, Visual Studio's C++ build tools (NativeAOT links with MSVC).

`gh`, signed in, feeds the PR segment. Then point Claude Code at the exe in `~/.claude/settings.json`:

```json
"statusLine": {
  "type": "command",
  "command": "C:/Users/<you>/.claude/statusline/bin/statusline.exe",
  "padding": 0
}
```

## Changing it

Edit `Statusline.cs` and run `./update.sh`. It publishes the exe and swaps it into `bin/statusline.exe`, retrying
for a few seconds while Claude Code has the old one open. Then commit and push as usual; once the push has made
its release, another machine takes it with `./update.sh --release`.

Written for and used on Windows, x64 and arm64: it reads the terminal's width through `CONOUT$` (with
[Console.Lib](https://github.com/SharpAstro/Console.Lib)'s `ConsoleSize`, which also draws the usage bars) and runs `gh` in a job that ends with it. Its history up to 2026-12-12 comes from the
[gist](https://gist.github.com/sebgod/62ad7e9aae0f93d4da19638cac3cf46a) it started in.
