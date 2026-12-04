# MCP by Inasoft - MCP server for Visual Components
# Copyright (C) 2026 Inasoft Systems GmbH
# SPDX-License-Identifier: AGPL-3.0-only
# Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

# Applies the GitHub settings that the free plan only allows on public repositories. Run it right after the
# repository was switched to public (Settings > General > Danger Zone > Change visibility).
#   - ruleset "protect main": no deletion, no force push, changes via pull request; repository admins may bypass
#   - ruleset "protect release tags": only repository admins create, move or delete tags v*
#   - secret scanning with push protection, private vulnerability reporting
# Needs the GitHub CLI, logged in with an account that is admin of the repository (gh auth login).
param([string]$Repo = "inasoft-gmbh/mcp-for-visual-components-by-inasoft")
$ErrorActionPreference = "Stop"
$gh = (Get-Command gh -ErrorAction SilentlyContinue).Source
if (-not $gh) { $gh = "C:\Program Files\GitHub CLI\gh.exe" }

$visibility = & $gh repo view $Repo --json visibility --jq .visibility
if ($visibility -ne "PUBLIC") { throw "$Repo is $visibility; switch it to public first." }

function Add-Ruleset([string]$json) {
    $file = [IO.Path]::GetTempFileName()
    [IO.File]::WriteAllText($file, $json)
    try { & $gh api -X POST "repos/$Repo/rulesets" --input $file | Out-Null } finally { Remove-Item $file }
}

# RepositoryRole 5 = admin
Add-Ruleset @'
{"name":"protect main","target":"branch","enforcement":"active",
 "conditions":{"ref_name":{"include":["~DEFAULT_BRANCH"],"exclude":[]}},
 "rules":[{"type":"deletion"},{"type":"non_fast_forward"},
          {"type":"pull_request","parameters":{"required_approving_review_count":0,"dismiss_stale_reviews_on_push":false,
           "require_code_owner_review":false,"require_last_push_approval":false,"required_review_thread_resolution":false}}],
 "bypass_actors":[{"actor_id":5,"actor_type":"RepositoryRole","bypass_mode":"always"}]}
'@
Add-Ruleset @'
{"name":"protect release tags","target":"tag","enforcement":"active",
 "conditions":{"ref_name":{"include":["refs/tags/v*"],"exclude":[]}},
 "rules":[{"type":"creation"},{"type":"update"},{"type":"deletion"}],
 "bypass_actors":[{"actor_id":5,"actor_type":"RepositoryRole","bypass_mode":"always"}]}
'@
Write-Host "Rulesets created."

$security = '{"security_and_analysis":{"secret_scanning":{"status":"enabled"},"secret_scanning_push_protection":{"status":"enabled"}}}'
$file = [IO.Path]::GetTempFileName(); [IO.File]::WriteAllText($file, $security)
try { & $gh api -X PATCH "repos/$Repo" --input $file | Out-Null } finally { Remove-Item $file }
& $gh api -X PUT "repos/$Repo/private-vulnerability-reporting" | Out-Null
Write-Host "Secret scanning, push protection and private vulnerability reporting enabled."
