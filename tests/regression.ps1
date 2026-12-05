# MCP by Inasoft - MCP server for Visual Components
# Copyright (C) 2026 Inasoft Systems GmbH
# SPDX-License-Identifier: AGPL-3.0-only
# Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

# Regression test of the MCP server plugin against a running Visual Components 5.1.
# Builds its own test layouts from the eCatalog, calls the tools over HTTP and checks fixed expectations.
# The open layout is DISCARDED. Writes tests\results\regression-<time>.md and exits with 1 if a check fails.
#
#   .\tests\regression.ps1                 run all groups
#   .\tests\regression.ps1 -Only robots    run one group (core, simulation, robots, documentation, modeling, process, flow, domains)
#   .\tests\regression.ps1 -StartVc        start Visual Components first if it is not running
#   .\tests\regression.ps1 -Match "Palletizing:*"   only checks whose name matches (later checks may need the layout of earlier ones)
#   -KeepLayout                             leave the last test layout open (for debugging)
param(
    [string]$Url = "http://127.0.0.1:8765/mcp",
    [string]$Only = "",
    [string]$Match = "",
    [switch]$KeepLayout,
    [switch]$StartVc
)
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$models = Join-Path $env:PUBLIC "Documents\Visual Components\5.1\Models\Components"
# generic robot of the Visual Components library, size set with its Reach parameter
$robotModel = Join-Path $models "Visual Components\Robots\Generic Articulated Robot.vcmx"
$feederModel = Join-Path $models "Visual Components\Feeders\Feeder.vcmx"
$conveyorModel = Join-Path $models "Visual Components\Conveyors\Conveyor.vcmx"
$processModel = Join-Path $models "Visual Components\Flow Components\Inline Process.vcmx"
$controllerModel = Join-Path $models "Visual Components\Transport Controllers\Human Transport Controller.vcmx"
$tmp = Join-Path $env:TEMP "vcmcp-regression"
New-Item -ItemType Directory -Force $tmp | Out-Null

# ---------------------------------------------------------------- MCP calls

$headers = @{}
$settingsFile = Join-Path $env:APPDATA "VcMcp\settings.json"
if (Test-Path $settingsFile) {
    try { $tok = (Get-Content $settingsFile -Raw | ConvertFrom-Json).Token; if ($tok) { $headers["Authorization"] = "Bearer $tok" } } catch { }
}

function Invoke-Rpc($method, $params) {
    $body = @{ jsonrpc = "2.0"; id = 1; method = $method; params = $params } | ConvertTo-Json -Depth 30 -Compress
    $r = Invoke-WebRequest -Uri $Url -Method Post -Body ([Text.Encoding]::UTF8.GetBytes($body)) -ContentType "application/json" `
        -Headers $headers -UseBasicParsing -TimeoutSec 900
    return [Text.Encoding]::UTF8.GetString($r.RawContentStream.ToArray()) | ConvertFrom-Json
}

# Calls a tool; returns the parsed JSON result (or the text). Throws on an RPC or tool error unless -AllowError.
function Call([string]$tool, $arguments = @{}, [switch]$AllowError) {
    $r = Invoke-Rpc "tools/call" @{ name = $tool; arguments = $arguments }
    if ($r.error) { throw "$tool -> RPC error: $($r.error.message)" }
    $text = ($r.result.content | Where-Object { $_.type -eq "text" } | Select-Object -First 1).text
    if ($r.result.isError -and -not $AllowError) { throw "$tool -> $text" }
    $parsed = $null
    if ($text -and ($text.TrimStart().StartsWith("{") -or $text.TrimStart().StartsWith("["))) { try { $parsed = $text | ConvertFrom-Json } catch { } }
    $out = if ($parsed -ne $null) { $parsed } else { $text }
    if ($AllowError) { return @{ isError = [bool]$r.result.isError; value = $out; content = $r.result.content } }
    return $out
}

function Py([string]$code) {
    $r = Call "vc_run_python" @{ code = $code; timeout_s = 120 }
    return $r
}

function Add-Model([string]$path, [string]$name, $reach = $null) {
    if (-not (Test-Path $path)) { throw "Model not found: $path" }
    Call "vc_add_component" @{ path = $path; name = $name } | Out-Null
    if ($reach) { Call "vc_set_property" @{ component = $name; property = "Reach"; value = $reach } | Out-Null }
}

# ---------------------------------------------------------------- test bookkeeping

$results = New-Object System.Collections.Generic.List[object]
$group = ""
function Test-Step([string]$name, [scriptblock]$body) {
    if ($Only -and $group -ne $Only) { return }
    if ($Match -and $name -notlike $Match) { return }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $detail = ""
    $ok = $false
    try {
        $detail = & $body
        $ok = $true
    } catch {
        $detail = $_.Exception.Message
    }
    $watch.Stop()
    $entry = [pscustomobject]@{ Group = $group; Name = $name; Ok = $ok; Seconds = [math]::Round($watch.Elapsed.TotalSeconds, 1); Detail = "$detail" }
    $results.Add($entry)
    $mark = if ($ok) { "OK  " } else { "FAIL" }
    Write-Host ("[{0}] {1,-13} {2,-48} {3,5}s  {4}" -f $mark, $group, $name, $entry.Seconds, ("$detail" -replace "\s+", " ").Substring(0, [Math]::Min(90, ("$detail").Length)))
}
function Assert($condition, [string]$message) { if (-not $condition) { throw $message } }

# ---------------------------------------------------------------- start

if ($StartVc -and -not (Get-Process | Where-Object { $_.ProcessName -eq "VisualComponents.Engine" })) {
    $vc = "C:\Program Files\Visual Components\Visual Components Professional 5.1"
    Start-Process "$vc\VisualComponents.Engine.exe" -WorkingDirectory $vc
    for ($i = 0; $i -lt 60; $i++) { Start-Sleep 3; try { $c = New-Object Net.Sockets.TcpClient; $c.Connect("127.0.0.1", ([Uri]$Url).Port); $c.Close(); break } catch { } }
    Start-Sleep 10
}
$started = Get-Date

# ================================================================ core
$group = "core"
Test-Step "server answers, version matches VERSION" {
    $info = Call "vc_get_info"
    $expected = (Get-Content (Join-Path $root "VERSION") -Raw).Trim()
    Assert ($info.plugin_version -eq $expected) "plugin_version $($info.plugin_version), VERSION file $expected"
    "plugin $($info.plugin_version), VC $($info.version)"
}
Test-Step "all expected tools are listed" {
    $names = (Invoke-Rpc "tools/list" @{}).result.tools | ForEach-Object { $_.name }
    $expected = "vc_get_info vc_run_python vc_add_component vc_set_transform vc_undo vc_simulation_run vc_robot_teach vc_via_solver " +
                "vc_path_check vc_cycle_time vc_robot_placement vc_collision_detector vc_drawing vc_physics vc_navigation " +
                "vc_parameter_study vc_assembly vc_product_filter vc_pm_resources vc_screenshot vc_layout_check vc_check_reach " +
                "vc_palletize vc_simulation_status vc_feature vc_colliders vc_property vc_link vc_mesh vc_parametrize vc_physics_settings " +
                "vc_physics_stats vc_recorder vc_scatter vc_script_eval vc_primitives vc_bounds vc_props vc_relpose vc_export_animation vc_human_pose " +
                "vc_move_group vc_robot_motion_log vc_throughput vc_human"
    $missing = $expected.Split(" ") | Where-Object { $names -notcontains $_ }
    Assert ($missing.Count -eq 0) ("missing: " + ($missing -join ", ") + " (tool groups switched off in the panel?)")
    "$($names.Count) tools"
}
Test-Step "run_python variables survive internal server scripts" {
    Py "c = 123`ns = [1, 2]" | Out-Null
    Call "vc_python_api" @{ search = "MaxSpeed" } | Out-Null      # its script used to overwrite 's'
    Call "vc_get_info" | Out-Null
    $r = Py "result = [c, len(s)]"
    Assert ("$r" -match "123" -and "$r" -match "2") "c/s after other tools: $r"
    "c and s unchanged"
}
Test-Step "Python calls do not pile up in sys.modules" {
    $count = "import sys`nresult = len([m for m in list(sys.modules.values()) if '_vcmcp_code_file' in getattr(m, '__dict__', {})])"
    $n0 = Py $count
    for ($i = 0; $i -lt 5; $i++) { Call "vc_get_info" | Out-Null; Call "vc_list_components" | Out-Null }
    $n1 = Py $count
    $err = Call "vc_get_messages" @{ count = 10; min_level = "Error"; contains = "not found in sys.modules" }
    $n1 = [int]([regex]::Match("$n1", "\d+").Value)
    Assert ($n1 -le 2 -and "$err" -notmatch "sys.modules") "modules before/after: $n0 / $n1; errors: $err"
    "$n1 module(s) left"
}
Test-Step "new layout, add components, list" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Add-Model $feederModel "F1"
    Add-Model $conveyorModel "C1"
    $list = Call "vc_list_components"
    Assert ($list.count -eq 2) "expected 2 components, got $($list.count)"
    "2 components"
}
Test-Step "set transform, undo and redo" {
    Call "vc_set_transform" @{ component = "C1"; x = 2000 } | Out-Null
    $x1 = ((Call "vc_list_components").components | Where-Object name -eq "C1").x
    Call "vc_undo" | Out-Null
    $x0 = ((Call "vc_list_components").components | Where-Object name -eq "C1").x
    Call "vc_undo" @{ redo = $true } | Out-Null
    $x2 = ((Call "vc_list_components").components | Where-Object name -eq "C1").x
    Assert ($x1 -eq 2000 -and $x0 -ne 2000 -and $x2 -eq 2000) "x after set/undo/redo: $x1 / $x0 / $x2"
    "2000 -> $x0 -> 2000"
}
Test-Step "connect feeder to conveyor" {
    $r = Call "vc_connect" @{ component_a = "F1"; component_b = "C1" }
    Assert $r.connected "not connected"
    $r.interface_a + " -> " + $r.interface_b
}
Test-Step "screenshot returns an image" {
    $r = Call "vc_screenshot" @{} -AllowError
    $img = $r.content | Where-Object { $_.type -eq "image" }
    Assert ($img -ne $null -and $img.data.Length -gt 1000) "no image"
    "$([math]::Round($img.data.Length / 1024)) kB Base64"
}
Test-Step "run_python: vc/app/world predefined, pitfall hints, warnings hidden" {
    Py "world = None" | Out-Null
    $r = Call "vc_run_python" @{ code = "print('W=' + world.Name, vc.__name__, app is not None)"; reset = $true }
    Assert ("$r" -match "W=" -and "$r" -match "vcCore True") "predefined names: $r"
    $e = Call "vc_run_python" @{ code = "print(world.Components[0].Behaviours)" } -AllowError
    $t = ($e.content | Where-Object { $_.type -eq "text" } | Select-Object -First 1).text
    Assert ($e.isError -and $t -match "Hint: .*c\.Behaviors") "Behaviours hint: $t"
    $e = Call "vc_run_python" @{ code = "world.Components[0].getProperty('X')" } -AllowError
    $t = ($e.content | Where-Object { $_.type -eq "text" } | Select-Object -First 1).text
    Assert ($t -match "Properties\['") "getProperty hint: $t"
    $w = Call "vc_run_python" @{ code = "import os`nt = open(os.__file__).read()`nprint('ok')" }
    Assert ("$w" -notmatch "ResourceWarning") "warning not hidden: $w"
    $w = Call "vc_run_python" @{ code = "import os`nt = open(os.__file__).read()`nprint('ok')"; show_warnings = $true }
    Assert ("$w" -match "ResourceWarning") "show_warnings did not show it: $w"
    $rec = Call "vc_recipes" @{ topic = "pitfalls" }
    Assert ("$rec" -match "c\.Behaviours" -and "$rec" -match "vcMatrix\.new") "recipes pitfall section: $("$rec".Substring(0, [math]::Min(200, "$rec".Length)))"
    "world after reset, 2 hints, warnings hidden/shown, recipes table"
}
Test-Step "vc_props, vc_bounds without items, vc_relpose, component references by name" {
    Add-Model $robotModel "PropBot" 1800
    Call "vc_set_transform" @{ component = "PropBot"; x = -2000; y = 1000; rz = 90 } | Out-Null
    $r = Call "vc_props" @{ read = @{ "PropBot" = @("Reach", "SignalActions::MultiGrasp", "SignalActions::DetectionVolume", "Nope"); "C1" = @("ConveyorLength") } }
    Assert ($r.properties.PropBot.Reach.value -eq 1800 -and $r.properties.PropBot.Nope.error -and $r.errors -eq 1 -and $r.properties.C1.ConveyorLength.value -gt 0) "read: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $w = Call "vc_props" @{ write = @{ "PropBot" = @{ "SignalActions::ExcludeGrasping" = @("C1"); "SignalActions::DetectionVolume" = @(70, 70, 70) } } }
    Assert (($w.properties.PropBot."SignalActions::ExcludeGrasping".value -join ",") -eq "C1" -and $w.properties.PropBot."SignalActions::DetectionVolume".previous[0] -eq 50) "write: $($w | ConvertTo-Json -Depth 6 -Compress)"
    $s = Call "vc_robot_signal_actions" @{ component = "PropBot"; action = "settings"; settings = @{ ExcludeGrasping = @("F1", "C1"); ExcludeReleasingTo = @() } }
    Assert (($s.changed.ExcludeGrasping -join ",") -eq "F1,C1") "signal action settings: $($s | ConvertTo-Json -Compress)"
    $b = Call "vc_bounds" @{}
    $names = $b.boxes | ForEach-Object { $_.item }
    $cb = $b.boxes | Where-Object item -eq "C1"
    Assert ($names -contains "PropBot" -and $names -contains "C1" -and $cb.half_diagonal[0] * 2 -eq $cb.size[0]) "bounds: $($names -join ', ')"
    $p = Call "vc_relpose" @{ a = "PropBot"; b = "C1" }
    $m = Py "a = world.findComponent('PropBot').WorldPositionMatrix`nb = world.findComponent('C1').WorldPositionMatrix`na.invert()`nr = a * b`nresult = [round(r.P.X, 1), round(r.P.Y, 1), round(r.WPR.Z, 1)]"
    $hand = [regex]::Matches("$m", "-?\d+(\.\d+)?") | ForEach-Object { [double]$_.Value }
    Assert ([math]::Abs($p.b_in_a.x - $hand[0]) -lt 0.1 -and [math]::Abs($p.b_in_a.y - $hand[1]) -lt 0.1 -and [math]::Abs($p.b_in_a.rz - $hand[2]) -lt 0.1) "relpose $($p.b_in_a | ConvertTo-Json -Compress) vs by hand $m"
    $f = Call "vc_relpose" @{ a = "PropBot/flange"; b = "PropBot/TOOL[1]" }
    Assert ($f.distance_mm -lt 0.01) "flange to TOOL[1]: $($f | ConvertTo-Json -Compress)"
    Call "vc_delete_component" @{ name = "PropBot" } | Out-Null
    "6 reads, ExcludeGrasping by name, $($names.Count) boxes, relpose = by hand"
}
Test-Step "step values refused, vc_move_group moves an attached child once, parent in the list, helpers reset" {
    Call "vc_primitives" @{ component = "StepBox"; position = @(-3000, -3000, 0); primitives = @(@{ type = "box"; name = "B"; size = @(400, 400, 400) }) } | Out-Null
    Call "vc_property" @{ component = "StepBox"; action = "create"; name = "Kind"; type = "string"; default = "Belt Conveyor"; step_values = @("Belt Conveyor", "Roll Conveyor") } | Out-Null
    $bad = Call "vc_props" @{ write = @{ "StepBox" = @{ Kind = "Roller Conveyor" } } }
    Assert ($bad.errors -eq 1 -and "$($bad.properties.StepBox.Kind.error)" -match "Roll Conveyor") "not refused: $($bad | ConvertTo-Json -Depth 6 -Compress)"
    $fix = Call "vc_props" @{ write = @{ "StepBox" = @{ Kind = "roll conveyor" } } }
    Assert ($fix.properties.StepBox.Kind.value -eq "Roll Conveyor") "spelling not corrected: $($fix | ConvertTo-Json -Depth 6 -Compress)"
    $set = Call "vc_set_property" @{ component = "StepBox"; property = "Kind"; value = "Roller Conveyor" } -AllowError
    Assert ($set.isError -and "$($set.value)" -match "not an allowed value") "vc_set_property: $($set.value)"
    Call "vc_primitives" @{ component = "StepChild"; position = @(-3000, -3000, 400); primitives = @(@{ type = "box"; name = "C"; size = @(100, 100, 100) }) } | Out-Null
    Call "vc_attach" @{ component = "StepChild"; parent = "StepBox" } | Out-Null
    $list = Call "vc_list_components" @{ filter = "StepChild" }
    Assert ($list.components[0].parent -eq "StepBox") "parent: $($list | ConvertTo-Json -Depth 4 -Compress)"
    $m = Call "vc_move_group" @{ components = @("StepBox", "StepChild"); dx = 500 }
    $after = (Call "vc_list_components" @{ filter = "StepChild" }).components[0]
    Assert ([math]::Abs($after.x - (-2500)) -lt 0.1 -and @($m.moved).Count -eq 1 -and $m.moved_with_carrier[0].moves_with -eq "StepBox") "child x = $($after.x): $($m | ConvertTo-Json -Depth 5 -Compress)"
    Call "vc_undo" | Out-Null
    $back = (Call "vc_list_components" @{ filter = "StepBox" }).components | Where-Object name -eq "StepBox"
    Assert ([math]::Abs($back.x - (-3000)) -lt 0.1) "undo: StepBox x = $($back.x)"
    Py "mat = 5" | Out-Null
    $h = Py "result = [type(mat(1, 2, 3)).__name__, type(_vc_vec(1, 2, 3)).__name__]"
    Assert ("$h" -match "vcMatrix" -and "$h" -match "vcVector") "helpers after 'mat = 5': $h"
    Call "vc_delete_component" @{ name = "StepChild" } | Out-Null
    Call "vc_delete_component" @{ name = "StepBox" } | Out-Null
    "step value refused and corrected, child moved once, undo, helpers reset"
}

