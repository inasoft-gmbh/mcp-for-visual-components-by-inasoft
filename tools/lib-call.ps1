# MCP by Inasoft - MCP server for Visual Components
# Copyright (C) 2026 Inasoft Systems GmbH
# SPDX-License-Identifier: AGPL-3.0-only
# Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

# Development helper: calls a function from vcmcp_lib.py directly from the source file,
# without rebuilding the plugin.   .\lib-call.ps1 robot_info '{"component":"R1"}'
param([string]$Function, [string]$ArgsJson = "{}")
$lib = (Resolve-Path "$PSScriptRoot\..\src\VcMcp.Plugin\Python\vcmcp_lib.py").Path
$code = @"
import json
_g = {'__name__': 'vcmcp_lib_dev'}
with open(r'$lib', encoding='utf-8') as _f:
    exec(compile(_f.read(), 'vcmcp_lib.py', 'exec'), _g)
print(json.dumps(_g['$Function'](json.loads(r'''$ArgsJson''')), indent=1, default=str))
"@
& "$PSScriptRoot\mcp-call.ps1" vc_run_python (@{ code = $code } | ConvertTo-Json -Compress)
