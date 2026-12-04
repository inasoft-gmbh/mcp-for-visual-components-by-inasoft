# MCP by Inasoft - MCP server for Visual Components
# Copyright (C) 2026 Inasoft Systems GmbH
# SPDX-License-Identifier: AGPL-3.0-only
# Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

# Test helper: calls a tool of the MCP server directly via HTTP.
#   .\mcp-call.ps1 vc_get_info
#   .\mcp-call.ps1 vc_run_python '{"code":"print(1+1)"}'
#   .\mcp-call.ps1 -List
param(
    [string]$Tool,
    [string]$ArgsJson = "{}",
    [string]$Url = "http://127.0.0.1:8765/mcp",
    [string]$Token,
    [switch]$List,
    [switch]$Init,
    [string]$SaveImage
)
$headers = @{}
if (-not $Token) {
    # same as the bridge: use the token from the plugin settings of this Windows user, if one is set
    $settings = Join-Path $env:APPDATA "VcMcp\settings.json"
    if (Test-Path $settings) { try { $Token = (Get-Content $settings -Raw | ConvertFrom-Json).Token } catch { } }
}
if ($Token) { $headers["Authorization"] = "Bearer $Token" }

function Send($obj) {
    $json = $obj | ConvertTo-Json -Depth 20 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $r = Invoke-WebRequest -Uri $Url -Method Post -Body $bytes -ContentType "application/json" -Headers $headers -UseBasicParsing -TimeoutSec 600
    return [Text.Encoding]::UTF8.GetString($r.RawContentStream.ToArray())
}

if ($Init) {
    Send @{ jsonrpc = "2.0"; id = 1; method = "initialize"; params = @{ protocolVersion = "2025-06-18"; capabilities = @{}; clientInfo = @{ name = "mcp-call"; version = "1" } } }
    return
}
if ($List) {
    $r = (Send @{ jsonrpc = "2.0"; id = 1; method = "tools/list" }) | ConvertFrom-Json
    $r.result.tools | ForEach-Object { "{0,-22} {1}" -f $_.name, $_.description.Substring(0, [Math]::Min(90, $_.description.Length)) }
    return
}
$arguments = $ArgsJson | ConvertFrom-Json
$raw = Send @{ jsonrpc = "2.0"; id = 1; method = "tools/call"; params = @{ name = $Tool; arguments = $arguments } }
$r = $raw | ConvertFrom-Json
if ($r.error) { "RPC ERROR: " + $r.error.message; return }
if ($r.result.isError) { "TOOL ERROR:" }
foreach ($c in $r.result.content) {
    if ($c.type -eq "text") { $c.text }
    elseif ($c.type -eq "image") {
        if ($SaveImage) { [IO.File]::WriteAllBytes($SaveImage, [Convert]::FromBase64String($c.data)); "Image saved: $SaveImage" }
        else { "(image, $($c.data.Length) characters Base64)" }
    }
}