# ================================================================ simulation
$group = "simulation"
Test-Step "simulation run: 20 s with feeder interval 5 s gives 4 parts" {
    Call "vc_product_creator_mode" @{ component = "F1"; mode = "single"; interval = 5 } | Out-Null
    $r = Call "vc_simulation_run" @{ duration_s = 20; reset = $true }
    $parts = ($r.statistics | Where-Object component -eq "F1").PartsExited
    Assert ($parts -eq 4) "F1.PartsExited = $parts"
    "F1.PartsExited = $parts, $($r.real_time_s) s real time"
}
Test-Step "glTF export: srv.move without jumps, dynamic parts, check, preview; relpose at_time_s; fbx refused" {
    # a door whose servo joint is moved by srv.move (0 -> 550 mm, 500 mm/s, 2000 mm/s2): ~1.35 s, must not jump
    Py "c = world.createComponent('TDoor')" | Out-Null
    Call "vc_feature" @{ component = "TDoor"; action = "create"; type = "block"; name = "Frame"; dims = @{ length = 100; width = 100; height = 50 }; centered = $true } | Out-Null
    Call "vc_link" @{ component = "TDoor"; name = "Lift"; type = "translational"; axis = "Z"; min = 0; max = 800 } | Out-Null
    Call "vc_feature" @{ component = "TDoor"; action = "create"; type = "block"; name = "Panel"; node = "Lift"; dims = @{ length = 600; width = 20; height = 400 }; centered = $true } | Out-Null
    Py "import vcBehaviors as vb`nd = world.findComponent('TDoor')`nj = [b for b in d.Behaviors if b.Type == vb.vcBehaviorType.SERVO_CONTROLLER][0].getJoint(0)`nj.MaxSpeed = 500; j.MaxAcceleration = 2000; j.MaxDeceleration = 2000" | Out-Null
    $script = "import vcCore as vc, vcBehaviors as vb`ncomp = vc.getComponent()`nasync def OnRun():`n    srv = [b for b in comp.Behaviors if b.Type == vb.vcBehaviorType.SERVO_CONTROLLER][0]`n    await vc.delay(1.0)`n    await srv.move([550])`n"
    Call "vc_component_script" @{ component = "TDoor"; action = "set"; name = "Mover"; script = $script } | Out-Null
    # pose inside a running srv.move: at 1.7 s = 62.5 (ramp) + 0.45 s * 500 = 287.5 mm
    $p = Call "vc_relpose" @{ a = "TDoor"; b = "TDoor/Lift"; at_time_s = 1.7 }
    Assert ([math]::Abs($p.b_in_a.z - 287.5) -lt 1) "relpose at 1.7 s: z = $($p.b_in_a.z)"
    $glb = Join-Path $env:TEMP "VcMcp_regression.glb"
    $e = Call "vc_export_animation" @{ path = $glb; duration_s = 12; fps = 25 }
    Assert ($e.state -eq "finished" -and $e.result.check_errors -eq "none") "export: $($e | ConvertTo-Json -Depth 5 -Compress)"
    Assert ($e.result.objects_appearing_later -ge 2) "dynamic parts: $($e.result.objects_appearing_later)"
    $left = Py "result = [c.Name for c in world.Components if c.Name == 'GLTF_Recorder']"
    Assert ("$left" -notmatch "GLTF_Recorder") "recorder left: $left"
    $b = [IO.File]::ReadAllBytes($glb)
    $js = [Text.Encoding]::UTF8.GetString($b, 20, [BitConverter]::ToUInt32($b, 12)) | ConvertFrom-Json
    $lift = [array]::IndexOf(@($js.nodes | ForEach-Object { $_.name }), "TDoor|Lift")
    $ch = $js.animations[0].channels | Where-Object { $_.target.node -eq $lift -and $_.target.path -eq "translation" }
    $keys = $js.accessors[$js.animations[0].samplers[$ch.sampler].input].count
    Assert ($keys -ge 30) "door keys: $keys (a jump would give 2-3)"
    $c = Call "vc_export_animation" @{ action = "check"; path = $glb }
    $png = Join-Path $env:TEMP "VcMcp_regression.png"
    Call "vc_export_animation" @{ action = "preview"; path = $glb; time_s = 6; png = $png } | Out-Null
    Assert ((Test-Path $png) -and $c.errors -eq "none") "check/preview: $($c | ConvertTo-Json -Compress)"
    $f = Call "vc_export" @{ path = (Join-Path $env:TEMP "VcMcp_regression.fbx") } -AllowError
    $ft = ($f.content | Where-Object { $_.type -eq "text" } | Select-Object -First 1).text
    Assert (-not $f.isError -or $ft -match "vc_export_animation") "fbx: $ft"
    Call "vc_delete_component" @{ name = "TDoor" } | Out-Null
    Remove-Item $glb, $png -ErrorAction SilentlyContinue
    "door at 1.7 s = $($p.b_in_a.z) mm, $($e.result.objects) objects, $keys door keys, $($e.result.size_mb) MB"
}
Test-Step "parameter study: interval 2 / 5 s gives 10 / 4 parts" {
    $study = @{
        duration_s = 20
        parameters = @(@{ tool = "vc_product_creator_mode"; arguments = @{ component = "F1"; mode = "single" }; argument = "interval"; values = @(2, 5) })
        metrics = @("F1.PartsExited")
        restore = @(@{ tool = "vc_product_creator_mode"; arguments = @{ component = "F1"; mode = "single"; interval = 5 } })
    }
    $r = Call "vc_parameter_study" $study
    $v = $r.results | ForEach-Object { $_.metrics."F1.PartsExited" }
    Assert ($v[0] -eq 10 -and $v[1] -eq 4) "results $($v -join ' / ')"
    "results $($v -join ' / ')"
}
Test-Step "parameter study restores a property" {
    $r = Call "vc_parameter_study" @{ duration_s = 5; parameters = @(@{ component = "C1"; property = "ConveyorSpeed"; values = @(100, 400) }) }
    $now = ((Call "vc_get_component" @{ name = "C1" }).properties | Where-Object name -eq "ConveyorSpeed").value
    Assert ($now -eq $r.original_values."C1.ConveyorSpeed") "speed now $now, original $($r.original_values.'C1.ConveyorSpeed')"
    "ConveyorSpeed back to $now"
}
Test-Step "T4: script change while paused keeps the script scheduler working" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Py @'
import vcCore as vc, vcFeatures as vf, vcBehaviors as vb
w = vc.getApplication().WorldManager.ActiveWorld
c = w.createComponent("Ticker")
b = c.RootFeature.create(vf.vcFeatureType.BLOCK, "Block")
for k, v in (("Length", "100"), ("Width", "100"), ("Height", "100")): b.Properties[k].Value = v
c.rebuild()
s = c.createBehavior(vb.vcBehaviorType.PYTHON_SCRIPT, "TickScript")
s.Script = "import vcCore as vc\ncomp = vc.getComponent()\nasync def OnRun():\n    while True:\n        m = comp.PositionMatrix; m.translateRel(1, 0, 0); comp.PositionMatrix = m\n        await vc.delay(0.004)\n"
'@ | Out-Null
    Call "vc_simulation_run" @{ duration_s = 0.5; reset = $true; speed_factor = 1 } | Out-Null
    # bypass the automatic reset of vc_run_python (worst case), then heal on reset
    Py 'import vcCore as vc; s = vc.getApplication().WorldManager.ActiveWorld.findComponent("Ticker").findBehavior("TickScript"); setattr(s, "Scr" + "ipt", s.Script.replace("translateRel(1,", "translateRel(2,"))' | Out-Null
    Call "vc_simulation" @{ action = "reset" } | Out-Null
    $r = Call "vc_simulation_run" @{ duration_s = 0.5; speed_factor = 1 }
    $x = ((Call "vc_list_components").components | Where-Object name -eq "Ticker").x
    $bad = @($r.new_messages | Where-Object { $_ -like "*Invalid use of schedule*" })
    Assert ($bad.Count -eq 0 -and $x -gt 150) "x = $x, messages: $($r.new_messages -join ' / ')"
    "script runs after the change, x = $x"
}
Test-Step "T5: changes at t=0 (tool and Python) survive run and reset" {
    Call "vc_simulation" @{ action = "reset" } | Out-Null
    Py 'import vcCore as vc; w = vc.getApplication().WorldManager.ActiveWorld; [b.delete() for b in list(w.findComponent("Ticker").Behaviors) if b.Name == "TickScript"]' | Out-Null
    Add-Model $conveyorModel "MovedByTool"
    Call "vc_set_transform" @{ component = "MovedByTool"; x = 1234 } | Out-Null
    Py 'import vcCore as vc; c = vc.getApplication().WorldManager.ActiveWorld.findComponent("Ticker"); c.PositionMatrix = mat(-777, 0, 0)' | Out-Null
    Call "vc_simulation_run" @{ duration_s = 1; speed_factor = 5 } | Out-Null
    Call "vc_simulation" @{ action = "reset" } | Out-Null
    $l = (Call "vc_list_components").components
    $a = ($l | Where-Object name -eq "MovedByTool").x; $b = ($l | Where-Object name -eq "Ticker").x
    Assert ($a -eq 1234 -and $b -eq -777) "MovedByTool x=$a, Ticker x=$b"
    "both kept: 1234 / -777"
}
Test-Step "F1: background run with status, speed restored" {
    Call "vc_simulation" @{ action = "status"; speed_factor = 1 } | Out-Null
    $s = Call "vc_simulation_run" @{ duration_s = 4; reset = $true; background = $true; speed_factor = 4 }
    $blocked = Call "vc_set_transform" @{ component = "Ticker"; x = 0 } -AllowError
    $st = $null
    for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; $st = Call "vc_simulation_status"; if ($st.state -ne "running") { break } }
    $speed = (Call "vc_simulation" @{ action = "status" }).speed_factor
    Assert ($s.run_id -and $blocked.isError -and $st.state -eq "finished" -and $st.result.simulation_time_s -ge 3.9 -and $speed -eq 1) "state $($st.state), t $($st.result.simulation_time_s), speed $speed, blocked $($blocked.isError)"
    "finished at t=$($st.result.simulation_time_s) in $($st.result.real_time_s) s, layout change blocked meanwhile"
}

