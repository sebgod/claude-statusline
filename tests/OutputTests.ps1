#requires -Version 7
<#
.SYNOPSIS
  Output tests for the status line: a table of payloads is run through a built statusline exe in an isolated
  environment, and each line is checked for the fragments it must and must not contain.

.PARAMETER Exe
  The exe to test. Default: build statusline.csproj in Release and use bin/Release/net10.0/<rid>/statusline.exe.

.PARAMETER ReferenceRef
  A git ref to build as well (from `git archive` of it). Every case is then also run through that build, and the two
  exes must print byte-identical lines: the proof that a refactor draws what the code before it drew.

The PR segment cases that read a crafted pilot pr-heads.json (STATUSLINE_PR_HEADS, a path in the run's own folder) skip the
-ReferenceRef byte comparison: a reference build from before the change cannot read the file, so it would draw from the
cache alone. Every other case, which has no such file, is still compared.

Stamp: a file statusline.update.txt is touched beside each exe under test (a release build checks for updates hourly), so
pass a copy, never the live ~/.claude/statusline exe.

Isolation: every run gets its own folder under the runner temp, removed at the end. The child's TEMP and TMP (the PR
cache, the render's working folder) and CLAUDE_CONFIG_DIR (rate-limits.json is written there, settings.json read there)
point into it, so the real ~/.claude is never touched. COLUMNS is set on every case. The terminal variables are removed
(the bars are then judged on the 16 colours of Campbell, assumed, with no background known), and so are the two auto-compact overrides unless a case sets them.

This file is ASCII on purpose: every emoji and block character is built from its code point below.
#>
[CmdletBinding()]
param(
    [string] $Exe,
    [string] $ReferenceRef
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$E = [char]27

# ---- glyphs --------------------------------------------------------------------------------------------------------
$Ctx    = [char]::ConvertFromUtf32(0x1F4AC)   # context window
$Five   = [string][char]0x23F3                 # 5h window
$Week   = [char]::ConvertFromUtf32(0x1F4C5)   # 7d window
$Reset  = [char]::ConvertFromUtf32(0x1F504)
$Merged = [char]::ConvertFromUtf32(0x1F500)
$Closed = [char]::ConvertFromUtf32(0x1F6AB)
$Peaks  = @(0x1F525, 0x1F4A4, 0x1F305, 0x1F307 | ForEach-Object { [char]::ConvertFromUtf32($_) })   # peak, off-peak, about to start, about to end
$Bars   = ([char]0x2581, [char]0x2583, [char]0x2585, [char]0x2587, [char]0x2588) | ForEach-Object { [string]$_ }   # the effort scale
$Track  = [string][char]0x2591
$Ell    = [string][char]0x2026
function Meter([int] $rank) { ($Bars[0..($rank - 1)] -join '') + ($Track * (5 - $rank)) }

# ---- helpers -------------------------------------------------------------------------------------------------------
function Strip([string] $s) {
    $s = [regex]::Replace($s, "$E\[[0-9;]*[@-~]", '')
    [regex]::Replace($s, "$E\][^$E]*$E\\", '')
}

function VisibleWidth([string] $s) {
    $w = 0
    $plain = Strip $s
    for ($i = 0; $i -lt $plain.Length; $i++) {
        $v = [int][char]$plain[$i]
        if ([char]::IsHighSurrogate($plain[$i])) { $w += 2; $i++; continue }   # every astral code point used here is an emoji
        if ($v -ge 0x23E9 -and $v -le 0x23F3) { $w += 2; continue }
        if ($v -eq 0xFE0F -or $v -eq 0x200D) { continue }
        $w++
    }
    $w
}

function Merge([Parameter(ValueFromRemainingArguments)] [hashtable[]] $Tables) { $m = @{}; foreach ($t in $Tables) { foreach ($k in $t.Keys) { $m[$k] = $t[$k] } }; $m }

function Show([string] $s) { $s.Replace([string]$E, '\e') }

function Invoke-Exe([string] $ExePath, [string] $Stdin, [hashtable] $Env, [int] $TimeoutMs = 30000) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new($ExePath)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $psi.WorkingDirectory = $script:work
    foreach ($k in $Env.Keys) {
        if ($null -eq $Env[$k]) { [void]$psi.Environment.Remove($k) } else { $psi.Environment[$k] = [string]$Env[$k] }
    }
    $p = [System.Diagnostics.Process]::Start($psi)
    try {
        $out = [System.IO.MemoryStream]::new()
        $outTask = $p.StandardOutput.BaseStream.CopyToAsync($out)
        $errTask = $p.StandardError.ReadToEndAsync()
        $in = [System.Text.UTF8Encoding]::new($false).GetBytes($Stdin)
        try { $p.StandardInput.BaseStream.Write($in, 0, $in.Length); $p.StandardInput.Close() } catch [System.IO.IOException] { }
        if (-not $p.WaitForExit($TimeoutMs)) { $p.Kill($true); throw "$ExePath did not exit within $TimeoutMs ms" }
        $outTask.Wait($TimeoutMs) | Out-Null
        $errTask.Wait($TimeoutMs) | Out-Null
        [pscustomobject]@{ Bytes = $out.ToArray(); Text = [System.Text.Encoding]::UTF8.GetString($out.ToArray()); Exit = $p.ExitCode; Err = $errTask.Result }
    }
    finally { $p.Dispose() }
}

function Build-Exe([string] $ProjectDir) {
    Write-Host "building $ProjectDir (Release)"
    & dotnet build (Join-Path $ProjectDir 'statusline.csproj') -c Release --nologo -v q | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed in $ProjectDir" }
    $rid = switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) { 'X64' { 'win-x64' } 'Arm64' { 'win-arm64' } default { throw 'unsupported architecture' } }
    $exe = Join-Path $ProjectDir "bin/Release/net10.0/$rid/statusline.exe"
    if (-not (Test-Path $exe)) { throw "no build output at $exe" }
    $exe
}

