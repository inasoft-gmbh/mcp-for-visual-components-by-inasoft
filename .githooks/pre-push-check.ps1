# MCP by Inasoft - MCP server for Visual Components
# Copyright (C) 2026 Inasoft Systems GmbH
# SPDX-License-Identifier: AGPL-3.0-only
# Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

# Checks what is about to be pushed (added lines, commit messages, author/committer e-mail) and stops the push if
# it finds:
#   - private network addresses (10.x, 172.16-31.x, 192.168.x)
#   - personal Windows paths (C:\Users\<name>, except Public)
#   - e-mail addresses other than the public ones (info@inasoft.ch, GitHub/Anthropic noreply, example.com)
#   - secrets (GitHub/GitLab tokens, private keys, AWS keys, Slack tokens)
#   - project-specific patterns from a LOCAL file that is never pushed: .git/info/forbidden-patterns.txt
#     (one regular expression per line, # for comments; e.g. the format of your project numbers)
#   - for GitHub: author or committer e-mail that is not a noreply address
# Called by .githooks/pre-push. Manual check of the whole working tree:  .githooks\pre-push-check.ps1 -All
# In an emergency the check can be skipped with  git push --no-verify  (then check by hand!).
param([string]$Remote = "", [string]$Url = "", [switch]$All)
$ErrorActionPreference = "Stop"
$root = (git rev-parse --show-toplevel).Trim()

$rules = [ordered]@{
    "private network address" = '(?<![\d.])(10\.\d{1,3}\.\d{1,3}\.\d{1,3}|172\.(1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3})(?![\d.])'
    "personal Windows path"   = '(?i)([a-z]:\\+|/[a-z]/)users[\\/]+(?!public\b)[a-z0-9._-]+'
    "e-mail address"          = '(?i)[a-z0-9._%+-]+@[a-z0-9-]+(\.[a-z0-9-]+)*\.[a-z]{2,}'
    "secret"                  = '(gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,}|glpat-[A-Za-z0-9_-]{20,}|-----BEGIN [A-Z ]*PRIVATE KEY-----|AKIA[0-9A-Z]{16}|xox[abpr]-[A-Za-z0-9-]{10,})'
}
$allowedMail = '(?i)^(info@inasoft\.ch|noreply@anthropic\.com|[0-9]+\+[a-z0-9-]+@users\.noreply\.github\.com|[a-z0-9-]+@users\.noreply\.github\.com|.*@example\.(com|org)|git@github\.com|git@gitlab\.com)$'

$local = Join-Path $root ".git\info\forbidden-patterns.txt"
if (Test-Path $local) {
    $i = 0
    foreach ($line in Get-Content $local) {
        $p = $line.Trim()
        if ($p -and -not $p.StartsWith("#")) { $i++; $rules["project-specific pattern $i (.git/info/forbidden-patterns.txt)"] = "(?i)$p" }
    }
}

$findings = New-Object System.Collections.Generic.List[string]
function Test-Text([string]$where, [string]$text) {
    foreach ($name in $rules.Keys) {
        foreach ($m in [regex]::Matches($text, $rules[$name])) {
            if ($name -eq "e-mail address" -and $m.Value -match $allowedMail) { continue }
            $snippet = $text.Trim(); if ($snippet.Length -gt 140) { $snippet = $snippet.Substring(0, 140) + "..." }
            $findings.Add("$where  [${name}: $($m.Value)]`n      $snippet")
        }
    }
}

if ($All) {
    foreach ($f in git -C $root ls-files) {
        $path = Join-Path $root $f
        if ($f -eq "LICENSE" -or -not (Test-Path $path)) { continue }
        $bytes = [IO.File]::ReadAllBytes($path)
        if ($bytes -contains 0) { continue }   # binary
        $n = 0
        foreach ($line in [Text.Encoding]::UTF8.GetString($bytes) -split "`n") { $n++; Test-Text "${f}:$n" $line }
    }
} else {
    $zero = "0000000000000000000000000000000000000000"
    $isGitHub = $Url -match "github\.com"
    $refs = if ([Console]::IsInputRedirected) { [Console]::In.ReadToEnd() -split "`n" } else { @() }
    foreach ($ref in $refs) {
        $parts = "$ref".Trim() -split '\s+'
        if ($parts.Count -lt 4 -or $parts[1] -eq $zero) { continue }   # branch deletion
        $localSha = $parts[1]; $remoteSha = $parts[3]
        $commits = if ($remoteSha -eq $zero) { git rev-list $localSha --not --remotes="$Remote" } else { git rev-list "$remoteSha..$localSha" }
        foreach ($c in $commits) {
            $short = $c.Substring(0, 8)
            $meta = git show -s --format="%ae%n%ce" $c
            if ($isGitHub) {
                foreach ($mail in $meta) {
                    if ($mail -notmatch 'noreply') { $findings.Add("commit $short  [author/committer e-mail is not a noreply address: $mail]") }
                }
            }
            Test-Text "commit $short message" ((git show -s --format=%B $c) -join "`n")
            $file = ""; $n = 0
            foreach ($line in git show --format= --unified=0 --no-color $c) {
                if ($line -match '^\+\+\+ b/(.*)') { $file = $Matches[1]; continue }
                if ($line -match '^@@ -\S+ \+(\d+)') { $n = [int]$Matches[1] - 1; continue }
                if ($line.StartsWith("+") -and $file -ne "LICENSE") { $n++; Test-Text "commit $short ${file}:$n" $line.Substring(1) }
            }
        }
    }
}

if ($findings.Count -gt 0) {
    Write-Host ""
    Write-Host "PUSH STOPPED: $($findings.Count) finding(s) that must not leave this computer:" -ForegroundColor Red
    $findings | Select-Object -First 40 | ForEach-Object { Write-Host "  $_" }
    Write-Host ""
    Write-Host "Remove the data (amend or rewrite the commit), then push again. See CLAUDE.md, 'No customer or project data'."
    exit 1
}
if ($All) { Write-Host "Check passed: no findings in the working tree." }
exit 0