# ================================================================ robots
$group = "robots"
Test-Step "robot layout with wall and detector" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Add-Model $robotModel "R1" 1600
    Py @'
import vcCore as vc, vcFeatures as vf, vcExecutor as vx
w = vc.getApplication().WorldManager.ActiveWorld
r = w.findComponent("R1"); ex = r.findBehavior("Executor")
ctrl = [b for b in r.Behaviors if "ROBOT_CONTROLLER" in str(b.Type)][0]
def pose(a1, j2=10, j3=80, j5=40):
    for i, v in enumerate([a1, j2, j3, 0, j5, 0]): ctrl.Joints[i].CurrentValue = v
main = ex.Program.MainRoutine; main.clear()
for a1, t, j2, j3, j5 in ((0, vx.vcStatementType.JOINT_MOTION, 10, 80, 40), (-90, vx.vcStatementType.JOINT_MOTION, 10, 80, 40),
                          (-90, vx.vcStatementType.LINEAR_MOTION, 20, 75, 30)):
    pose(a1, j2, j3, j5)
    s = main.createStatement(t); s.readIn()
# the wall stands where the flange passes half way (independent of the robot model)
pose(-45)
p = ctrl.FlangeNode.WorldPositionMatrix.P
wall = w.createComponent("Wall")
b = wall.RootFeature.create(vf.vcFeatureType.BLOCK, "Block")
for k, v in (("Length", "120"), ("Width", "120"), ("Height", str(round(p.Z + 150)))): b.Properties[k].Value = v
wall.rebuild()
m = vc.vcMatrix.new(); m.translateAbs(p.X - 60, p.Y - 60, 0); wall.PositionMatrix = m; wall.update()
pose(0)
'@ | Out-Null
    $d = Call "vc_collision_detector" @{ action = "create"; name = "RobotVsWall"; a = @("R1") }
    Assert $d.created.a_includes_attached "detector without attached components"
    "3 motions, detector " + ($d.created.b -join ",")
}
Test-Step "path check finds the collision through the wall" {
    $c = Call "vc_path_check" @{ component = "R1" }
    $hit = @($c.motions | Where-Object { $_.collision })
    Assert (-not $c.collision_free -and $hit.Count -ge 1 -and $hit[0].name -eq "P2") "collision_free=$($c.collision_free), hits: $(($hit | ForEach-Object name) -join ',')"
    "P2 collides with " + ($hit[0].collision.with -join ";")
}
Test-Step "cycle time without simulation" {
    $t = Call "vc_cycle_time" @{ component = "R1" }
    Assert ($t.cycle_time_s -gt 0.3 -and $t.cycle_time_s -lt 5) "cycle_time_s = $($t.cycle_time_s)"
    "$($t.cycle_time_s) s"
}
Test-Step "via solver (planner) solves all collisions" {
    $r = Call "vc_via_solver" @{ component = "R1"; all = $true; clearance_mm = 10 }
    Assert ($r.collision_free_now -and $r.solved -eq $r.colliding_motions) "solved $($r.solved) of $($r.colliding_motions), free=$($r.collision_free_now)"
    "$($r.solved) motion(s), " + (($r.results | ForEach-Object { "$($_.via_points) via in $($_.planning_time_s) s" }) -join ", ")
}
Test-Step "via solver change is undoable" {
    $before = (Call "vc_robot_info" @{ component = "R1" }).routines[0].statements.Count
    Call "vc_undo" | Out-Null
    $after = (Call "vc_robot_info" @{ component = "R1" }).routines[0].statements.Count
    Call "vc_undo" @{ redo = $true } | Out-Null
    $redo = (Call "vc_robot_info" @{ component = "R1" }).routines[0].statements.Count
    Assert ($after -eq 3 -and $redo -eq $before) "statements: $before -> undo $after -> redo $redo"
    "statements $before -> $after -> $redo"
}
Test-Step "robot placement: current position reaches all targets" {
    $p = Call "vc_robot_placement" @{ component = "R1"; search_radius_mm = 200; step_mm = 200 }
    Assert ($p.current.reachable -eq $p.targets) "current reaches $($p.current.reachable) of $($p.targets)"
    "$($p.targets) targets, best margin $($p.best[0].joint_margin)"
}

# ================================================================ documentation
$group = "documentation"
Test-Step "drawing: view copies a 3D dimension, DWG export" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Add-Model $robotModel "R1"
    Py @'
import vcCore as vc, vcFeatures as vf
w = vc.getApplication().WorldManager.ActiveWorld
box = w.createComponent("Box1")
b = box.RootFeature.create(vf.vcFeatureType.BLOCK, "Block")
for k, v in (("Length", "200"), ("Width", "200"), ("Height", "200")): b.Properties[k].Value = v
box.rebuild()
m = vc.vcMatrix.new(); m.translateAbs(-800, 0, 0); box.PositionMatrix = m
'@ | Out-Null
    Call "vc_annotations" @{ action = "dimension"; name = "D_Box"; from_component = "R1"; from = @(0, 0, 0); to_component = "Box1"; to = @(200, 100, 0) } | Out-Null
    Call "vc_drawing" @{ action = "template"; template = "A3" } | Out-Null
    $v = Call "vc_drawing" @{ action = "view"; direction = "front"; scale = "1:10"; x = 200; y = 150 }
    $copied = $v.status.other_items | Where-Object { $_ -like "D_Box_drawing*" }
    $file = Join-Path $tmp "regression.dwg"
    if (Test-Path $file) { Remove-Item $file }
    Call "vc_drawing" @{ action = "export"; path = $file } | Out-Null
    Call "vc_drawing" @{ action = "context"; context = "configure" } | Out-Null
    Assert ($copied -and (Test-Path $file)) "dimension copied: $([bool]$copied), DWG: $(Test-Path $file)"
    "dimension on the sheet, DWG $([math]::Round((Get-Item $file).Length / 1KB)) kB"
}
Test-Step "camera animation off for a run, background video, empty the layout but keep views" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Call "vc_primitives" @{ component = "Box"; primitives = @(@{ type = "box"; name = "B"; size = @(500, 500, 500) }) } | Out-Null
    Call "vc_camera" @{ view = "top" } | Out-Null
    Call "vc_views" @{ action = "save"; name = "Top" } | Out-Null
    Call "vc_camera" @{ view = "front" } | Out-Null
    Call "vc_views" @{ action = "save"; name = "Front" } | Out-Null
    # the animator ends at Top; the run starts at Front, so a moving camera would end elsewhere
    Call "vc_views" @{ action = "animate"; steps = @(@{ view = "Front"; delay_s = 0.3 }, @{ view = "Top"; delay_s = 0.3 }) } | Out-Null
    $eye = "import vcCore as vc`nm = vc.getApplication().WorldManager.ActiveWorld.createView('__eye'); p = m.CameraMatrix.P; result = [round(p.X), round(p.Y), round(p.Z)]`nvc.getApplication().WorldManager.ActiveWorld.deleteView(m)"
    Call "vc_views" @{ action = "use"; name = "Front" } | Out-Null
    $e0 = Py $eye
    Call "vc_simulation_run" @{ reset = $true; duration_s = 2; camera_animation = $false } | Out-Null
    $e1 = Py $eye
    $enabled = (Call "vc_views").camera_animation_enabled
    Assert ("$e0" -eq "$e1" -and $enabled) "camera moved although camera_animation=false ($e0 -> $e1) or animator not restored ($enabled)"
    Call "vc_simulation_run" @{ reset = $true; duration_s = 2 } | Out-Null
    $e2 = Py $eye
    Assert ("$e2" -ne "$e0") "control run: the animator did not move the camera ($e0 -> $e2)"
    $video = Join-Path $tmp "bgvideo.avi"
    if (Test-Path $video) { Remove-Item $video }
    $bg = Call "vc_simulation_run" @{ reset = $true; duration_s = 2; background = $true; record_video = $video; video_width = 640; video_height = 360; video_fps = 15 }
    $st = $null
    for ($i = 0; $i -lt 30; $i++) { Start-Sleep -Seconds 1; $st = Call "vc_simulation_status"; if ($st.state -ne "running") { break } }
    Assert ($st.state -eq "finished" -and (Test-Path $video) -and (Get-Item $video).Length -gt 10000) "background video: $($st | ConvertTo-Json -Compress -Depth 5)"
    $d = Call "vc_delete_component" @{ all = $true }
    $views = (Call "vc_views").views
    Assert (@($views).Count -eq 2 -and (Call "vc_list_components").count -eq 0) "views after delete all: $(@($views).Count)"
    Call "vc_undo" | Out-Null
    Assert ((Call "vc_list_components").count -eq 1) "undo of delete all"
    "camera kept still, video $([math]::Round((Get-Item $video).Length / 1KB)) kB in background, views kept, undo ok"
}

