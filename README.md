# MCP by Inasoft - MCP server for Visual Components

A plugin that makes a running instance of Visual Components controllable through the Model Context Protocol (MCP),
for example from Claude Code or Claude Desktop.

## Structure

| Part | File | Purpose |
|---|---|---|
| Plugin | `UX.VcMcp.dll` | Loaded by VC at startup. Contains the MCP server, the ribbon tab and the settings panel. |
| Bridge | `VcMcpBridge.exe` | Only for clients that start MCP servers as a program over stdio (Claude Desktop). Forwards to the HTTP server in the plugin. |

Both files are in the VC program folder. Settings: `%APPDATA%\VcMcp\settings.json`.

## Building

```powershell
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" McpForVisualComponents.sln /p:Configuration=Release /p:Platform=x64
```

The build copies the files into the VC folder. **Visual Components must be closed while building**, otherwise the DLL is locked.

- Different VC folder: `/p:VcDir="C:\...\Visual Components Professional 5.x\"` (with a trailing backslash)
- Build only, do not copy: `/p:DeployToVc=false`

## Installing on other computers

`installer\build-installer.ps1` builds a setup (`installer\output\MCP_for_Visual_Components_by_Inasoft_Setup_<version>.exe`, Inno Setup) that detects all
Visual Components installations, lets the user choose the targets, installs .NET Framework 4.8 if missing and registers an
uninstaller. Details, silent installation and manual installation: `INSTALL.md`.

## Using it in Visual Components

The plugin adds its own ribbon tab **MCP**:

- **Status**: shows with a coloured icon whether the interface is open or closed, and which client is connected.
  A click opens the panel on the Settings tab (interface) or the Log tab (client).
  A client counts as connected until it signs off or has not called anything for 10 minutes (`McpHandler.ClientIdleTimeout`):
  the connection consists of individual HTTP requests, and in between there is no way to tell whether the client is still running.
- **Server**: Start / Stop.
- **Windows**: Settings, Connect, Log. Each button opens the **MCP Server** panel on the right next to "Properties" on that tab:
  - **Settings**: **IP address / Port / Path**: where the server can be reached. `127.0.0.1` = this computer only, `0.0.0.0` = all interfaces.
    **Token**: optional locally. As soon as the server is reachable on the network, the token is always required.
  - **Connect**: the ready-made details for Claude Code and Claude Desktop, each with a Copy button.
  - **Log**: the most recent calls.
  - **Apply** (saves the settings) and **Cancel** (discards unsaved input) are on every tab and both close the panel.
    If the input is invalid, Apply switches to the Settings tab, shows the error and keeps the panel open.

The button order within a group is set with `UXSiteSetup.EntryIndex` (`McpPlugin.AddCommand`); without it Visual Components
inserts every new button at the front, so the buttons would appear in reverse order.