# A CI build is versioned 1.0.<run> and checks for a release once an hour (SelfUpdate.SpawnIfDue): a log file beside
# the exe that is newer than that hour starts no check.
function Stamp-NoUpdate([string] $ExePath) {
    $log = Join-Path (Split-Path $ExePath) 'statusline.update.txt'
    if (-not (Test-Path $log)) { New-Item -ItemType File $log | Out-Null }
    (Get-Item $log).LastWriteTimeUtc = [datetime]::UtcNow
}

# ---- isolated folder -----------------------------------------------------------------------------------------------
$base = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [System.IO.Path]::GetTempPath() }
$root = Join-Path $base ('sl-output-tests-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$script:work = Join-Path $root 'work'   # the child's starting folder
$tempDir = Join-Path $root 'temp'
$configDir = Join-Path $root 'config'
New-Item -ItemType Directory -Force $script:work, $tempDir, $configDir | Out-Null

$failures = [System.Collections.Generic.List[string]]::new()
$count = 0

try {
    if (-not $Exe) { $Exe = Build-Exe $repo }
    $Exe = (Resolve-Path $Exe).Path
    Stamp-NoUpdate $Exe

    $refExe = $null
    if ($ReferenceRef) {
        $refDir = Join-Path $root 'reference'
        New-Item -ItemType Directory $refDir | Out-Null
        $zip = Join-Path $root 'reference.zip'
        & git -C $repo archive --format=zip -o $zip $ReferenceRef
        if ($LASTEXITCODE -ne 0) { throw "git archive $ReferenceRef failed" }
        Expand-Archive -Path $zip -DestinationPath $refDir
        $refExe = Build-Exe $refDir
        Stamp-NoUpdate $refExe
    }

    $headsPath = Join-Path $root 'pr-heads.json'
    $baseEnv = @{
        TEMP = $tempDir; TMP = $tempDir; CLAUDE_CONFIG_DIR = $configDir; COLUMNS = '500'
        STATUSLINE_PR_HEADS = $headsPath   # a path that does not exist unless a case writes it: no case reads the live node's file
        WT_SESSION = $null; WT_PROFILE_ID = $null; TERM_PROGRAM = $null
        CLAUDE_CODE_AUTO_COMPACT_WINDOW = $null; CLAUDE_AUTOCOMPACT_PCT_OVERRIDE = $null
    }

    # ---- payload pieces --------------------------------------------------------------------------------------------
    $nowUnix = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $transcript = Join-Path $root 'transcript.jsonl'
    Set-Content $transcript '{}'
    $turn = [datetime]::Today.AddHours(9).AddMinutes(41)   # local time, as the exe formats it
    (Get-Item $transcript).LastWriteTime = $turn
    $turnText = $turn.ToString('HH:mm')

    function Payload([hashtable] $Over = @{}) {
        $p = [ordered]@{
            workspace = @{ current_dir = 'C:/x/repo' }
            model = @{ display_name = 'Opus 5.5'; id = 'claude-opus-5-5' }
            effort = @{ level = 'xhigh' }
            transcript_path = $transcript
        }
        foreach ($k in $Over.Keys) { if ($null -eq $Over[$k]) { $p.Remove($k) } else { $p[$k] = $Over[$k] } }
        $p | ConvertTo-Json -Depth 6 -Compress
    }
    # Green everywhere (under 10 % used there is no burn projection, so no 🔄 and no colour change with the clock).
    $limits = @{ five_hour = @{ used_percentage = 5; resets_at = $nowUnix + 2 * 3600 }; seven_day = @{ used_percentage = 5; resets_at = $nowUnix + 3 * 86400 } }
    $ctxData = @{ total_input_tokens = 40000; context_window_size = 1000000 }
    $fullOver = @{ rate_limits = $limits; context_window = $ctxData }

    # ---- cases -----------------------------------------------------------------------------------------------------
    # Must / MustNot entries: a plain string is a literal in the raw output (escapes included); "re:" a regex on the raw
    # output; "t:" a literal and "tre:" a regex on the output with its escape sequences stripped.
    $cases = [System.Collections.Generic.List[object]]::new()
    function Add-Case([string] $Name, $Stdin, [string[]] $Must = @(), [string[]] $MustNot = @(), [int] $Columns = 500, [hashtable] $Env = @{}, [scriptblock] $Setup, [switch] $Silent, [switch] $NoSpawn, [switch] $NoRef) {
        # NoSpawn: the branch's cache and its .at stamp are cleared before the run (the Setup then writes what the case needs),
        # and the case fails when a .at stamp exists after it: no refresh was started. NoRef: skip the -ReferenceRef comparison.
        $cases.Add([pscustomobject]@{ Name = $Name; Stdin = $Stdin; Must = $Must; MustNot = $MustNot; Columns = $Columns; Env = $Env; Setup = $Setup; Silent = [bool]$Silent; NoSpawn = [bool]$NoSpawn; NoRef = [bool]$NoRef })
    }

    Add-Case 'empty stdin prints nothing' '' -Silent
    Add-Case 'whitespace stdin prints nothing' "  `n" -Silent
    Add-Case 'malformed JSON prints nothing' '{not json' -Silent

    # folder
    Add-Case 'folder: OSC 8 file link' (Payload) @("$E]8;;file:///C:/x/repo$E\$E[36mx/repo$E[0m$E]8;;$E\") @('tre:\.git')

    # model and effort
    $effort = @{ low = 1; medium = 2; high = 3; xhigh = 4; max = 5 }
    foreach ($lvl in 'low', 'medium', 'high', 'xhigh', 'max') {
        $lit = if ($lvl -eq 'max') { '95;1' } else { '35' }
        $others = 1..5 | Where-Object { $_ -ne $effort[$lvl] } | ForEach-Object { "t:Opus 5.5 $(Meter $_)" }
        Add-Case "effort $lvl : meter" (Payload @{ effort = @{ level = $lvl } }) @("$E[35mOpus 5.5$E[0m $E[${lit}m$(Meter $effort[$lvl])$E[0m") ($others + '48;5;238')
    }
    Add-Case 'effort unknown level shows as (level)' (Payload @{ effort = @{ level = 'turbo' } }) @("$E[35m(turbo)$E[0m") @("t:$($Bars[0])", '48;5;238')
    Add-Case 'no effort: model alone' (Payload @{ effort = $null }) @("$E[35mOpus 5.5$E[0m") @("t:$($Bars[0])", 't:(', '48;5;238')
    Add-Case 'no model: no model segment' (Payload @{ model = $null; effort = $null }) @('t:x/repo') @('Opus', "$E[35m")
    Add-Case 'Fable: hot pink bold' (Payload @{ model = @{ display_name = 'Fable 5.2'; id = 'claude-fable-5-2' }; effort = @{ level = 'high' } }) @("$E[38;5;198;1mFable 5.2$E[0m $E[38;5;198;1m$(Meter 3)$E[0m") @("$E[35m", '38;5;205')
    Add-Case 'Fable max: lighter hot pink meter' (Payload @{ model = @{ display_name = 'Fable 5.2'; id = 'claude-fable-5-2' }; effort = @{ level = 'max' } }) @("$E[38;5;198;1mFable 5.2$E[0m $E[38;5;205;1m$(Meter 5)$E[0m")
    Add-Case 'Opus carries no hot pink' (Payload) @() @('38;5;198', '38;5;205')

    # context window
    Add-Case 'context: from tokens and window size' (Payload @{ context_window = @{ total_input_tokens = 100000; context_window_size = 1000000 } }) @("tre:$Ctx\S*10%") @()
    Add-Case 'context: from used_percentage alone' (Payload @{ context_window = @{ used_percentage = 42 } }) @("tre:$Ctx\S*42%") @()
    # a % on the fill, no pace mark: black on yellow, white on green and red (Campbell assumed, no terminal variables)
    Add-Case 'context: 60% yellow fill has the % in black' (Payload @{ context_window = @{ used_percentage = 60 } }) @('30;43') @('97;43')
    Add-Case 'context: 40% green fill has the % in white' (Payload @{ context_window = @{ used_percentage = 40 } }) @('97;42') @('30;42')
    Add-Case 'context: 85% red fill has the % in white' (Payload @{ context_window = @{ used_percentage = 85 } }) @('97;41')
    Add-Case 'context: absent' (Payload) @() @($Ctx)
    Add-Case 'context: zero tokens and no percentage is absent' (Payload @{ context_window = @{ total_input_tokens = 0; context_window_size = 1000000 } }) @() @($Ctx)

    # rate limits and spend
    Add-Case 'rate limits: 5h and 7d bars, no $' (Payload @{ rate_limits = $limits; cost = @{ total_cost_usd = 1.23 } }) @("tre:$Five\S+", "tre:$Week\S+") @('$')
    Add-Case 'rate limits: 5h only' (Payload @{ rate_limits = @{ five_hour = $limits.five_hour } }) @($Five) @($Week)
    Add-Case 'rate limits: 7d only' (Payload @{ rate_limits = @{ seven_day = $limits.seven_day } }) @($Week) @($Five)
    Add-Case 'no rate limits, cost: $ shown' (Payload @{ cost = @{ total_cost_usd = 1.23 } }) @("$E[36m`$1.23$E[0m") @($Five, $Week)
    Add-Case 'no rate limits, zero cost: no $' (Payload @{ cost = @{ total_cost_usd = 0 } }) @() @('$', $Five, $Week)
    Add-Case 'no rate limits, no cost: no $' (Payload) @() @('$', $Five, $Week)

    # churn
    Add-Case 'churn: +N/-M' (Payload @{ cost = @{ total_lines_added = 12; total_lines_removed = 3 } }) @("$E[32m+12$E[0m/$E[31m-3$E[0m")
    Add-Case 'churn: added only' (Payload @{ cost = @{ total_lines_added = 5 } }) @("$E[32m+5$E[0m/$E[31m-0$E[0m")
    Add-Case 'churn: absent' (Payload) @() @('tre:[+]\d+/-\d+')

    # peak and last turn
    Add-Case 'peak segment is one of 4 glyphs' (Payload) @("tre:[$($Peaks -join '')]") @()
    Add-Case 'last turn: transcript mtime' (Payload) @("$E[38;5;245m$turnText$E[0m") @()
    Add-Case 'last turn: no transcript reads the clock' (Payload @{ transcript_path = $null }) @("tre:\d\d:\d\d$") @()

    # width step-down: measure the full line, then find the widths that force each step in turn
    $fullStdin = Payload $fullOver
    $full = Invoke-Exe $Exe $fullStdin $baseEnv
    $fullWidth = VisibleWidth $full.Text
    Write-Host "full line: $fullWidth columns"

    # states: 0 nothing gave way, 1 effort cell, 2 +7d as %, 3 +5h as %, 4 +context as %
    function Get-State([string] $text) {
        $t = Strip $text
        $s = 0
        if ($t -match 'Opus 5\.5 \S( \||$)') { $s = 1 }
        if ($s -eq 1 -and $t -match "$([regex]::Escape($Week))\d+%( \||$)") { $s = 2 }
        if ($s -eq 2 -and $t -match "$([regex]::Escape($Five))\d+%( \||$)") { $s = 3 }
        if ($s -eq 3 -and $t -match "$([regex]::Escape($Ctx))\d+%( \||$)") { $s = 4 }
        $s
    }
    $firstAt = @{}
    for ($c = $fullWidth + 3; $c -ge 21; $c--) {
        $r = Invoke-Exe $Exe $fullStdin (Merge $baseEnv @{ COLUMNS = "$c" })
        if ($r.Text.EndsWith("$Ell$E[0m$E]8;;$E\", [StringComparison]::Ordinal)) { break }
        $st = Get-State $r.Text
        if (-not $firstAt.ContainsKey($st)) { $firstAt[$st] = $c }
    }
    foreach ($st in 0..4) { if (-not $firstAt.ContainsKey($st)) { throw "the width scan found no COLUMNS that shows step state $st (found: $($firstAt.Keys -join ','))" } }

    $bar = { param($e) "tre:$([regex]::Escape($e))\S{10}( \||$)" }
    $pct = { param($e) "tre:$([regex]::Escape($e))\d+%( \||$)" }
    $meter = "t:Opus 5.5 $(Meter 4)"
    $cell = "$E[35;48;5;238m$($Bars[3])$E[0m"
    Add-Case 'step 0: full line fits, nothing gives way' $fullStdin @($meter, (& $bar $Week), (& $bar $Five), (& $bar $Ctx)) @('48;5;238') -Columns $firstAt[0]
    Add-Case 'step 1: effort meter gives way to one cell' $fullStdin @($cell, (& $bar $Week), (& $bar $Five), (& $bar $Ctx)) @($meter) -Columns $firstAt[1]
    Add-Case 'step 2: 7d bar gives way to NN%' $fullStdin @($cell, (& $pct $Week), (& $bar $Five), (& $bar $Ctx)) @($meter, (& $bar $Week)) -Columns $firstAt[2]
    Add-Case 'step 3: 5h bar gives way to NN%' $fullStdin @($cell, (& $pct $Week), (& $pct $Five), (& $bar $Ctx)) @($meter, (& $bar $Week), (& $bar $Five)) -Columns $firstAt[3]
    Add-Case 'step 4: context bar gives way to NN%' $fullStdin @($cell, (& $pct $Week), (& $pct $Five), (& $pct $Ctx), "tre:$([regex]::Escape($Ctx))\d+%") @($meter, (& $bar $Week), (& $bar $Five), (& $bar $Ctx)) -Columns $firstAt[4]
    Add-Case 'clip: below every step, cut with an ellipsis' $fullStdin @("re:$Ell$([regex]::Escape("$E[0m$E]8;;$E\"))$", 'x/repo') @($meter, (& $bar $Week), (& $bar $Five), (& $bar $Ctx)) -Columns 30

    # PR segment, in a git fixture
    $gitEnv = @{ GIT_CONFIG_NOSYSTEM = '1' }
    function New-Fixture([string] $Name, [string] $Branch) {
        $dir = Join-Path $root $Name
        New-Item -ItemType Directory $dir | Out-Null
        & git -C $dir init -q -b $Branch
        & git -C $dir remote add origin https://github.com/example/repo.git
        & git -C $dir symbolic-ref refs/remotes/origin/HEAD refs/remotes/origin/main
        & git -C $dir -c user.name=t -c user.email=t@example.com -c commit.gpgsign=false commit -q --allow-empty -m init
        if ($LASTEXITCODE -ne 0) { throw "git fixture $Name failed" }
        $dir
    }
    $featureDir = New-Fixture 'repo-feature' 'feature/x'
    $mainDir = New-Fixture 'repo-main' 'main'
    $featurePayload = Payload @{ workspace = @{ current_dir = $featureDir -replace '\\', '/' } }
    $mainPayload = Payload @{ workspace = @{ current_dir = $mainDir -replace '\\', '/' } }

    # The cache is keyed by the origin URL and the branch, and fresh (ts = now, spawn stamp touched), so the render
    # starts no refresh: no gh, no network. Written before each run, so the entry is never stale however long the table takes.
    $prCachePath = { param([string] $Branch)
        $sha = [System.Security.Cryptography.SHA1]::HashData([System.Text.Encoding]::UTF8.GetBytes("https://github.com/example/repo.git`n$Branch"))
        Join-Path $tempDir ('claude-sl-pr-' + [Convert]::ToHexString($sha).Substring(0, 12) + '.json')
    }
    $writePrCache = { param([string] $Branch, [hashtable] $Entry, [switch] $NoStamp)
        $path = & $prCachePath $Branch
        $e = [ordered]@{ branch = $Branch; ts = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() }
        foreach ($k in $Entry.Keys) { $e[$k] = $Entry[$k] }
        [System.IO.File]::WriteAllText($path, ($e | ConvertTo-Json -Compress), [System.Text.UTF8Encoding]::new($false))
        if (-not $NoStamp) { [System.IO.File]::WriteAllText("$path.at", '') }
    }
    # The node's file, as pilot writes it (version 2): the repo's readAt is $AgeSeconds old, its heads are branch -> @{ number; url; state; checks }
    # (state is open, merged or closed; checks only for open).
    # $Raw replaces the whole file's text; $Repo is the key the heads are under.
    $writeHeads = { param([hashtable] $Heads = @{}, [int] $AgeSeconds = 5, [int] $Version = 2, [string] $Repo = 'example/repo', [string] $Raw)
        $text = $Raw
        if (-not $text) {
            $readAt = [DateTimeOffset]::UtcNow.AddSeconds(-$AgeSeconds).ToString('o')
            $doc = [ordered]@{ version = $Version; writtenAt = [DateTimeOffset]::UtcNow.ToString('o'); repos = @{ $Repo = [ordered]@{ readAt = $readAt; heads = $Heads } } }
            $text = $doc | ConvertTo-Json -Depth 8 -Compress
        }
        [System.IO.File]::WriteAllText($headsPath, $text, [System.Text.UTF8Encoding]::new($false))
    }
    $prUrl = 'https://github.com/example/repo/pull/12'
    $link = { param($inner) "$E]8;;$prUrl$E\$inner$E]8;;$E\" }
    foreach ($row in @(@('pass', '32'), @('pending', '33'), @('fail', '31'), @('none', '90'))) {
        $state = $row[0]; $col = $row[1]
        $setup = { & $writePrCache 'feature/x' @{ number = 12; url = $prUrl; state = $state; prState = 'open' } }.GetNewClosure()
        Add-Case "PR open, checks $state" $featurePayload @((& $link "$E[${col}m#12$E[0m")) @($Merged, $Closed) -Setup $setup
    }
    Add-Case 'PR merged: merge icon and purple' $featurePayload @((& $link "$Merged$E[38;5;135m#12$E[0m")) @($Closed) -Setup { & $writePrCache 'feature/x' @{ number = 12; url = $prUrl; state = 'pass'; prState = 'merged' } }
    Add-Case 'PR closed: no-entry icon and grey' $featurePayload @((& $link "$Closed$E[90m#12$E[0m")) @($Merged, '38;5;135', "$E[32m#12") -Setup { & $writePrCache 'feature/x' @{ number = 12; url = $prUrl; state = 'pass'; prState = 'closed' } }
    Add-Case 'PR cache without prState reads as open' $featurePayload @((& $link "$E[32m#12$E[0m")) @($Merged, $Closed) -Setup { & $writePrCache 'feature/x' @{ number = 12; url = $prUrl; state = 'pass' } }
    Add-Case 'PR cache with no number shows no PR segment' $featurePayload @() @('t:#12') -Setup { & $writePrCache 'feature/x' @{ state = 'none' } }
    Add-Case 'branch name links to its GitHub page' $featurePayload @("$E]8;;https://github.com/example/repo/tree/feature/x$E\$E[32mfeature/x$E[0m$E]8;;$E\") @() -Setup { & $writePrCache 'feature/x' @{ number = 12; url = $prUrl; state = 'pass' } }
    Add-Case 'default branch: no PR segment' $mainPayload @("$E]8;;https://github.com/example/repo/tree/main$E\") @('t:#12', $Merged, $Closed) -Setup { & $writePrCache 'main' @{ number = 12; url = $prUrl; state = 'pass' } }

    # PR segment from the node's file (STATUSLINE_PR_HEADS). The file is version 2: open, merged and closed heads
    # are drawn from it with no gh. These cases skip the reference comparison (NoRef).
    $none = @{}
    foreach ($row in @(@('passing', '32'), @('pending', '33'), @('failing', '31'), @('none', '90'))) {
        $checks = $row[0]; $col = $row[1]
        $setup = { & $writeHeads @{ 'feature/x' = @{ number = 12; url = $prUrl; state = 'open'; checks = $checks } } }.GetNewClosure()
        Add-Case "heads: fresh file, open PR, checks $checks, no spawn" $featurePayload @((& $link "$E[${col}m#12$E[0m")) @($Merged, $Closed, 't:#77') -Setup $setup -NoSpawn -NoRef
    }
    $mergedHead = @{ 'feature/x' = @{ number = 12; url = $prUrl; state = 'merged'; closedAt = '2026-12-10T02:40:39+00:00' } }
    $closedHead = @{ 'feature/x' = @{ number = 12; url = $prUrl; state = 'closed'; closedAt = '2026-12-10T02:40:39+00:00' } }
    Add-Case 'heads: merged in the file, empty cache: merge icon, purple, no spawn' $featurePayload @((& $link "$Merged$E[38;5;135m#12$E[0m")) @($Closed) -NoSpawn -NoRef -Setup { & $writeHeads $mergedHead }
    Add-Case 'heads: closed in the file, empty cache: no-entry icon, grey, no spawn' $featurePayload @((& $link "$Closed$E[90m#12$E[0m")) @($Merged, '38;5;135') -NoSpawn -NoRef -Setup { & $writeHeads $closedHead }
    Add-Case 'heads: fresh read with no entry and no cache: no PR segment, no spawn' $featurePayload @() @('t:#', $Merged, $Closed) -NoSpawn -NoRef -Setup { & $writeHeads $none }
    $other = @{ 'feature/x' = @{ number = 77; url = 'https://github.com/example/repo/pull/77'; state = 'open'; checks = 'passing' } }
    $mergedCache = { & $writePrCache 'feature/x' @{ number = 12; url = $prUrl; state = 'pass'; prState = 'merged' } }
    Add-Case 'heads fallback: file missing, the cache is drawn' $featurePayload @((& $link "$Merged$E[38;5;135m#12$E[0m")) @('t:#77') -NoRef -Setup { $mergedCache.Invoke() | Out-Null }
    Add-Case 'heads fallback: readAt 10 minutes old, the cache is drawn' $featurePayload @((& $link "$Merged$E[38;5;135m#12$E[0m")) @('t:#77') -NoRef -Setup { & $writeHeads $other -AgeSeconds 600; $mergedCache.Invoke() | Out-Null }
    Add-Case 'heads fallback: version 3, the cache is drawn' $featurePayload @((& $link "$Merged$E[38;5;135m#12$E[0m")) @('t:#77') -NoRef -Setup { & $writeHeads $other -Version 3; $mergedCache.Invoke() | Out-Null }
    Add-Case 'heads fallback: not JSON, the cache is drawn' $featurePayload @((& $link "$Merged$E[38;5;135m#12$E[0m")) @('t:#77') -NoRef -Setup { & $writeHeads -Raw 'not json {'; $mergedCache.Invoke() | Out-Null }
    Add-Case 'heads fallback: repo absent from the file, the cache is drawn' $featurePayload @((& $link "$Merged$E[38;5;135m#12$E[0m")) @('t:#77') -NoRef -Setup { & $writeHeads $other -Repo 'other/repo'; $mergedCache.Invoke() | Out-Null }
    Add-Case 'heads: fresh file with open #77 beats a cache saying #12 merged' $featurePayload @((& $link "$E[32m#77$E[0m").Replace($prUrl, 'https://github.com/example/repo/pull/77')) @('t:#12', $Merged) -NoSpawn -NoRef -Setup {
        & $writeHeads $other; & $writePrCache 'feature/x' @{ number = 12; url = $prUrl; state = 'pass'; prState = 'merged' } -NoStamp }

    # ---- run -------------------------------------------------------------------------------------------------------
    function Test-Fragment([string] $Raw, [string] $Spec) {
        $plain = Strip $Raw
        switch -Regex ($Spec) {
            '^re:'  { return [regex]::IsMatch($Raw, $Spec.Substring(3)) }
            '^tre:' { return [regex]::IsMatch($plain, $Spec.Substring(4)) }
            '^t:'   { return $plain.Contains($Spec.Substring(2)) }
            default { return $Raw.Contains($Spec) }
        }
    }

    foreach ($case in $cases) {
        $count++
        $env2 = Merge $baseEnv $case.Env @{ COLUMNS = "$($case.Columns)" }
        $problems = [System.Collections.Generic.List[string]]::new()
        Remove-Item -Force $headsPath -ErrorAction SilentlyContinue   # no case sees the file of the one before
        if ($case.NoSpawn) { $pc = & $prCachePath 'feature/x'; Remove-Item -Force $pc, "$pc.at" -ErrorAction SilentlyContinue }
        if ($case.Setup) { & $case.Setup }
        $r = Invoke-Exe $Exe $case.Stdin $env2
        if ($case.NoSpawn -and (Test-Path "$(& $prCachePath 'feature/x').at")) { $problems.Add('a refresh was started (the .at stamp exists)') }
        if ($r.Exit -ne 0) { $problems.Add("exit code $($r.Exit)") }
        if ($case.Silent) { if ($r.Text.Length -ne 0) { $problems.Add("expected no output, got: $(Show $r.Text)") } }
        elseif ($r.Text.Length -eq 0) { $problems.Add('no output') }
        foreach ($m in $case.Must) { if (-not (Test-Fragment $r.Text $m)) { $problems.Add("missing: $(Show $m)") } }
        foreach ($m in $case.MustNot) { if (Test-Fragment $r.Text $m) { $problems.Add("must not contain: $(Show $m)") } }
        if ($case.Columns -lt 500 -and -not $case.Silent -and (VisibleWidth $r.Text) -gt ($case.Columns - 1)) { $problems.Add("line is $(VisibleWidth $r.Text) columns wide, budget $($case.Columns - 1)") }

        if ($refExe -and -not $case.NoRef) {
            $same = $false
            for ($try = 1; $try -le 2 -and -not $same; $try++) {
                # The peak countdown can cross a minute between two runs: a differing pair is run once more.
                if ($try -gt 1) { if ($case.Setup) { & $case.Setup }; $r = Invoke-Exe $Exe $case.Stdin $env2 }
                if ($case.Setup) { & $case.Setup }
                $ref = Invoke-Exe $refExe $case.Stdin $env2
                $same = [System.Linq.Enumerable]::SequenceEqual([byte[]]$r.Bytes, [byte[]]$ref.Bytes)
            }
            if (-not $same) { $problems.Add("differs from $ReferenceRef`n    this:      $(Show $r.Text)`n    reference: $(Show $ref.Text)") }
        }

        if ($problems.Count -eq 0) { Write-Host "ok   $($case.Name)" }
        else {
            Write-Host "FAIL $($case.Name)" -ForegroundColor Red
            foreach ($p in $problems) { Write-Host "     $p" -ForegroundColor Red }
            Write-Host "     output: $(Show $r.Text)"
            $failures.Add($case.Name)
        }
    }

    Write-Host ''
    Write-Host "$($count - $failures.Count) of $count cases passed$(if ($refExe) { " (byte-identical to $ReferenceRef)" })"
}
finally {
    Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
}
if ($failures.Count -gt 0) { Write-Host "failed: $($failures -join '; ')" -ForegroundColor Red; exit 1 }
exit 0