# ================================================================ modeling
$group = "modeling"
Test-Step "servo timing, collision report with parts/ranges/ignore, script replace, part focus" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Py @'
import vcCore as vc, vcBehaviors as vb
w = app.WorldManager.ActiveWorld if 'app' in dir() else vc.getApplication().WorldManager.ActiveWorld
comp = w.createComponent("Servo1")
link = comp.createLink("L1")
link.JointType = 2
ctl = comp.createBehavior(vb.vcBehaviorType.SERVO_CONTROLLER, "Ctl")
link.Dof.Controller = ctl
for p in link.Dof.Properties:
    if p.Name == "MaxLimit": p.Value = "1000"
link.Dof.MaxSpeed = 500.0
wall = w.createComponent("Wall")
'@ | Out-Null
    Call "vc_feature" @{ component = "Servo1"; action = "create"; type = "block"; node = "L1"; name = "Blk"; properties = @{ Length = "100"; Width = "100"; Height = "100" } } | Out-Null
    Call "vc_feature" @{ component = "Wall"; action = "create"; type = "block"; name = "WB"; properties = @{ Length = "300"; Width = "300"; Height = "50" } } | Out-Null
    Call "vc_set_transform" @{ component = "Wall"; x = -100; y = -100; z = 400 } | Out-Null
    $script = "import vcCore as vc`nctl = vc.getComponent().findBehavior('Ctl')`nsim = vc.getSimulation()`nasync def OnRun():`n    ctl.setJointTarget(0, 800.0); ctl.setMotionTime(4.0)`n    t0 = sim.SimTime`n    await ctl.move()`n    print('MT1 %.2f' % (sim.SimTime - t0))`n    ctl.setMotionTime(4.0); ctl.setJointTarget(0, 0.0)`n    t0 = sim.SimTime`n    await ctl.move()`n    print('MT2 %.2f' % (sim.SimTime - t0))`n"
    Call "vc_component_script" @{ component = "Servo1"; action = "set"; script = $script } | Out-Null
    $dup = Call "vc_component_script" @{ component = "Servo1"; action = "replace"; old = "setMotionTime(4.0)"; new = "x" } -AllowError
    Assert $dup.isError "replace of a non-unique text must fail"
    Call "vc_component_script" @{ component = "Servo1"; action = "replace"; old = "print('MT2"; new = "print('MT2b" } | Out-Null
    $r = Call "vc_simulation_run" @{ duration_s = 10; reset = $true; detect_collisions = $true; collision_components = @("Servo1") }
    $msgs = $r.new_messages -join " "
    Assert ($msgs -match "MT1 4\.00" -and $msgs -match "MT2b") "servo timing / replaced script: $msgs"
    $c = @($r.collisions)
    Assert ($c.Count -eq 1 -and $c[0].pair -eq "Servo1 <-> Wall" -and @($c[0].time_ranges_s).Count -ge 2 -and "$($c[0].parts)" -match "L1/Blk <-> Wall/WB") "collisions: $($r.collisions | ConvertTo-Json -Compress)"
    $r2 = Call "vc_simulation_run" @{ duration_s = 10; reset = $true; detect_collisions = $true; collision_components = @("Servo1"); collision_ignore = @("Servo1/Blk <-> Wall") }
    Assert (@($r2.collisions).Count -eq 0 -and ($r2.notes -join " ") -match "collision_ignore") "ignore: $($r2 | ConvertTo-Json -Compress -Depth 5)"
    Call "vc_simulation" @{ action = "reset" } | Out-Null
    $cam = Call "vc_camera" @{ focus = @("Servo1/Blk"); elevation = 30 }
    Assert ("$cam" -match "box 100 x 100 x 100") "camera: $cam"
    "4.00 s motion time, ranges $($c[0].time_ranges_s -join ','), ignore ok, part focus ok"
}
Test-Step "script debugging: eval, watch, block and line edits, message filter" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Py "import vcCore as vc`nvc.getApplication().WorldManager.ActiveWorld.createComponent('Line_Control')" | Out-Null
    $script = "import vcCore as vc`nqueue = []`nstate = 'idle'`n# BEGIN loop`nasync def OnRun():`n    global state`n    n = 0`n    print('noise-xyz start')`n" +
              "    while True:`n        n += 1`n        queue.append(n)`n        state = 'busy' if n % 2 else 'idle'`n        await vc.delay(1.0)`n# END loop"
    Call "vc_component_script" @{ component = "Line_Control"; action = "set"; script = $script } | Out-Null
    $r = Call "vc_simulation_run" @{ reset = $true; until_s = 3.5; watch = @("Line_Control: len(queue)", @{ component = "Line_Control"; expr = "state"; label = "state" }); hide_messages = @("noise-xyz") }
    $w = @($r.watch)
    $last = @($w[0].samples)[-1]
    Assert ($w.Count -eq 2 -and $last[0] -eq 3 -and $last[1] -eq 4 -and @($w[1].samples).Count -ge 4) "watch: $($r.watch | ConvertTo-Json -Compress -Depth 6)"
    Assert ((($r.new_messages -join " ") -notmatch "noise-xyz") -and (($r.notes -join " ") -match "hidden")) "message filter: $($r.new_messages -join ' ') / $($r.notes -join ' ')"
    $e = Call "vc_script_eval" @{ component = "Line_Control"; expr = "len(queue)" }
    $vars = Call "vc_script_eval" @{ component = "Line_Control" }
    $info = Call "vc_get_info"
    Assert ($e.value -eq 4 -and $vars.variables.state -eq "idle" -and $info.simulation.elapsed_s -eq 3.5) "eval: $($e | ConvertTo-Json -Compress), vars $($vars | ConvertTo-Json -Compress), t=$($info.simulation.elapsed_s)"
    Call "vc_component_script" @{ component = "Line_Control"; action = "replace"; begin = "# BEGIN loop"; end = "# END loop"; new = "async def OnRun():`n    await vc.delay(0.5)`n    print('block replaced')" } | Out-Null
    Call "vc_component_script" @{ component = "Line_Control"; action = "replace"; from_line = 2; to_line = 2; new = "queue = [0]" } | Out-Null
    $bad = Call "vc_component_script" @{ component = "Line_Control"; action = "replace"; begin = "# NOPE"; end = "# END loop"; new = "x" } -AllowError
    $src = (Call "vc_component_script" @{ component = "Line_Control"; action = "get" }).script
    Assert ($bad.isError -and $src -match "queue = \[0\]" -and $src -match "block replaced" -and $src -match "# END loop" -and $src -notmatch "global state") "script now: $src"
    $r2 = Call "vc_simulation_run" @{ reset = $true; duration_s = 1 }
    Assert (($r2.new_messages -join " ") -match "block replaced") "replaced script did not run: $($r2.new_messages -join ' ')"
    "watch t=3 -> 4, eval 4 at t=3.5, block/line edits, noise hidden"
}
Test-Step "primitives with groups, bounds, materials replace, expression check" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    $p = Call "vc_primitives" @{ component = "Slicer"; position = @(2000, 0, 0); groups = @(@{ name = "Chute"; pose = @{ z = 900; ry = 15 } }); primitives = @(
        @{ type = "box"; name = "Frame"; size = @(800, 600, 850); color = "#808080" },
        @{ type = "box"; name = "ChuteFloor"; group = "Chute"; size = @(600, 300, 5); color = @(0.9, 0.9, 0.9) },
        @{ type = "cylinder"; name = "Roller"; group = "Chute"; radius = 25; height = 300; axis = "y"; pose = @(250, 0, 30) },
        @{ type = "sphere"; name = "Knob"; radius = 40; pose = @(0, 0, 850); color = @{ color = @(1, 0, 0); opacity = 0.5 } },
        @{ type = "box"; name = "Parked"; size = @(100, 100, 100); pose = @(0, 3000, 0); visible = $false },
        @{ type = "text"; name = "Label"; text = "SLICER"; size = 80; pose = @{ x = -380; y = -301; z = 600; rx = 90 } }) }
    Call "vc_primitives" @{ component = "Slicer"; replace = $true; primitives = @(@{ type = "box"; name = "Frame"; size = @(900, 600, 850); color = "#808080" }) } | Out-Null
    $b = (Call "vc_bounds" @{ items = @("Slicer", "Slicer/Frame", "Slicer/Roller", "Slicer/Label") }).boxes
    $frame = $b[1]; $roller = $b[2]; $label = $b[3]
    Assert ($frame.min[0] -eq 1550 -and $frame.max[0] -eq 2450 -and $frame.min[1] -eq -300 -and $frame.max[2] -eq 850) "frame box: $($frame | ConvertTo-Json -Compress)"
    Assert ([math]::Abs($roller.center[1]) -lt 1 -and [math]::Abs($roller.size[1] - 300) -lt 1 -and $roller.center[2] -gt 850) "roller box: $($roller | ConvertTo-Json -Compress)"
    Assert ($label.size[1] -lt 1 -and $label.min[2] -gt 550 -and $b[0].max[1] -lt 400) "label / visible-only component box: $($b | ConvertTo-Json -Compress -Depth 4)"
    $m = Call "vc_materials" @{ action = "replace"; from = "mcp_808080"; to = @(0.2, 0.4, 0.8) }
    Assert ($m.features -eq 1 -and $m.to -eq "mcp_3366cc") "materials replace: $($m | ConvertTo-Json -Compress)"
    $bad = Call "vc_feature" @{ component = "Slicer"; action = "create"; type = "block"; name = "Bad"; dims = @{ length = "if(1,2,3)" } } -AllowError
    Assert ($bad.isError -and "$($bad.value)" -match "\?") "if( must be refused with a hint: $($bad.value)"
    "6 primitives, frame/roller/label boxes ok, hidden part left out, material replaced, if( refused"
}
Test-Step "physics entity falls in the simulation" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Py @'
import vcCore as vc, vcFeatures as vf
w = vc.getApplication().WorldManager.ActiveWorld
box = w.createComponent("Box1")
b = box.RootFeature.create(vf.vcFeatureType.BLOCK, "Block")
for k, v in (("Length", "200"), ("Width", "200"), ("Height", "200")): b.Properties[k].Value = v
box.rebuild()
m = vc.vcMatrix.new(); m.translateAbs(0, 0, 1000); box.PositionMatrix = m
'@ | Out-Null
    Call "vc_physics" @{ action = "add"; component = "Box1"; type = "entity"; name = "Body" } | Out-Null
    Call "vc_simulation_run" @{ duration_s = 2; reset = $true; speed_factor = 1 } | Out-Null
    $z = ((Call "vc_list_components").components | Where-Object name -eq "Box1").z
    Assert ($z -lt 100) "box z = $z"
    "z 1000 -> $z"
}
Test-Step "parametric component: property, features, expression check, stretch" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Py "import vcCore as vc`nvc.getApplication().WorldManager.ActiveWorld.createComponent('Cell')" | Out-Null
    Call "vc_feature" @{ component = "Cell"; action = "create"; type = "block"; name = "Rail"; dims = @{ length = 1200; width = 40; height = 40 } } | Out-Null
    Call "vc_feature" @{ component = "Cell"; action = "create"; type = "block"; name = "Logo"; dims = @{ length = 138; width = 10; height = 138 }; pose = @{ x = 531; z = 100 } } | Out-Null
    $dup = Call "vc_feature" @{ component = "Cell"; action = "create"; type = "block"; name = "Rail" }
    $bad = Call "vc_feature" @{ component = "Cell"; action = "set"; feature = "Logo"; properties = @{ Length = "TX(100)" } } -AllowError
    Call "vc_feature" @{ component = "Cell"; action = "delete"; feature = $dup.created } | Out-Null
    $p = Call "vc_parametrize" @{ component = "Cell"; property = "Laenge"; default = 1200; fixed_half = 100; band = 50; min = 700; max = 2000; step = 100 }
    Call "vc_set_property" @{ component = "Cell"; property = "Laenge"; value = 1500 } | Out-Null
    $len = Py "import vcCore as vc`nb = vc.getApplication().WorldManager.ActiveWorld.findComponent('Cell').BoundingBox`nprint(round(2 * b.HalfDiagonal.X))"
    Assert ($dup.created -ne "Rail" -and $bad.isError -and $p.cut -ge 1 -and [int]"$len".Trim() -eq 1500) "dup $($dup.created), TX refused $($bad.isError), cut $($p.cut), length $len"
    "unique names, TX( refused, stretched to $("$len".Trim()) mm"
}
Test-Step "link with joint, servo and moved feature" {
    Call "vc_feature" @{ component = "Cell"; action = "create"; type = "block"; name = "Panel"; dims = @{ length = 400; width = 20; height = 600 } } | Out-Null
    $l = Call "vc_link" @{ component = "Cell"; name = "Door"; type = "rotational"; axis = "Z"; offset = "Tx(Laenge/2)"; min = 0; max = 110; move_features = @("Panel") }
    Assert ($l.controller -and $l.joint.MaxLimit -eq "110" -and $l.moved_features[0] -eq "Panel") ("link: " + ($l | ConvertTo-Json -Compress -Depth 4))
    "joint 0..110 deg, servo $($l.controller)"
}
Test-Step "physics: scatter, settings, snapshot/compare, recorder" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Py "import vcCore as vc, vcFeatures as vf`nw = vc.getApplication().WorldManager.ActiveWorld`nc = w.createComponent('Part'); b = c.RootFeature.create(vf.vcFeatureType.BLOCK, 'B')`nfor k, v in (('Length', '60'), ('Width', '40'), ('Height', '20')): b.Properties[k].Value = v`nc.rebuild(); c.PositionMatrix = mat(0, 0, 2000)" | Out-Null
    Call "vc_physics" @{ action = "add"; component = "Part"; type = "entity"; name = "Body" } | Out-Null
    $sc = Call "vc_scatter" @{ template = "Part"; volume = @{ min = @(-400, -250, 300); max = @(400, 250, 900) }; count = 10; property_ranges = @{ "Body.Restitution" = @(0, 0.1) } }
    $set = Call "vc_physics_settings" @{ filter = "Part_" }
    Call "vc_physics_stats" @{ action = "snapshot"; filter = "Part_" } | Out-Null
    Call "vc_recorder" @{ action = "start"; components = @("Part_001"); interval_s = 0.05 } | Out-Null
    Call "vc_simulation_run" @{ duration_s = 2; reset = $true; speed_factor = 2 } | Out-Null
    $cmp = Call "vc_physics_stats" @{ action = "compare"; filter = "Part_" }
    $rec = Call "vc_recorder" @{ action = "stop"; max_rows = 2 }
    Assert ($sc.created -eq 10 -and $set.entities -eq 10 -and $cmp.movement_mm.median -gt 100 -and $rec.samples -ge 30) "created $($sc.created), entities $($set.entities), median $($cmp.movement_mm.median), samples $($rec.samples)"
    "10 bodies fell (median $($cmp.movement_mm.median) mm), $($rec.samples) samples in simulation time"
}
Test-Step "transaction: failed Python code restores the component" {
    $r = Call "vc_run_python" @{ code = "import vcCore as vc`nc = vc.getApplication().WorldManager.ActiveWorld.findComponent('Part')`nc.Name = 'Broken'`nraise RuntimeError('half done')"; transaction_components = @("Part") } -AllowError
    $names = (Call "vc_list_components").components | ForEach-Object name
    Assert ($r.isError -and $names -contains "Part" -and $names -notcontains "Broken") "names: $($names -join ', ')"
    "Part restored, no 'Broken' left"
}

