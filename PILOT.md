# PILOT.md

What a plane can and cannot do in this repo. The node quotes this page whole into the planner, worker and reviewer
briefs, so it stays short. `README.md` says what the status line shows and how it is installed; the header comment of
`Statusline.cs` is the full legend. This page holds only what a flight needs to plan, build, check and land.

## What a plane can and cannot do

- A plane is a git worktree at `<repo>/.claude/worktrees/<code>` on `flight/<code>`. Work and commit only there. Do not
  push, open a PR or merge; the controller lands the flight. Leave nothing uncommitted, and put scratch output
  outside the plane.
- The repo is one NativeAOT console exe for Windows (x64 and arm64): `Statusline.cs` (the render, and the background
  `--refresh-pr` and `--self-update` modes) and `SelfUpdate.cs`. Its libraries come from nuget.org, pinned exactly in
  `statusline.csproj` (Console.Lib and Node.Lib); there is no sibling switch, so a plane restores the packages, as CI does. A change a
  library needs is its own flight in that repo (SharpAstro/Console.Lib and SharpAstro/Node.Lib), taken
  here by a pin bump once it is published.
- **The live status line is not yours.** Every Claude Code session on the machine runs
  `~/.claude/statusline/bin/statusline.exe`. Never run `update.sh` (it publishes and swaps that exe), never write under
  `~/.claude/statusline`, and never build with `-p:Version`: a build numbered `1.0.<run>` is a release build, which checks
  GitHub for a newer release and replaces itself (`SelfUpdate.cs`). A plane's build is `1.0.0` and never does.
- **A render touches shared files**, so a check runs it with its own: `rate-limits.json` goes to `CLAUDE_CONFIG_DIR` (pilot's
  node reads the real one), and the PR cache and spawn stamps go to `TMP`/`TEMP` (every live session shares them). A
  render also reads the live node's `pr-heads.json`, which a check never writes: a check points `STATUSLINE_PR_HEADS` at a
  crafted file. A payload on a non-default branch of a repo with an origin starts a background `gh` (network, a GraphQL point) only when
  that file has no fresh read of the repo: point it at a scratch folder unless the PR segment is what the change is about.
- Never wait with a job that sleeps or polls: use `pilot leg wait --for-file <path>` and end the turn. A build here takes
  seconds and a render less, but the node's shell hook treats any `dotnet build` in your own shell as long, so a build
  goes through `pilot run -- <command>` like anything else long.

## Build and check

Run from the repo root.

```bash
pilot run -- dotnet build -c Release
```

`pilot run` only starts a job and returns at once, so the build is not done when it returns. End the turn; the node
tells you how the build ended. Render only after it reports the build done, or the render runs an older exe left under
`bin/` (or none at all in a fresh plane) and the line it prints is not from the change:

```bash
echo '{"workspace":{"current_dir":"<scratch>/x"},"model":{"display_name":"Opus 5.5"},"effort":{"level":"xhigh"},"context_window":{"used_percentage":40},"rate_limits":{"five_hour":{"used_percentage":23,"resets_at":1893456000},"seven_day":{"used_percentage":41,"resets_at":1893888000}}}' \
  | CLAUDE_CONFIG_DIR=<scratch>/cfg TMP=<scratch>/tmp TEMP=<scratch>/tmp ./bin/Release/net10.0/win-x64/statusline.exe | cat -v
```

- `tests/Statusline.Tests` holds unit tests of the pure helpers (xunit; `dotnet test -c Release` with a `--filter`) and `tests/OutputTests.ps1` runs payloads through a built exe in an isolated environment (it builds Release itself without `-Exe`; `-ReferenceRef <ref>` compares the lines byte for byte). Both run in CI and go through `pilot run` in a plane. The other checks are the build, a render of a payload carrying the fields the change reads
  (`rate_limits`, `cost`, `effort` and so on), and CI: a NativeAOT publish and a smoke-test render on each architecture's
  own runner (`.github/workflows/build.yml`). The leg's report quotes the line before and after. Logic a render cannot show
  (a parser, a cache rule) is exercised with crafted inputs, and the report lists them, as PR #6 did for git config files.
- On an arm64 machine the exe is under `win-arm64`. NativeAOT cannot cross-compile, so each architecture is built on its own.
- NativeAOT and `InvariantGlobalization`: no reflection. JSON is read with `JsonDocument` and written with `Utf8JsonWriter`.
  With `PublishAot=true` the trim and AOT analyzers (IL2xxx, IL3xxx) already run in a plain `dotnet build -c Release`, so
  a serializer call is flagged there: read the build's warning list for your own code, do not leave it to CI. Only a
  publish adds the compiler's whole-program warnings, mostly from packages such as Console.Lib; CI runs one on every PR,
  so read its log when a change adds a package. A local publish needs vswhere on `PATH` (`C:\Program Files (x86)\Microsoft Visual
  Studio\Installer`).
- **A render never waits on the network.** Anything network-bound runs in a background spawn of this exe and leaves a cache
  the next render reads, as the PR segment does. Every process ends by itself: the watchdog bounds a run, a child is started through Node.Lib
  `ContainedProcess` (a kill-on-close job of its own), and neither the render nor the exe's own working directory is a repo folder (a held folder pins worktrees against
  removal). One exception: the PR refresh runs `gh` from TEMP only when origin is a GitHub URL; with any other origin it
  runs from the repo folder, so `gh` can hold it for up to `RefreshTimeoutMs` (30 s).

## What lands ships

- A push to `main` makes a GitHub release, `v1.0.<run>`, with both exes and `SHA256SUMS`. Every release build of the status
  line on every machine takes it within the hour (`SelfUpdate.cs`). What lands is on every session's line soon after, so a
  change that could break the render is checked by a render, never only by the build.
- `VersionMajorMinor` in `statusline.csproj` is the one place `MAJOR.MINOR` is written; CI appends the run number.

## How a flight merges

- main's ruleset requires linear history and refuses force pushes, and it has no merge queue. The repo also allows merge
  and squash, so landing by rebase is the controller's choice, not enforced. A flight does not push; the controller does.
- Before the branch is pushed, take main with `git rebase origin/main`. Once it is pushed (a review asked for changes and a
  fix session works on it), never rebase and never force-push: take main with `git merge origin/main`, and the controller
  pushes the fast-forward. Whether a merge commit on the branch can still land depends on how the controller lands it, so
  keep the branch's own commits few. A conflict in someone else's change is reported, not resolved by guessing.
- When it lands by rebase, every commit lands on main as it is; either way, keep a flight's commits few, each one whole and each one building.
- A change to what the line shows (an icon, a colour, a marker, a segment, a give-way step) updates the `Statusline.cs`
  legend and `README.md` in the same commit.

## Writing

No em-dashes, and no `--` in their place: a full stop, a comma, a semicolon or parentheses. This holds for prose,
comments and commit messages.