The user interface follows the language of Visual Components: German with a German interface, otherwise English. The texts are in `Loc.cs`.
A language change at runtime (`ILocalizationService.LanguageChanged`) updates the ribbon buttons, the panel title and the panel
content (`{l:Loc Key}` in XAML is a binding). The captions of the ribbon tab and of the groups cannot be changed after registration;
they follow after a restart.
The ribbon icons are in `src\VcMcp.Plugin\Icons\Mcp` (SVG, like VC's own icons); the build copies them to `Icons\Mcp` in the VC folder.
The status icon is the logo of the Model Context Protocol (source: Simple Icons).

## Connecting

Claude Code:

```
claude mcp add --transport http visual-components http://127.0.0.1:8765/mcp
```

Claude Desktop (`claude_desktop_config.json`):

```json
{
  "mcpServers": {
    "visual-components": {
      "command": "C:\\Program Files\\Visual Components\\Visual Components Professional 5.1\\VcMcpBridge.exe",
      "args": ["http://127.0.0.1:8765/mcp"]
    }
  }
}
```

With a token: for Claude Code append `--header "Authorization: Bearer <token>"`, for Claude Desktop pass the token as the second argument.

With `mcp-remote` instead of the bridge use `http://127.0.0.1:8765/mcp`. The server also listens on `::1`, so `localhost`
works too (Node.js may resolve it to IPv6 first). Start Visual Components before Claude Desktop: if Claude Desktop started
first and shows the server as failed, it does not reconnect by itself - restart Claude Desktop once VC is running.

## Tools

| Area | Tools |
|---|---|
| Overview | `vc_get_info`, `vc_get_messages`, `vc_recipes`, `vc_batch` (several tool calls in one round trip) |
| Python | `vc_run_python` (any code inside VC; `vc`/`app`/`world` predefined, hints for known API mistakes from `known_pitfalls.json`), `vc_python_api` (look up the API) |
| eCatalog | `vc_catalog_search` |
| Layout | `vc_load_layout`, `vc_save_layout`, `vc_new_layout`, `vc_export` (reports formats the licence lacks), `vc_export_animation` (animated GLB/glTF for Blender: nodes, visibility, dynamic parts, variants, camera, lights; check and preview), `vc_import_cad`, `vc_sublayout`, `vc_bom` |
| Components | `vc_list_components`, `vc_get_component`, `vc_add_component`, `vc_delete_component`, `vc_set_property`, `vc_props` (read/write many properties of many components in one call, references by name; refuses values that are not step values; reports connections a write dropped), `vc_relpose` (pose of B relative to A: nodes, frames, robot flange/tool; at_time_s = exactly at a simulation time), `vc_set_transform`, `vc_move_group` (several components by one delta; attached children not moved twice), `vc_clone`, `vc_attach`, `vc_measure`, `vc_save_component` |
| Connecting | `vc_list_interfaces` (port frames in world coordinates), `vc_connect` (conveyor direction reported and corrected at input/output ports, `flow` docks the other end; at wrapper/turntable ports the section that runs away from the centre, overlaps reported as error; a process at a conveyor end gets TransportIn "From Container"; already connected pairs reported), `vc_disconnect` (`other` limits it to one partner), `vc_connect_signals` |
| Simulation | `vc_simulation` (start/pause/reset), `vc_simulation_run` (run for time X with progress; collision report per component pair with the parts in contact, all time ranges, ignore list for wanted contacts and hidden geometry left out; stop on collision, joint limit report (an acceptance run with detect_collisions switches the joint limit test on and reports violations as errors), cause of a run that stopped by itself, watch of script variables over time, video (AVI/MP4, size and frame rate, also in the background), PDF, camera animation on/off, known Output noise hidden), `vc_simulation_settings` (also time mode and joint limit tests), `vc_simulation_status` (background runs; `wait_s` waits for the end), `vc_statistics` (also as CSV), `vc_throughput` (cycle time between departures per component, products leaving together such as a loaded pallet count once, parts per hour, warm-up ignored), `vc_statistics_dashboard` (charts and their data), `vc_parameter_study` (runs per variant of property values, compared in one table) |
| Robots | `vc_robot_info`, `vc_robot_motion_log` (joints during a run: min/max per axis, limit violations, LIN/PTP per segment), `vc_robot_set_joints`, `vc_robot_move_to`, `vc_robot_teach`, `vc_robot_edit_program`, `vc_robot_frames`, `vc_robot_connect_io`, `vc_robot_signal_actions` (grasp/release/mount tool/trace), `vc_robot_program` (export/import/copy), `vc_robot_exchange`, `vc_via_solver` (collision-free via paths: own joint-space planner, or VC's via solver), `vc_path_check` (collision check of a program without simulation, follows calls and blocks), `vc_cycle_time` (cycle time without simulation), `vc_robot_placement` (robot position from which all targets are reachable), `vc_collision_detector` (includes attached gripper/parts by default) |
| Motion Controller | `vc_motion_program`, `vc_motion_program_transfer` (programs of the new Program Executor, e.g. planar movers) |
| Process Modeling | `vc_process_overview`, `vc_create_product_type`, `vc_process_edit`, `vc_process_flow`, `vc_transport_link`, `vc_product_creator`, `vc_product_creator_mode` (single/batch/distribution/table), `vc_navigation` (Beta: navigation mesh, obstacles, agents of AMRs and humans), `vc_assembly` (assembly product types, steps, patterns), `vc_product_filter` (product filters of statements), `vc_pm_resources` (transport controllers and their human/mobile robot resources), `vc_flow_diagnose` (why a flow does not run: configuration issues with fix hints, what each process waits for), `vc_process_cleanup` (unused product types and flow groups), `vc_human_pose` (human joint poses, hand/head boxes from mesh points, path check over edges), `vc_human` (motion program for a human without Process Modeling: walk, turn, poses, grasp/carry/release a part, work; the model's own animation keyframes, smoothed with splines and easing) |
| Modeling | `vc_component_script` (Python 3 component logic; edits by unique text, line numbers or begin/end markers), `vc_script_eval` (look into a paused script: expressions with its globals), `vc_primitives` (many boxes/cylinders/spheres/cones/texts with poses, groups and colours in one call), `vc_feature` (also type=mesh: own triangle geometry with materials, save_reload for stable geometry), `vc_geometry` (triangle statistics, simplify, merge points, collapse), `vc_materials` (also from a colour, replace everywhere), `vc_physics` (physics entity, joint, cable, path, container) |
| Documentation | `vc_drawing` (2D drawing: template, views, dimensions copied from the 3D layout, BOM, DWG/DXF export), `vc_annotations` (3D labels and dimensions), `vc_views` (saved camera views, camera animator), `vc_layers` |
| Connectivity | `vc_connectivity` (only with the add-on enabled; a failed connect returns the Output messages of the attempt) |
| User interface | `vc_screenshot`, `vc_camera` (also close-ups of nodes/features and target point with distance; fitting counts only visible geometry), `vc_bounds` (world boxes of components, nodes and features; without items all components), `vc_selection`, `vc_undo`, `vc_list_commands`, `vc_execute_command` |

Where things are:

- `VcTools.cs`, `VcTools.Extended.cs`, `VcTools.More.cs`: tools in C#. Add new tools in `Create()`, `AddExtendedTools()` or `AddMoreTools()`.
- `VcTools.Features.cs`: registrations of the newer Python-based tools (robots, motion controller, documentation, modeling).
- `VcTools.Drawing.cs`: 2D drawings. `VcTools.ViaSolver.cs`: via solver (own planner `plan_via_path` and `path_check` in `vcmcp_lib.py`; VC's API entry point or command as alternatives). `VcTools.Physics.cs`: physics behaviours through VC's own create commands.
- `UndoHelper.cs`: undo recording for the changing tools (see "Undo" below); `ProgramUndo` records robot program changes.
- `ToolGroups.cs`: groups of tools that can be switched off in the panel. `VcTools.Study.cs`: parameter studies.
- `tests\regression.ps1`: regression test against a running VC (discards the open layout); report in `tests\results`.
- `tests\test_lib_offline.py`: unit tests of the pure helpers of `vcmcp_lib.py` (joint limit expressions, allowed values,
  mesh input) without VC: `python tests\test_lib_offline.py`.
- `VcConnectivity.cs`: access to the Connectivity add-on, deliberately separate so the plugin also loads without the add-on.
- `Python/vcmcp_lib.py`: tools that run through the VC Python API (connecting, robots, processes, statistics).
  One function there plus one `LibTool(...)` line in `VcTools.Extended.cs` makes a new tool.
  To develop without rebuilding: `tools\lib-call.ps1 <function> '<json>'` runs the source file directly in VC.
- `Recipes.md`: tested Python examples that Claude reads through `vc_recipes`. Only add what has been tested.
- `McpPlugin.cs`: ribbon tab and server start/stop. `McpPanelView.xaml`: the panel. `Loc.cs`: user-interface texts (English and German).

## Behaviour worth knowing

- **Read-only mode** (panel, Settings): all tools that change something are rejected, including `vc_run_python`.
- **Log** (panel, Log tab): the last 300 calls with duration and errors; a running simulation run can be cancelled there.
- **Timeout**: if a call runs longer than allowed (default 120 s, changeable per call with `timeout_s`), the plugin tries
  to end it: a Python script gets a `KeyboardInterrupt`, and if the VC operation that currently reports progress through
  `IApplication.ProgressContext` says it can be cancelled (`CanCancel`, e.g. some long loads or imports), it is cancelled with
  `IProgressContext.Cancel()`, called from the server thread as VC's own progress dialog does it. The client cancelling a
  call (`notifications/cancelled`) has the same effect. Anything else that blocks the VC user interface cannot be stopped:
  the interrupt only takes effect when the script is back in Python code, and a VC call that does not report cancellable
  progress runs to its end; the call then returns "result unknown". Stopping the simulation from another thread would not
  help: `vc_simulation_run` does not block (it waits on the server thread and can always be cancelled), and a Python script
  cannot wait for simulation time anyway.
- **Progress**: if the client sends a progress token (`_meta.progressToken`) and accepts `text/event-stream`, a tool call is
  answered as an event stream: `notifications/progress` while the tool runs, then the result as the last event. `vc_simulation_run`
  reports the simulation time reached about once per second (also shown in the VC status bar); every other tool reports
  "still running" every 2 s. Without a progress token the response stays plain JSON. The bridge passes every event on as its own line.
- **Undo**: these tools put one entry per call into VC's undo list (Ctrl+Z or `vc_undo`): `vc_set_property`, `vc_set_transform`,
  `vc_add_component`, `vc_delete_component`, `vc_clone`, `vc_attach`, `vc_connect`, `vc_disconnect`, `vc_import_cad`,
  `vc_load_layout` with `merge=true`, `vc_simulation_settings`, and robot program changes by `vc_robot_teach`, `vc_robot_edit_program`, `vc_robot_program` (import/copy) and `vc_via_solver` (snapshot of the program before and after, restored by undo/redo). The API records nothing by itself; `UndoHelper.cs` builds the
  changes with VC's own classes (`UndoScope`, `PropertyChange`, `MethodChange<T>`, `ComponentDeleteChange` with a component memento,
  `SimInterfaceConnectionChange`). `vc_clone`, `vc_attach`, `vc_connect` and `vc_disconnect` run in Python; for them the plugin
  compares the layout before and after the call (new components, parent node and position of the named components, interface
  connections) and records the difference.
  **Not undoable**: `vc_run_python` and all other tools that change things through Python (other robot settings, Process
  Modeling, signal wiring, sublayouts, collision detectors, product types, robot frames and I/O), `vc_load_layout` without merge,
  `vc_new_layout`, `vc_connectivity`, simulation start/reset, and `vc_execute_command` (depends on the command). Save before larger changes.
- **Starting the simulation**: `ISimulationService.RunSimulation()` is not used (in testing it set the run time to 0).
  The simulation is started with `ISimulation.Run(time)`; the initial state is saved first, otherwise a reset moves all
  components to the origin.
- **Reset at time 0**: is not executed. It would restore the most recently saved initial state and so undo
  layout changes made since the last run. Only change the layout while the simulation is reset.
- **Bridge without VC**: `VcMcpBridge.exe` also starts when VC is not running, then reports no tools and notifies the
  client as soon as VC is reachable. Claude Desktop therefore does not need a restart when VC starts later.
  While Claude Desktop is running, the EXE is locked; the build then skips copying the bridge.
- **Not implemented**: the modeling wizards (Conveyor, End Effector, Machine ...): in VC they are interactive commands that wait
  for picks and input in the user interface. (Physics behaviours are not interactive; `vc_physics` creates them.)
- **Drawing dimensions**: VC does not measure drawing views. It copies the dimensions of the 3D layout (attached to components
  at both ends, made with `vc_annotations` action=dimension) onto a view, automatically when the view is created; a dimension
  perpendicular to the view plane is left out. So dimension the 3D layout first, then create the views.
- **Via solver**: `vc_via_solver` plans by default with its own planner: RRT-Connect in the robot's joint space, each connection
  sampled in 1° joint steps against the active collision detectors (optional clearance via the detector tolerance), then
  shortcut and smoothing. A joint motion of a VC robot is synchronous, so its joint-space path is a straight line; linear motions
  are sampled with VC's `vcMotionInterpolator` (`statement.writeToTarget`), which is also how the result is verified and how
  `vc_path_check` checks whole programs. One check (set joints + test) takes about 0.3 ms. Tested: obstacle on the joint arc
  (2 via points, 0.7 s), wall with 20 mm clearance (2 via points, 1.9 s, simulation free of collisions), linear goal with the
  obstacle on its straight line (3 via points, 6.9 s). `mode=vc` uses VC's solver instead: its API entry point
  (`ViaSolverApiActionItem`) checks only a straight line to the goal, so it is used for linear goals and the 'Solve via path'
  command for joint motions; both check the licence themselves. Not covered by the planner's checks: blending zones and
  motions inside blocks or called routines (`vc_simulation_run` with `detect_collisions` covers the real run).
- **Navigation (Beta)**: VC keeps the navigation behaviour on the world; each Navigation Controller owns one unit named after it.
  The mesh is built with the controller's 'Generate Mesh' button (`vc_navigation` action=generate); agents exist while the
  simulation runs. VC's navigation API is Beta and may change.
- **Not tested without hardware**: `vc_connectivity` browse_server, add_pair and lock need a running OPC UA server.
- **Credentials**: `vc_connectivity` does not accept user names, passwords or key files; they are entered in VC itself.
- **Message boxes**: `vc_via_solver` closes VC's message boxes during the command and returns their text. Other commands run with
  `vc_execute_command` can still open dialogs that wait for the user.
- **Automatic reset before layout changes**: VC's reset restores the state saved at the start of a run, so a change made while
  the simulation has run (t > 0) would be lost at the next reset (in a test a robot connection disappeared this way). Every tool
  that changes the layout therefore resets a simulation that has run first and says so in its result. Not affected: simulation
  control, camera, screenshots, views, `vc_run_python`, `vc_execute_command`, saving and loading, drawings.
- **vc_connect without interface names** connects only if there is one candidate pair, one clear material flow pair (output to
  input) or one pair whose names share a word (Pedestal.RobotInterface <-> Robot.RobotPositioner); otherwise it returns the
  candidates. Interfaces on all nodes of a component count.
- **Collision checks** ignore what a component stands on (pedestal, controller it is plugged into) and what is attached to it.
- **Model choice**: vc_catalog_search lists Visual Components' own library first and marks generic and parametric models as
  adjustable (Generic Articulated Robot: Reach; Generic Cobot: link lengths; Parametric Suction Cup Gripper: cups). The recipe and
  the server instructions tell clients to prefer them, to choose components that fit in size (`size_mm` in vc_get_component),
  to check reach with vc_check_reach and to run collision detection only as the final check. The regression test uses the
  Generic Articulated Robot with its Reach parameter.
- **Self-check vc_layout_check**: general plausibility principles (nothing inside something else, upright and supported,
  stands larger than the robot base, sizes that fit, sensible parameters, clearance). By default it checks only components
  changed through MCP in this session, so loaded layouts are not criticised. Exceptions for floor markings, modular parts,
  parts resting on or placed in others, signs and hanging robots were calibrated on Visual Components' example layouts.
- **Robot proportions and home pose**: below Reach 1400 mm the Generic Articulated Robot looks folded (joint bodies keep their
  size). vc_check_reach and robot_stand warn about it; the rule is to place the robot farther away (50-65 % of its reach)
  instead. robot_stand puts a 6-axis robot into its standard pose (J3=90, tool pointing down); other robots (e.g. 4-axis
  palletizers) get a pose inside their coupled joint limits, AutoHoming off and one RobotJointsOnMove value per joint.
- **Robot transfers and the acceptance run**: the Pick And Place Transport Controller drives the whole transfer with its
  ApproachMotion. robot_stand and vc_transport_link set PTP and at least 300 mm approach height; LIN between stations more
  than 90 deg apart is warned about (also by vc_layout_check). vc_check_reach checks every place position of a palletizing
  pattern (frame_source names the frame the pattern starts from, pattern_frame sets it), measures J1's zero direction and
  sense on the model (J1 turned 5 deg and set back: KUKA turns clockwise, ABB counterclockwise), names targets outside J1's
  range with the turn of the robot that fixes it, evaluates coupled joint limits such as
  `max(J2-65,-20)` and samples the transfer with the controller's motion type. Other unreachable targets come with a
  tested `correction` (raise the stand by X mm, move Y mm toward the station; search over height and distance with VC's IK),
  and `robot_stand stations=[...] part_height_mm=...` derives the stand height from the stations. vc_simulation_run with detect_collisions is
  the acceptance run: it switches VC's joint limit value test on and reports violations as errors (`acceptance_passed`).
- **Process Modeling knowledge** lives in the server: the tested conveyor cell recipe in `vc_recipes`, a pointer to it in the
  server instructions, `vc_flow_diagnose`, and transport links that go into the flow group whose flow uses them.
- **Domains**: tested cells for AGV, worker, machine tending (robot in front of the machine door: robot_stand station=...,
  retracted home pose, AutoHoming) and palletizing (`vc_palletize`, low roller pallet line, labels outward per position) in the recipe and the regression test.
  `vc_palletize verify=true` checks after a run that every pallet holds its parts at the expected poses (1 mm, 1 deg) and
  that no part is stuck on the station; robots without a Reach property get an `ik_estimate` (flange down, nine heights).
- **Script scheduler and reset**: changing a component script while the simulation is paused used to break VC's scheduler
  ("Invalid use of schedule"); the server resets first and removes orphaned script modules on every reset and run start.
  `vc_run_python` warns about layout changes at t > 0 (`reset=true` resets first) and can run as a component-level
  transaction (`transaction_components`).
- **Long runs**: a blocking `vc_simulation_run` waits at most 110 s (MCP clients give up after about 140 s) and pauses;
  `background=true` lets the run continue in VC, `vc_simulation_status` reports progress and the result.
- **Modeling and physics toolkit**: vc_feature, vc_colliders, vc_property, vc_link, vc_mesh, vc_parametrize, vc_physics_settings,
  vc_physics_stats, vc_recorder (poses in simulation time), vc_scatter. The physics time step is exposed to Python from VC 5.2 on.
- **Tool groups**: in the panel (Settings, Tool groups) robots, Process Modeling, modeling, documentation, analysis and
  connectivity can be switched off; their tools are then not offered to the client (less context per conversation) and calls
  are rejected with a hint. Layout, components, simulation, camera and Python are always on.
- **Regression test**: `tests\regression.ps1` (VC running, the open layout is discarded) builds test layouts from the
  eCatalog and checks over 40 functions with fixed expectations in the groups core, simulation, robots, documentation,
  modeling, process, flow and domains (e.g. 20 s with feeder interval 5 s = 4 parts, a palletizing cell with 5 pallets in
  300 s); run it after every change and after a VC update. It found a real crash: an interpolator kept from a previous call
  belonged to a deleted robot.
- **Second VC instance**: if the port is in use, the plugin takes the next free one (up to +9) and reports it in the Output panel.
  Claude is set to a fixed port and therefore reaches the instance that was started first. `vc_get_info` returns under `instance`
  the process id, process start time, port in use and the open layout, so a client can tell instances apart. The panel shows the
  address with the port in use (status line, Settings and Connect tabs).
- **Collision check** in `vc_simulation_run`: temporary collision detectors (layout items that are not saved and are removed
  afterwards) report every contact through their `CollisionDetected` event while the simulation runs, with the simulation time
  of the first contact; a check about every 0.1 s real time remains as a fallback. VC's collision detection
  (`IApplication.IsCollisionDetectionActivated`) is switched on for the run if it is off, which also activates the layout's own
  detectors for that time. How finely VC itself tests during the simulation is not documented; at a very high `speed_factor`
  a very short contact may still fall between two of VC's tests. `stop_on_collision` stops the run at the first collision.

## Testing without Claude

```powershell
.\tools\mcp-call.ps1 -List
.\tools\mcp-call.ps1 vc_get_info
.\tools\mcp-call.ps1 vc_run_python '{"code":"print(1+1)"}'
```

## Security

`vc_run_python` executes arbitrary code with the rights of Visual Components. Anyone who can reach the server
(and knows the token, if one is set) therefore has full access to the computer. The connection is unencrypted (HTTP):
acceptable within your own network, over the internet only through a VPN. Requests from web pages (Origin header) are rejected.

## Official setups

Official setups are published only under [GitHub Releases](https://github.com/inasoft-gmbh/mcp-for-visual-components-by-inasoft/releases) and are signed by Inasoft Systems GmbH (Authenticode, with
time stamp). Check the signature before you install: right-click the file > Properties > Digital Signatures, or in
PowerShell `Get-AuthenticodeSignature <file>`. Each release also has a `.sha256` file with the checksum.

Builds from other sources, and builds you make yourself from the source code, are not signed by Inasoft and are not
supported by Inasoft. Visual Components loads unsigned builds too, so you are free to build and run your own version.
## Showing it in videos, posts or talks

You are welcome to show MCP by Inasoft in videos, posts, talks and trainings. We would be glad if you mention it as
"MCP by Inasoft" with a link to https://www.inasoft.ch - it helps us to keep developing it for free. Thank you!

## License

Copyright (C) 2026 Inasoft Systems GmbH, Switzerland - https://www.inasoft.ch

MCP by Inasoft is free software: you can redistribute it and/or modify it under the terms of the GNU Affero General
Public License, version 3 only (AGPL-3.0-only), with the additional permission and additional terms in
`LICENSE-ADDITIONAL-TERMS.md` (linking with Visual Components, author attribution, marking of modified versions, no
trademark rights, logo files). The full licence text is in `LICENSE`.

This program is distributed WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
PARTICULAR PURPOSE. See the GNU Affero General Public License for more details.

A commercial licence (integration into closed-source software, white label) is available: see `COMMERCIAL-LICENSE.md`.
Contributions: see `CONTRIBUTING.md`.

MCP by Inasoft is not a product of Visual Components and is not affiliated with or endorsed by Visual Components.
Visual Components is a trademark of its owner.