# ================================================================ process
$group = "process"
Test-Step "assembly pattern, type and step" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Call "vc_create_product_type" @{ name = "PartA"; flow_group = "Default" } | Out-Null
    Call "vc_create_product_type" @{ name = "PartB"; flow_group = "Default" } | Out-Null
    $p = Call "vc_assembly" @{ action = "create_pattern"; name = "TwoParts"; slots = @(@{ product_type = "PartA"; position = @(0, 0, 50) }, @{ product_type = "PartB"; position = @(100, 0, 50) }) }
    Call "vc_assembly" @{ action = "create_type"; name = "Kit"; flow_group = "Default" } | Out-Null
    $s = Call "vc_assembly" @{ action = "add_step"; assembly = "Kit"; name = "Lid"; position = @(0, 0, 120); pattern = "TwoParts" }
    Assert ($p.pattern.slots.Count -eq 2 -and $s.root.steps[0].name -eq "Lid" -and $s.root.steps[0].position.z -eq 120) "pattern or step wrong"
    "pattern with 2 slots, step Lid at z=120"
}
Test-Step "product filter on Transport In" {
    Add-Model $processModel "Station1"
    $f = Call "vc_product_filter" @{ component = "Station1"; index = 1; filter = @{ type = "combination"; parts = @(@{ type = "product_type"; product_types = @("PartA") }, @{ type = "property"; property = "Product.Weight"; operator = ">"; value = 2; operation = "or" }) } }
    Assert ($f.filter.parts.Count -eq 2 -and $f.filter.parts[0].product_types[0] -eq "PartA") ("filter: " + ($f.filter | ConvertTo-Json -Compress -Depth 5))
    "combination of product type and property"
}
Test-Step "transport controller with two human resources" {
    $c = Call "vc_pm_resources" @{ action = "create_controller"; model = $controllerModel; name = "Workers"; position = @(0, 2000, 0) }
    $r = Call "vc_pm_resources" @{ action = "add"; controller = "Workers"; resource = "human"; count = 2 }
    Assert ($r.added.Count -eq 2 -and $r.controller.interfaces.Resources.Count -eq 2) "added $($r.added.Count)"
    "Workers: " + ($r.controller.interfaces.Resources -join ", ")
}
Test-Step "human pose: hand box from mesh points, path check over an edge, pose restored" {
    Add-Model (Join-Path $models "Visual Components\Resources\Human (Otto).vcmx") "PoseHuman"
    Call "vc_set_transform" @{ component = "PoseHuman"; x = 5000; y = 5000; rz = 90 } | Out-Null
    $p = Call "vc_human_pose" @{ component = "PoseHuman"; pose = @{ RArm = 90 }; report = @("right_hand") }
    $h = $p.parts.right_hand
    # arm raised forward: hand in front (+X) at shoulder height, right side (-Y), in the person's coordinates
    Assert ($h.center[0] -gt 450 -and $h.center[1] -lt -100 -and $h.center[2] -gt 1250 -and $h.size[0] -lt 300) "hand: $($h | ConvertTo-Json -Compress)"
    $c = Call "vc_human_pose" @{ component = "PoseHuman"; report = @("right_hand"); path_check = @{ poses = @(@{}, @{ RArm = 50; Spine = 30 }); steps = 10; obstacles = @(@{ name = "edge"; edge = @{ x = 400; z = 900 } }) } }
    Assert (-not $c.path_check.ok -and $c.path_check.violations[0].t -gt 0.3) "path check: $($c.path_check | ConvertTo-Json -Depth 4 -Compress)"
    $j = Py "result = round(world.findComponent('PoseHuman').findBehavior('ServoController').getJoint(11).CurrentValue, 3)"
    Assert ("$j" -match "result = 0") "pose not restored: $j"
    Call "vc_delete_component" @{ name = "PoseHuman" } | Out-Null
    "hand at x=$($h.center[0]) z=$($h.center[2]), first violation t=$($c.path_check.violations[0].t)"
}
Test-Step "human program: walk, pick, carry between the palms, release onto a table, work; timeline = run; reset restores" {
    Add-Model (Join-Path $models "Visual Components\Resources\Human (Otto).vcmx") "Walker"
    Call "vc_set_transform" @{ component = "Walker"; x = 9000; y = 0 } | Out-Null
    Call "vc_primitives" @{ component = "WalkBox"; position = @(12450, 0, 750); primitives = @(@{ type = "box"; name = "B"; size = @(300, 300, 250) }) } | Out-Null
    Call "vc_primitives" @{ component = "WalkTable"; position = @(12000, 3600, 0); primitives = @(@{ type = "box"; name = "T"; size = @(800, 600, 700) }) } | Out-Null
    $steps = @(@{ type = "walk"; to = @(12000, 0) }, @{ type = "pose"; pose = "pick" }, @{ type = "grasp"; part = "WalkBox" },
               @{ type = "pose"; pose = "carry"; time_s = 0.5 }, @{ type = "walk"; to = @(12000, 3000); via = @(,@(13000, 1500)); rz = 90 },
               @{ type = "pose"; pose = "place" }, @{ type = "release"; onto = "WalkTable"; at = @(12000, 3500, 700) },
               @{ type = "pose"; pose = "stand" }, @{ type = "work"; time_s = 4 })
    $plan = Call "vc_human" @{ component = "Walker"; action = "plan"; steps = $steps }
    Assert ($plan.motion_source -match "walk" -and @($plan.timeline).Count -eq 9) "plan: $($plan | ConvertTo-Json -Depth 4 -Compress)"
    $set = Call "vc_human" @{ component = "Walker"; steps = $steps }
    Assert ([math]::Abs($set.end_s - $plan.end_s) -lt 0.01) "set and plan differ"
    # carried: box centre between the wrists (in the middle of the second walk)
    Call "vc_simulation_run" @{ duration_s = 6; reset = $true } | Out-Null
    $mid = Py "vc.getSimulation().update()`nh = world.findComponent('Walker')`nb = world.findComponent('WalkBox')`nc = b.WorldPositionMatrix * b.BoundingBox.Center`nr = h.findNode('RWrist').WorldPositionMatrix.P`nl = h.findNode('LWrist').WorldPositionMatrix.P`nprint('D=%.0f' % ((c.X - (r.X + l.X) / 2) ** 2 + (c.Y - (r.Y + l.Y) / 2) ** 2 + (c.Z - (r.Z + l.Z) / 2) ** 2) ** 0.5)"
    Assert ("$mid" -match "D=(\d+)" -and [int]$Matches[1] -lt 150) "box not between the hands: $mid"
    $run = Call "vc_simulation_run" @{ duration_s = 12 }
    $fin = ($run.new_messages | Where-Object { $_ -match "program finished at t=([\d.]+)" } | Select-Object -First 1)
    Assert ($fin -and [math]::Abs([double]$Matches[1] - $plan.end_s) -lt 0.05) "finish $fin vs plan $($plan.end_s)"
    $end = Py "vc.getSimulation().update()`nh = world.findComponent('Walker').WorldPositionMatrix`nb = world.findComponent('WalkBox')`nm = b.WorldPositionMatrix`nprint('H=%.0f,%.0f,%.0f B=%.0f,%.0f,%.0f P=%s' % (h.P.X, h.P.Y, h.WPR.Z, m.P.X, m.P.Y, m.P.Z, b.Parent.Name))"
    Assert ("$end" -match "H=12000,3000,90 B=12000,3500,700 P=WalkTable") "end state: $end"
    Call "vc_simulation" @{ action = "reset" } | Out-Null
    $back = Py "b = world.findComponent('WalkBox')`nprint('X=%.0f P=%s' % (b.WorldPositionMatrix.P.X, b.Parent.Name))"
    Assert ("$back" -match "X=12450 P=") "reset: $back"
    Call "vc_human" @{ component = "Walker"; action = "delete" } | Out-Null
    foreach ($n in "Walker", "WalkBox", "WalkTable") { Call "vc_delete_component" @{ name = $n } | Out-Null }
    "plan = run ($($plan.end_s) s), box between the hands, ends on the table, reset restores"
}
Test-Step "navigation status without controller" {
    $n = Call "vc_navigation" @{ action = "status" }
    Assert ($n.controllers.Count -eq 0 -and $n.note) "unexpected controllers"
    "no controller, note given"
}

