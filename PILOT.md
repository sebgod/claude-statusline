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
  `statusline.csproj` (Console.Lib); there is no sibling switch, so a plane restores the packages, as CI does. A change a
  library needs is its own flight in that repo (SharpAstro/Console.Lib, SharpAstro/Node.Lib), taken here by a pin bump
  once it is published.
- **The live status line is not yours.** Every Claude Code session on the machine runs
  `~/.claude/statusline/bin/statusline.exe`. Never run `update.sh` (it publishes and swaps that exe), never write under
  `~/.claude/statusline`, and never build with `-p:Version`: a build numbered `1.0.<run>` is a release build, which checks
  GitHub for a newer release and replaces itself (`SelfUpdate.cs`). A plane's build is `1.0.0` and never does.
- **A render touches shared files**, so a check runs it with its own: `rate-limits.json` goes to `CLAUDE_CONFIG_DIR` (pilot's
  node reads the real one), and the PR cache and spawn stamps go to `TMP`/`TEMP` (every live session shares them). A
  payload whose `current_dir` is a GitHub repo on a branch other than its default starts a background `gh` (network, a
  GraphQL point): point it at a scratch folder unless the PR segment is what the change is about.
- Never wait with a job that sleeps or polls: use `pilot leg wait --for-file <path>` and end the turn. A build here takes
  seconds and a render less; anything long goes through `pilot run -- <command>`.

## Build and check

Run from the repo root.

```bash
dotnet build -c Release
echo '{"workspace":{"current_dir":"<scratch>/x"},"model":{"display_name":"Opus 5.5"},"effort":{"level":"xhigh"},"context_window":{"used_percentage":40}}' \
  | CLAUDE_CONFIG_DIR=<scratch>/cfg TMP=<scratch>/tmp TEMP=<scratch>/tmp ./bin/Release/net10.0/win-x64/statusline.exe | cat -v
```

- There is no test project. The checks are the build, a render of a payload carrying the fields the change reads
  (`rate_limits`, `cost`, `effort` and so on), and CI: a NativeAOT publish and a smoke-test render on each architecture's
  own runner (`.github/workflows/build.yml`). The leg's report quotes the line before and after. Logic a render cannot show
  (a parser, a cache rule) is exercised with crafted inputs, and the report lists them, as PR #6 did for git config files.
- On an arm64 machine the exe is under `win-arm64`. NativeAOT cannot cross-compile, so each architecture is built on its own.
- NativeAOT and `InvariantGlobalization`: no reflection. JSON is read with `JsonDocument` and written with `Utf8JsonWriter`.
  Trim and AOT warnings (IL2xxx, IL3xxx) show only on a publish, which CI runs on every PR; read its log when a change adds
  a package or a serializer call. A local publish needs vswhere on `PATH` (`C:\Program Files (x86)\Microsoft Visual
  Studio\Installer`).
- **A render never waits on the network.** Anything network-bound runs in a background spawn of this exe and leaves a cache
  the next render reads, as the PR segment does. Every process ends by itself: the watchdog bounds a run, a child joins the
  kill-on-close job, and nothing keeps a repo folder as its working directory (it pins worktrees against removal).

## What lands ships

- A push to `main` makes a GitHub release, `v1.0.<run>`, with both exes and `SHA256SUMS`. Every release build of the status
  line on every machine takes it within the hour (`SelfUpdate.cs`). What lands is on every session's line soon after, so a
  change that could break the render is checked by a render, never only by the build.
- `VersionMajorMinor` in `statusline.csproj` is the one place `MAJOR.MINOR` is written; CI appends the run number.

## How a flight merges

- main allows no merge commits (its ruleset requires linear history and refuses force pushes) and has no merge queue; a PR
  lands by rebase. Take main with `git rebase origin/main`, never a merge, because a merge commit cannot be rebased onto
  main. A rebase that hits a conflict in someone else's change is reported, not resolved by guessing.
- Every commit lands on main as it is, so keep a flight's commits few, each one whole and each one building.
- A change to what the line shows (an icon, a colour, a marker, a segment, a give-way step) updates the `Statusline.cs`
  legend and `README.md` in the same commit.

## Writing

No em-dashes, and no `--` in their place: a full stop, a comma, a semicolon or parentheses. This holds for prose,
comments and commit messages.