# ================================================================ flow (conveyor cell with robot, built in one vc_batch call)
$group = "flow"
$pnpModel = Join-Path $models "Visual Components\Transport Controllers\Pick And Place Transport Controller.vcmx"
$fromConveyorModel = Join-Path $models "Visual Components\Flow Components\From Conveyor Process.vcmx"
$sinkModel = Join-Path $models "Visual Components\Flow Components\Sink Process.vcmx"
$pedestalModel = Join-Path $models "Visual Components\Robot Pedestals\Simple Robot Pedestal.vcmx"
Test-Step "conveyor cell with robot in one vc_batch call" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    $calls = @(
        @{ tool = "vc_add_component"; arguments = @{ path = $feederModel; name = "Feeder" } },
        @{ tool = "vc_add_component"; arguments = @{ path = $conveyorModel; name = "Conveyor" } },
        @{ tool = "vc_connect"; arguments = @{ component_a = "Feeder"; component_b = "Conveyor" } },
        @{ tool = "vc_add_component"; arguments = @{ path = $fromConveyorModel; name = "PickStation" } },
        @{ tool = "vc_connect"; arguments = @{ component_a = "Conveyor"; component_b = "PickStation" } },
        @{ tool = "vc_add_component"; arguments = @{ path = $sinkModel; name = "Sink" } },
        @{ tool = "vc_set_transform"; arguments = @{ component = "Sink"; x = 2600; y = 900 } },
        @{ tool = "vc_add_component"; arguments = @{ path = $robotModel; name = "Robot" } },
        @{ tool = "vc_set_property"; arguments = @{ component = "Robot"; property = "Reach"; value = 1600 } },
        @{ tool = "vc_add_component"; arguments = @{ path = $pnpModel; name = "PnP" } },
        @{ tool = "vc_pm_resources"; arguments = @{ action = "robot_stand"; controller = "PnP"; robot = "Robot"; x = 1700; y = 900; rz = -90; pedestal_height = 300 } },
        @{ tool = "vc_process_flow"; arguments = @{ flow_group = "Flow Group #1"; steps = @("FromConveyor", "Sink") } },
        @{ tool = "vc_transport_link"; arguments = @{ action = "create"; from = "PickStation"; to = "Sink"; controller = "PnP" } },
        @{ tool = "vc_simulation_run"; arguments = @{ duration_s = 60; reset = $true } })
    $r = Call "vc_batch" @{ calls = $calls }
    Assert ($r.failed -eq 0) ("failed: " + (($r.results | Where-Object { -not $_.ok } | ForEach-Object { "$($_.tool): $($_.error)$($_.result)" }) -join "; "))
    $stand = $r.results[10].result
    Assert ($stand.upright -and $stand.home_pose.set -and -not $stand.warning) "robot not upright or not in home pose: $($stand.robot_pose | ConvertTo-Json -Compress)"
    $link = $r.results[12].result.created
    Assert (@($link).Count -eq 1 -and $link[0].flow_group -eq "Flow Group #1") "transport link in groups: $(($link | ForEach-Object flow_group) -join ',')"
    $sink = ($r.results[13].result.statistics | Where-Object component -eq "Sink").PartsExited
    Assert ($sink -ge 9) "Sink.PartsExited = $sink"
    "14 calls, Sink received $sink parts"
}
Test-Step "check reach and component size" {
    $c = Call "vc_check_reach" @{ component = "Robot"; targets = @("PickStation", "Sink") }
    Assert $c.all_reachable ("not reachable: " + (($c.targets | Where-Object { -not $_.grasp.reachable } | ForEach-Object target) -join ","))
    $far = Call "vc_check_reach" @{ component = "Robot"; targets = @("Feeder") }
    Assert (-not $far.all_reachable) "the feeder 1.9 m away should be out of reach"
    $size = (Call "vc_get_component" @{ name = "Conveyor" }).size_mm
    Assert ($size.x -gt 1000) "conveyor size_mm: $($size | ConvertTo-Json -Compress)"
    "stations reachable (grasp z=$($c.targets[0].grasp.z_mm)), feeder not, conveyor $($size.x) mm long"
}
Test-Step "layout check: healthy cell, stand sized to the robot" {
    $l = Call "vc_layout_check" @{ part_size_mm = @(300, 300, 200) }
    Assert ($l.ok) ("issues: " + (($l.issues | ForEach-Object message) -join " / "))
    $d = ((Call "vc_get_component" @{ name = "PnP" }).properties | Where-Object name -eq "PedestalDiameter").value
    Assert ($d -ge 700) "PedestalDiameter = $d"
    "no issues, stand diameter $d mm"
}
Test-Step "layout check finds overlap, tilt, floating, small stand" {
    Call "vc_set_property" @{ component = "PnP"; property = "PedestalDiameter"; value = 600 } | Out-Null
    Add-Model $conveyorModel "Tilted"
    Call "vc_set_transform" @{ component = "Tilted"; x = 0; y = -2500; rx = 8 } | Out-Null
    Add-Model $conveyorModel "Floating"
    Call "vc_set_transform" @{ component = "Floating"; x = 0; y = -4500; z = 400 } | Out-Null
    Add-Model $conveyorModel "Inside"
    Call "vc_set_transform" @{ component = "Inside"; x = 400; y = 200 } | Out-Null
    $l = Call "vc_layout_check"
    $rules = ($l.issues | ForEach-Object { "$($_.rule):$($_.components -join '+')" })
    $want = @("carrier_size:PnP+Robot", "upright:Tilted", "floor:Floating", "interpenetration:Conveyor+Inside")
    $missing = $want | Where-Object { $rules -notcontains $_ }
    Call "vc_set_property" @{ component = "PnP"; property = "PedestalDiameter"; value = 750 } | Out-Null
    foreach ($n in "Tilted", "Floating", "Inside") { Call "vc_delete_component" @{ name = $n } | Out-Null }
    Assert ($missing.Count -eq 0) ("missing: " + ($missing -join ", ") + "; found: " + ($rules -join ", "))
    "$($l.errors) errors, $($l.warnings) warnings, all four found"
}
Test-Step "flow diagnose: healthy cell has no issues" {
    $d = Call "vc_flow_diagnose"
    $errors = @($d.issues | Where-Object { $_.severity -ne "info" })
    Assert ($errors.Count -eq 0) ("issues: " + (($errors | ForEach-Object message) -join " / "))
    "no issues; " + (($d.processes_now | ForEach-Object { "$($_.component): $($_.current_statement)" }) -join ", ")
}
Test-Step "layout change after a run resets the simulation" {
    Call "vc_simulation_run" @{ duration_s = 60; reset = $true } | Out-Null
    $r = Call "vc_set_property" @{ component = "Conveyor"; property = "ConveyorSpeed"; value = 250 } -AllowError
    $note = ($r.content | Where-Object { $_.text -like "Note: the simulation was at*" })
    $t = (Call "vc_get_info").simulation.elapsed_s
    Assert ($note -and $t -eq 0) "note: $([bool]$note), simulation time $t"
    "reset from t=60 reported"
}
Test-Step "flow diagnose finds a missing link and a loose robot" {
    Call "vc_transport_link" @{ action = "delete"; from = "PickStation"; to = "Sink" } | Out-Null
    Call "vc_disconnect" @{ component = "PnP"; interface = "RobotPnP" } | Out-Null
    $d = Call "vc_flow_diagnose"
    $msgs = ($d.issues | ForEach-Object message) -join " / "
    Assert ($msgs -like "*No transport link from PickStation to Sink*" -and $msgs -like "*PnP*no robot*") "issues: $msgs"
    "both found with hints"
}
Test-Step "robot onto pedestal: connect picks the matching pair, no self collision" {
    Add-Model $pedestalModel "Pedestal"
    Add-Model $robotModel "R2"
    $c = Call "vc_connect" @{ component_a = "Pedestal"; component_b = "R2" }
    Assert ($c.interface_a -eq "Pedestal.RobotInterface" -and $c.interface_b -eq "R2.RobotPositioner") "connected $($c.interface_a) - $($c.interface_b)"
    Assert ($c.component_b_pose.z -ge 300) "robot not on top of the pedestal: z = $($c.component_b_pose.z)"
    Call "vc_set_transform" @{ component = "Pedestal"; x = 1000; y = -1800 } | Out-Null
    $r = Call "vc_simulation_run" @{ duration_s = 2; reset = $true; detect_collisions = $true; collision_components = @("R2") }
    Assert (@($r.collisions).Count -eq 0 -or -not $r.collisions) "collisions: $($r.collisions -join '; ')"
    "RobotInterface <-> RobotPositioner, robot on top (z=$($c.component_b_pose.z)), no collision with the pedestal"
}
Test-Step "layout check in a loaded layout reports only what was changed" {
    $example = Join-Path (Split-Path $models -Parent) "Layouts\Layout Templates\Closed Conveyor Loop.vcmx"
    Call "vc_load_layout" @{ path = $example } | Out-Null
    $conv = ((Call "vc_list_components").components | Where-Object { $_.name -like "*Conveyor*" } | Select-Object -First 1)
    Add-Model $robotModel "Intruder"
    Call "vc_set_transform" @{ component = "Intruder"; x = $conv.x; y = $conv.y; z = 0 } | Out-Null
    $l = Call "vc_layout_check"
    $foreign = @($l.issues | Where-Object { $_.components -notcontains "Intruder" })
    $mine = @($l.issues | Where-Object { $_.rule -eq "interpenetration" -and $_.components -contains "Intruder" })
    Assert ($l.scope -eq "session" -and $foreign.Count -eq 0 -and $mine.Count -ge 1) "scope $($l.scope), own issues $($mine.Count), others: $(($foreign | ForEach-Object message) -join ' / ')"
    "scope session, only Intruder reported: " + (($mine | ForEach-Object message) -join " / ")
}

# ================================================================ domains (one small cell per domain, built like a client would)
$group = "domains"
$vcm = Join-Path $models "Visual Components"
function Run-Cell($calls, $sink, [int]$minParts) {
    $all = @(@{ tool = "vc_new_layout"; arguments = @{ discard_changes = $true } }) + $calls +
           @(@{ tool = "vc_layout_check"; arguments = @{} }, @{ tool = "vc_simulation_run"; arguments = @{ duration_s = 300; reset = $true } },
             @{ tool = "vc_flow_diagnose"; arguments = @{} })
    $r = Call "vc_batch" @{ calls = $all }
    Assert ($r.failed -eq 0) ("failed: " + (($r.results | Where-Object { -not $_.ok } | ForEach-Object { "$($_.tool): $($_.error)" }) -join "; "))
    $n = $r.results.Count
    $check = $r.results[$n - 3].result
    $bad = @($check.issues | Where-Object { $_.severity -ne "info" })
    Assert ($bad.Count -eq 0) ("layout check: " + (($bad | ForEach-Object message) -join " / "))
    $parts = ($r.results[$n - 2].result.statistics | Where-Object component -eq $sink).PartsExited
    $diag = @($r.results[$n - 1].result.issues | Where-Object { $_.severity -eq "error" })
    Assert ($parts -ge $minParts -and $diag.Count -eq 0) "$sink received $parts (expected >= $minParts); diagnose: $(($diag | ForEach-Object message) -join ' / ')"
    return $parts
}
Test-Step "AGV: mobile robot between feeder, CNC mill and sink" {
    $p = Run-Cell @(
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Flow Components\Feeder Process.vcmx"; name = "Feeder"; x = 0; y = 0 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Machines\Process Machine - CNC Mill.vcmx"; name = "Mill"; x = 6000; y = 0 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Flow Components\Sink Process.vcmx"; name = "Sink"; x = 6000; y = 5000 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Transport Controllers\Mobile Robot Transport Controller.vcmx"; name = "Fleet"; x = 2000; y = 2500 } },
        @{ tool = "vc_pm_resources"; arguments = @{ action = "add"; controller = "Fleet"; resource = "$vcm\Mobile Robots\Mobile Robot Resource.vcmx" } },
        @{ tool = "vc_process_flow"; arguments = @{ flow_group = "Flow Group #1"; steps = @("Feeder", "Generic Small Mill", "Sink") } },
        @{ tool = "vc_transport_link"; arguments = @{ action = "create"; from = "Feeder"; to = "Mill"; controller = "Fleet" } },
        @{ tool = "vc_transport_link"; arguments = @{ action = "create"; from = "Mill"; to = "Sink"; controller = "Fleet" } },
        @{ tool = "vc_set_property"; arguments = @{ component = "Mill"; property = "ProcessTime"; value = 30 } }) "Sink" 2
    "Sink received $p parts in 300 s (mill 30 s per part)"
}
Test-Step "Worker: human carries parts to a manual workstation" {
    $p = Run-Cell @(
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Flow Components\Feeder Process.vcmx"; name = "Feeder"; x = 0; y = 0 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Manual Workstations\Manual Workstation.vcmx"; name = "Bench"; x = 4000; y = 0 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Flow Components\Sink Process.vcmx"; name = "Sink"; x = 4000; y = 3000 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Transport Controllers\Human Transport Controller.vcmx"; name = "Workers"; x = 1500; y = 2000 } },
        @{ tool = "vc_pm_resources"; arguments = @{ action = "add"; controller = "Workers"; resource = "human" } },
        @{ tool = "vc_process_flow"; arguments = @{ flow_group = "Flow Group #1"; steps = @("Feeder", "ManualProcess", "Sink") } },
        @{ tool = "vc_transport_link"; arguments = @{ action = "create"; from = "Feeder"; to = "Bench"; controller = "Workers" } },
        @{ tool = "vc_transport_link"; arguments = @{ action = "create"; from = "Bench"; to = "Sink"; controller = "Workers" } }) "Sink" 5
    "Sink received $p parts in 300 s"
}
Test-Step "Machine tending: robot in front of a CNC lathe loads and unloads it" {
    $p = Run-Cell @(
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Machines\Process Machine - CNC Lathe.vcmx"; name = "Lathe"; x = 0; y = 0 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Flow Components\Feeder Process.vcmx"; name = "Feeder"; x = -900; y = -1700 } },
        @{ tool = "vc_set_transform"; arguments = @{ component = "Feeder"; rz = 180 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Flow Components\Sink Process.vcmx"; name = "Sink"; x = 1100; y = -1700 } },
        @{ tool = "vc_set_transform"; arguments = @{ component = "Sink"; rz = 180 } },
        @{ tool = "vc_add_component"; arguments = @{ path = $robotModel; name = "Robot" } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Robot Tools\Gripper 2-Finger.vcmx"; name = "Gripper" } },
        @{ tool = "vc_connect"; arguments = @{ component_a = "Robot"; component_b = "Gripper" } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Transport Controllers\Pick And Place Transport Controller.vcmx"; name = "RobotCtrl" } },
        @{ tool = "vc_pm_resources"; arguments = @{ action = "robot_stand"; controller = "RobotCtrl"; robot = "Robot"; station = "Lathe"; pedestal_height = 500 } },
        @{ tool = "vc_process_flow"; arguments = @{ flow_group = "Flow Group #1"; steps = @("Feeder", "Generic Small Lathe", "Sink") } },
        @{ tool = "vc_transport_link"; arguments = @{ action = "create"; from = "Feeder"; to = "Lathe"; controller = "RobotCtrl" } },
        @{ tool = "vc_transport_link"; arguments = @{ action = "create"; from = "Lathe"; to = "Sink"; controller = "RobotCtrl" } }) "Sink" 8
    "Sink received $p parts in 300 s"
}
Test-Step "Palletizing: robot stacks boxes 3 x 2 x 2 onto Euro pallets" {
    # 12 boxes at a 4 s feeder interval (robot about 4.1 s per box): one pallet per ~49 s, the first after ~64 s -> 4 in 300 s
    $p = Run-Cell @(
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Feeders\Feeder.vcmx"; name = "BoxFeeder"; x = 0; y = 0 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Conveyors\Conveyor.vcmx"; name = "BoxConveyor" } },
        @{ tool = "vc_connect"; arguments = @{ component_a = "BoxFeeder"; component_b = "BoxConveyor" } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Flow Components\From Conveyor Process.vcmx"; name = "Pick" } },
        @{ tool = "vc_connect"; arguments = @{ component_a = "BoxConveyor"; component_b = "Pick" } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Feeders\Feeder.vcmx"; name = "PalletFeeder"; x = 0; y = -2200 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Conveyors\Conveyor.vcmx"; name = "PalletConveyor" } },
        @{ tool = "vc_connect"; arguments = @{ component_a = "PalletFeeder"; component_b = "PalletConveyor" } },
        @{ tool = "vc_set_property"; arguments = @{ component = "PalletFeeder"; property = "ConveyorHeight"; value = 300 } },
        @{ tool = "vc_set_property"; arguments = @{ component = "PalletFeeder"; property = "ConveyorWidth"; value = 1000 } },
        @{ tool = "vc_set_property"; arguments = @{ component = "PalletConveyor"; property = "ConveyorHeight"; value = 300 } },
        @{ tool = "vc_set_property"; arguments = @{ component = "PalletConveyor"; property = "ConveyorWidth"; value = 1000 } },
        @{ tool = "vc_set_property"; arguments = @{ component = "PalletConveyor"; property = "ShowBelts"; value = $false } },
        @{ tool = "vc_set_property"; arguments = @{ component = "PalletConveyor"; property = "ShowRollers"; value = $true } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Flow Components\Inline Process.vcmx"; name = "Stack" } },
        @{ tool = "vc_set_property"; arguments = @{ component = "Stack"; property = "ConveyorHeight"; value = 300 } },
        @{ tool = "vc_set_property"; arguments = @{ component = "Stack"; property = "ConveyorWidth"; value = 1000 } },
        @{ tool = "vc_set_property"; arguments = @{ component = "Stack"; property = "ShowBelts"; value = $false } },
        @{ tool = "vc_set_property"; arguments = @{ component = "Stack"; property = "ShowRollers"; value = $true } },
        @{ tool = "vc_connect"; arguments = @{ component_a = "PalletConveyor"; component_b = "Stack" } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Flow Components\Sink Process.vcmx"; name = "Sink"; x = 4200; y = -2200 } },
        @{ tool = "vc_create_product_type"; arguments = @{ name = "Box"; component_uri = "$vcm\Products and Containers\Box.vcmx" } },
        @{ tool = "vc_create_product_type"; arguments = @{ name = "Pallet"; component_uri = "$vcm\Products and Containers\Euro Pallet.vcmx" } },
        @{ tool = "vc_product_creator_mode"; arguments = @{ component = "BoxFeeder"; mode = "single"; product_type = "Box"; interval = 4 } },
        @{ tool = "vc_product_creator_mode"; arguments = @{ component = "PalletFeeder"; mode = "single"; product_type = "Pallet"; interval = 40 } },
        @{ tool = "vc_process_cleanup"; arguments = @{ apply = $true } },
        @{ tool = "vc_palletize"; arguments = @{ component = "Stack"; part_size_mm = @(300, 400, 300); pattern = @(3, 2, 2); gap_mm = 0; pallet_size_mm = @(1200, 800); infeed_height_mm = 700 } },
        @{ tool = "vc_add_component"; arguments = @{ path = $robotModel; name = "Robot" } },
        @{ tool = "vc_set_property"; arguments = @{ component = "Robot"; property = "Reach"; value = 2200 } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Robot Tools\Parametric Suction Cup Gripper.vcmx"; name = "Gripper" } },
        @{ tool = "vc_set_property"; arguments = @{ component = "Gripper"; property = "SuctionCups_X"; value = 3 } },
        @{ tool = "vc_set_property"; arguments = @{ component = "Gripper"; property = "SuctionCups_Y"; value = 4 } },
        @{ tool = "vc_connect"; arguments = @{ component_a = "Robot"; component_b = "Gripper" } },
        @{ tool = "vc_add_component"; arguments = @{ path = "$vcm\Transport Controllers\Pick And Place Transport Controller.vcmx"; name = "RobotCtrl" } },
        @{ tool = "vc_pm_resources"; arguments = @{ action = "robot_stand"; controller = "RobotCtrl"; robot = "Robot"; x = 2400; y = -1100; pedestal_height = 300 } },
        @{ tool = "vc_process_flow"; arguments = @{ flow_group = "Box"; steps = @("FromConveyor", "Inline Process") } },
        @{ tool = "vc_process_flow"; arguments = @{ flow_group = "Pallet"; steps = @("Inline Process", "Sink") } },
        @{ tool = "vc_transport_link"; arguments = @{ action = "create"; from = "Pick"; to = "Stack"; controller = "RobotCtrl"; flow_group = "Box" } },
        @{ tool = "vc_transport_link"; arguments = @{ action = "create"; from = "Stack"; to = "Sink"; controller = "interpolating"; flow_group = "Pallet" } }) "Sink" 4
    "Sink received $p loaded pallets (12 boxes each) in 300 s"
}
Test-Step "Palletizing: PTP transfer, transfer check, motion log, acceptance run, product balance" {
    $mo = Call "vc_props" @{ read = @{ "RobotCtrl" = @("LinkDefaults::ApproachMotion", "LinkDefaults::PickApproach", "Track::RobotJointsOnMove") } }
    Assert ($mo.properties.RobotCtrl."LinkDefaults::ApproachMotion".value -eq "PTP") "robot_stand did not set PTP: $($mo | ConvertTo-Json -Depth 6 -Compress)"
    $c = Call "vc_check_reach" @{ component = "Robot"; targets = @("Pick", "Stack") }
    Assert ($c.all_reachable -and @($c.transfers).Count -ge 1 -and $c.transfers_ok) "reach/transfer: $($c | ConvertTo-Json -Depth 6 -Compress)"
    $lin = Call "vc_check_reach" @{ component = "Robot"; targets = @("Pick", "Stack"); transfer_motion = "LIN" }
    Assert (@($lin.transfers).Count -ge 1 -and $lin.transfers[0].motion -eq "LIN") "LIN transfer not sampled: $($lin.transfers | ConvertTo-Json -Depth 5 -Compress)"
    $log = Call "vc_robot_motion_log" @{ robots = @("Robot"); duration_s = 40; reset = $true }
    $r0 = @($log.motion_log)[0]
    Assert ($r0 -and @($r0.axes).Count -eq 6 -and @($r0.segments).Count -ge 2) "motion log: $(($log | ConvertTo-Json -Depth 4 -Compress).Substring(0, 400))"
    $acc = Call "vc_simulation_run" @{ duration_s = 120; reset = $true; detect_collisions = $true; collision_components = @("Robot") }
    Assert ($acc.PSObject.Properties.Name -contains "acceptance_passed" -and $acc.PSObject.Properties.Name -contains "joint_limits_exceeded") "acceptance fields missing: $(($acc | ConvertTo-Json -Depth 3 -Compress).Substring(0, 400))"
    $d = Call "vc_flow_diagnose" @{}
    Assert ($d.PSObject.Properties.Name -contains "product_balance") "product balance missing: $(($d | ConvertTo-Json -Depth 3 -Compress).Substring(0, 400))"
    "PTP, transfer ok, $(@($r0.segments).Count) segments logged, acceptance_passed=$($acc.acceptance_passed)"
}

Test-Step "Palletizing: pattern positions, already connected, throughput, warm-up counts, waiting status" {
    $c = Call "vc_check_reach" @{ component = "Robot"; targets = @("Pick", "Stack") }
    $st = $c.targets | Where-Object target -eq "Stack"
    Assert ($st.pattern.positions -eq 12 -and $st.pattern.reachable -eq 12) "pattern: $($st.pattern | ConvertTo-Json -Depth 4 -Compress)"
    $again = Call "vc_connect" @{ component_a = "BoxFeeder"; component_b = "BoxConveyor" }
    Assert ($again.already_connected) "second vc_connect: $($again | ConvertTo-Json -Compress)"
    $t = Call "vc_throughput" @{ duration_s = 400; after_s = 100; components = @("Stack", "Sink") }
    $stack = $t.throughput.components | Where-Object component -eq "Stack"
    # the pallet leaves with its 12 boxes attached: 13 products, one departure, about 49 s apart
    Assert ($stack.departures -ge 2 -and $stack.products_per_departure -eq 13 -and $stack.cycle_time_s.mean -gt 30) "throughput: $($t.throughput | ConvertTo-Json -Depth 5 -Compress)"
    $w = Call "vc_simulation_run" @{ duration_s = 200; reset = $true; warmup_s = 100 }
    Assert ($w.after_warmup -and @($w.after_warmup.counts).Count -ge 1) "after_warmup: $(($w | ConvertTo-Json -Depth 3 -Compress).Substring(0, 300))"
    Call "vc_simulation_run" @{ duration_s = 30; reset = $true; background = $true } | Out-Null
    $s = Call "vc_simulation_status" @{ wait_s = 100 }
    Assert ($s.state -ne "running" -and $s.waited_s -gt 0) "status after wait_s: $($s.state), waited $($s.waited_s)"
    "12 pattern positions, already connected, $([math]::Round($stack.cycle_time_s.mean, 1)) s per pallet, status waited $($s.waited_s) s"
}
Test-Step "Palletizing: J1 measured, reach estimate plausible, label_outward accepted (count, 1 mm / 1 deg, nothing stuck)" {
    $c = Call "vc_check_reach" @{ component = "Robot"; targets = @("Pick", "Stack") }
    Assert ($c.j1_convention.source -match "^measured") "J1 convention: $($c.j1_convention | ConvertTo-Json -Compress)"
    $st = $c.targets | Where-Object target -eq "Stack"
    Assert ($st.pattern.frame_source) "frame_source missing: $($st.pattern | ConvertTo-Json -Depth 3 -Compress)"
    # the IK estimate (flange down, nine heights) against the Reach property the generic robot is built with
    $est = Py "import builtins`nL = builtins._vcmcp_lib`nr = L['_reach_estimate'](L['_comp']('Robot'), False)`nprint('REACH=%s|%s' % (r[0], r[2]))"
    Assert ("$est" -match "REACH=([\d.]+)\|ik_estimate") "reach estimate: $est"
    $reach = [double]$Matches[1]
    Assert ($reach -ge 0.75 * 2200 -and $reach -le 1.15 * 2200) "IK estimate $reach mm vs Reach 2200 mm"
    # labels outward: one TransportIn per position; the loaded pallet stays on the station (no link to the sink)
    Call "vc_transport_link" @{ action = "delete"; from = "Stack"; to = "Sink"; flow_group = "Pallet" } | Out-Null
    $p = Call "vc_palletize" @{ component = "Stack"; part_size_mm = @(300, 400, 300); pattern = @(2, 2, 2); gap_mm = 0; pallet_size_mm = @(1200, 800); orient = "label_outward" }
    Assert ($p.variant -eq "transport_in_per_position" -and -not $p.failed_properties) "palletize: $($p | ConvertTo-Json -Depth 4 -Compress)"
    Call "vc_simulation_run" @{ duration_s = 240; reset = $true } | Out-Null
    $v = Call "vc_palletize" @{ component = "Stack"; verify = $true }
    Assert ($v.accepted -and $v.positions -eq 8) "verify: $($v | ConvertTo-Json -Depth 5 -Compress)"
    "J1 $($c.j1_convention.positive) (zero $($c.j1_convention.zero_deg)), IK reach $([math]::Round($reach)) mm, $($v.full_pallets) full pallet(s), max $(@($v.pallets | ForEach-Object { $_.max_offset_mm }) -join '/') mm"
}
Test-Step "Palletize label_outward: one TransportIn per position into turned frames" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Call "vc_add_component" @{ path = "$vcm\Flow Components\Inline Process.vcmx"; name = "Pal" } | Out-Null
    $r = Call "vc_palletize" @{ component = "Pal"; part_size_mm = @(400, 400, 300); pattern = @(2, 2, 1); orient = "label_outward" }
    $ins = @($r.statements | Where-Object { $_.type -eq "TransportIn" })
    Assert (@($r.rotations_deg).Count -eq 4 -and $ins.Count -eq 5 -and -not $r.failed_properties) "palletize: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $again = Call "vc_palletize" @{ component = "Pal"; part_size_mm = @(400, 400, 300); pattern = @(2, 2, 1) }
    $ins2 = @($again.statements | Where-Object { $_.type -eq "TransportIn" })
    Assert ($ins2.Count -eq 1 -and @($again.statements | Where-Object { $_.type -eq "TransportPatternIn" }).Count -eq 1) "back to the pattern: $($again.statements | ConvertTo-Json -Depth 3 -Compress)"
    "rotations $($r.rotations_deg -join ','), back to the pattern"
}
Test-Step "Wrapper in line: name, ports, outfeed away from the centre, process source, reach correction, stand height" {
    Call "vc_new_layout" @{ discard_changes = $true } | Out-Null
    Call "vc_add_component" @{ path = $conveyorModel; name = "In" } | Out-Null
    # the model loads attached child components (plastic wrap): the name goes to the wrapper itself
    $w = Call "vc_add_component" @{ path = "$vcm\Conveyors\Stretch Wrapper Conveyor.vcmx"; name = "Wrapper"; x = 3000 }
    Assert (@($w.loaded | Where-Object name -eq "Wrapper").Count -eq 1) "name: $($w.loaded | ConvertTo-Json -Compress)"
    Call "vc_props" @{ write = @{ Wrapper = [ordered]@{ Ports = 2; EqualPortSpazing = $true; TurnTableDiagonal = 1600 } } } | Out-Null
    $i = Call "vc_list_interfaces" @{ component = "Wrapper" }
    $p1 = ($i.interfaces | Where-Object name -eq "ioPort1").sections[0].world
    Assert ([math]::Abs($p1.x - 3800) -lt 1 -and [math]::Abs($p1.y) -lt 1) "ioPort1 world: $($p1 | ConvertTo-Json -Compress)"
    Call "vc_connect" @{ component_a = "In"; component_b = "Wrapper"; interface_a = "OutInterface"; interface_b = "ioPort0" } | Out-Null
    Call "vc_add_component" @{ path = $conveyorModel; name = "Out"; y = 3000 } | Out-Null
    $o = Call "vc_connect" @{ component_a = "Wrapper"; component_b = "Out"; interface_a = "ioPort1"; flow = "a_to_b" }
    $wx = (Call "vc_list_interfaces" @{ component = "Wrapper" }).origin_world.x
    Assert ($o.interface_b -eq "Out.InInterface" -and [math]::Abs($o.component_b_pose.rz) -lt 1 -and $o.component_b_pose.x -gt $wx + 700 -and -not $o.error) "outfeed: $($o | ConvertTo-Json -Compress)"
    Call "vc_add_component" @{ path = $processModel; name = "Proc"; y = 3000 } | Out-Null
    $pc = Call "vc_connect" @{ component_a = "Out"; component_b = "Proc" }
    Assert ($pc.process_source -match "From Container") "process source: $($pc | ConvertTo-Json -Compress)"
    $d = Call "vc_disconnect" @{ component_a = "Out"; other = "Proc" }
    Assert (@($d.disconnected).Count -ge 1) "disconnect: $($d | ConvertTo-Json -Compress)"
    $err = $null; try { Call "vc_disconnect" @{ name = "Out" } | Out-Null } catch { $err = "$_" }
    Assert ($err -match "component") "disconnect error names the parameters: $err"
    Call "vc_connect" @{ component_a = "Out"; component_b = "Proc" } | Out-Null
    # robot too far away: correction, then stand height from the stations
    Call "vc_add_component" @{ path = $robotModel; name = "Robot" } | Out-Null
    Call "vc_set_property" @{ component = "Robot"; property = "Reach"; value = 1600 } | Out-Null
    Call "vc_add_component" @{ path = "$vcm\Transport Controllers\Pick And Place Transport Controller.vcmx"; name = "PnP" } | Out-Null
    $px = (Call "vc_list_interfaces" @{ component = "Proc" }).origin_world.x
    Call "vc_pm_resources" @{ action = "robot_stand"; controller = "PnP"; robot = "Robot"; x = $px; y = -1900; rz = 90; pedestal_height = 600 } | Out-Null
    $c = Call "vc_check_reach" @{ component = "Robot"; targets = @("Proc", "Out") }
    Assert (-not $c.all_reachable -and $c.correction.found -and $c.correction.move_toward_targets_mm -gt 0) "correction: $($c.correction | ConvertTo-Json -Compress)"
    $nb = $c.correction.new_base_world
    $s = Call "vc_pm_resources" @{ action = "robot_stand"; controller = "PnP"; robot = "Robot"; x = $nb.x; y = $nb.y; rz = 90; stations = @("Proc", "Out"); part_height_mm = 200 }
    Assert ($s.pedestal_height_from_stations.height_mm -ne $null) "stand height: $($s.pedestal_height_from_stations | ConvertTo-Json -Compress)"
    $c2 = Call "vc_check_reach" @{ component = "Robot"; targets = @("Proc", "Out") }
    Assert $c2.all_reachable "after stand height: $($c2.targets | ForEach-Object { "$($_.target) $($_.grasp.reachable)/$($_.approach.reachable)" })"
    "outfeed rz=$($o.component_b_pose.rz) x=$($o.component_b_pose.x), correction $($c.correction.move_toward_targets_mm) mm, stand $($s.pedestal_height_from_stations.height_mm) mm"
}

# ---------------------------------------------------------------- report

if (-not $KeepLayout) { try { Call "vc_new_layout" @{ discard_changes = $true } | Out-Null } catch { } }
$failed = @($results | Where-Object { -not $_.Ok })
$resultsDir = Join-Path $PSScriptRoot "results"
New-Item -ItemType Directory -Force $resultsDir | Out-Null
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$report = Join-Path $resultsDir "regression-$stamp.md"
$lines = @("# Regression test $((Get-Date).ToString('yyyy-MM-dd HH:mm'))", "",
           "Plugin version: $((Get-Content (Join-Path $root 'VERSION') -Raw).Trim()), duration $([math]::Round(((Get-Date) - $started).TotalSeconds)) s, " +
           "$($results.Count - $failed.Count) of $($results.Count) checks passed.", "",
           "| Result | Group | Check | s | Detail |", "|---|---|---|---|---|")
foreach ($r in $results) {
    $lines += "| $(if ($r.Ok) { 'OK' } else { '**FAIL**' }) | $($r.Group) | $($r.Name) | $($r.Seconds) | $(($r.Detail -replace '\|', '/') -replace '\s+', ' ') |"
}
[IO.File]::WriteAllText($report, ($lines -join "`n") + "`n", (New-Object Text.UTF8Encoding($false)))
Write-Host ""
Write-Host ("{0} of {1} checks passed. Report: {2}" -f ($results.Count - $failed.Count), $results.Count, $report)
if ($failed.Count -gt 0) { exit 1 }
