// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace VcMcp
{
    /// <summary>
    /// Tools added after the gap analysis of the Visual Components 5.1 help: robot signal actions, program
    /// export/import/copy, exchanging robots and further features. They are implemented in Python\vcmcp_lib.py.
    /// </summary>
    public static partial class VcTools
    {
        private static void AddFeatureTools(List<McpTool> tools)
        {
            // ---------------------------------------------------------------- Robots

            tools.Add(LibTool("vc_robot_signal_actions", "robot_signal_actions", false,
                "Signal actions of a robot (Actions Configuration): which digital output grasps or releases a part, mounts or " +
                "unmounts a tool, draws a trace or records a swept volume. This is the standard way to pick and place parts: " +
                "a set_output statement in the robot program switches the port (e.g. Grasp on port 1 with value true picks the part " +
                "in the detection volume of the tool frame, Release on port 1 with value false drops it). " +
                "Actions: list (optionally one port), set (create or change an action: type, port, tool, detection_volume, ...), " +
                "delete (port, optionally type), reset (default configuration of the robot), clear (remove all), " +
                "settings (robot-wide options such as ReleaseToWorld, MultiGrasp, ShowDetectionVolume).",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("action", "string", "list (default) | set | delete | reset | clear | settings", false,
                        "list", "set", "delete", "reset", "clear", "settings"),
                    Prop("type", "string", "Action type for set/delete", false,
                        "grasp", "release", "trace_on", "trace_off", "mount_tool", "unmount_tool", "swept_volume_on", "swept_volume_off"),
                    Prop("port", "integer", "Number of the digital output"),
                    Prop("value", "boolean", "Signal value that triggers the action (default: true for grasp/on/mount, false for release/off/unmount)"),
                    Prop("tool", "string", "Tool frame whose detection volume is used: name (e.g. 'TOOL_DATA[1]') or 1-based number"),
                    Prop("detection_volume", "array", "Size of the detection box [x, y, z] in mm"),
                    Prop("interface", "string", "mount_tool/unmount_tool: interface of the robot to mount on (default 'Tool')"),
                    Prop("gravity_direction", "number", "release/unmount_tool: setting GravityDirection"),
                    Prop("material", "string", "trace_on/swept_volume_on: material name"),
                    Prop("properties", "object", "Further properties of the action by name"),
                    Prop("settings", "object", "settings: robot-wide options, e.g. {\"ReleaseToWorld\": true}; component lists by name, " +
                         "e.g. {\"ExcludeGrasping\": [\"Conveyor #2\"], \"ExcludeReleasingTo\": []}"))));

            tools.Add(LibTool("vc_robot_program", "robot_program", false,
                "Exports, imports or copies the program of a robot (all routines and statements including positions, nested " +
                "If/While blocks, tool/base references and routine calls). export: writes a JSON file (path) or returns the program; " +
                "import: reads it into a robot (replace=false appends); copy: from one robot to another. " +
                "Joint motions keep their joint values when both robots have the same number of joints, otherwise the stored pose is used; " +
                "linear motions use the pose in their base frame.",
                Schema(
                    Prop("action", "string", "export | import | copy", true, "export", "import", "copy"),
                    Prop("component", "string", "export/import: name of the robot"),
                    Prop("path", "string", "export: target file (.json); import: source file. Without path, export returns the program"),
                    Prop("program", "object", "import: program as returned by export (instead of path)"),
                    Prop("from", "string", "copy: source robot"),
                    Prop("to", "string", "copy: target robot"),
                    Prop("replace", "boolean", "import/copy: true (default) replaces the target program, false appends"))));

            tools.Add(LibTool("vc_robot_exchange", "robot_exchange", false,
                "Exchanges two robots that are both in the layout (like 'Exchange Robots' in VC): swaps their positions, their programs " +
                "and the tools plugged onto their flange. To replace a robot with another model, load the new model first with " +
                "vc_add_component, then exchange and delete the old one. Signal connections and signal actions stay with each robot; " +
                "check reachability afterwards with vc_simulation_run.",
                Schema(
                    Prop("robot_a", "string", "First robot", true),
                    Prop("robot_b", "string", "Second robot", true),
                    Prop("programs", "boolean", "Swap the programs (default true)"),
                    Prop("tools", "boolean", "Move the mounted tools along (default true)"))));

            tools.Add(LibTool("vc_motion_program", "motion_program", false,
                "Programs of components driven by the new Motion Controller (Program Executor), e.g. planar movers (B&R ACOPOS 6D, " +
                "Beckhoff XPlanar) and robots on the new motion stack. Classic robots use the vc_robot_* tools instead. " +
                "Actions: info (drivers, programs, routines, statements), set_drivers (move the drivers immediately), create_program, " +
                "delete_program, auto_start (program started with the simulation), teach (motion statement at the current or given driver " +
                "positions: motion joint|ptp|linear), add (other statement: delay, set_output, wait_input, comment, call_routine, if, while, " +
                "halt, set_property ... with properties, expressions as text, e.g. {\"Delay\": \"0.5\"}), delete (index), clear, " +
                "save (program to a .vcprg file).",
                Schema(
                    Prop("component", "string", "Name of the component", true),
                    Prop("action", "string", "info (default) | set_drivers | create_program | delete_program | auto_start | teach | add | delete | clear | save",
                        false, "info", "set_drivers", "create_program", "delete_program", "auto_start", "teach", "add", "delete", "clear", "save"),
                    Prop("program", "string", "Program name (default: the auto-start program)"),
                    Prop("routine", "string", "Routine name (default: the main routine)"),
                    Prop("drivers", "array", "Driver values in mm or degrees (set_drivers, teach)"),
                    Prop("motion", "string", "teach: joint, ptp or linear", false, "joint", "ptp", "linear"),
                    Prop("statement", "string", "add: statement type"),
                    Prop("properties", "object", "add: properties of the statement"),
                    Prop("velocity_percent", "number", "teach: maximum velocity in percent"),
                    Prop("index", "integer", "Position in the routine (add/teach/delete)"),
                    Prop("auto_start", "boolean", "create_program: start this program with the simulation"),
                    Prop("path", "string", "save: target file (.vcprg)"))));

            tools.Add(LibTool("vc_motion_program_transfer", "motion_program_transfer", false,
                "Loads a Motion Controller program from a .vcprg file (path) into a component, or copies a program from another " +
                "component (from, optionally program). VC renames the program if the name is taken.",
                Schema(
                    Prop("component", "string", "Target component", true),
                    Prop("path", "string", "Program file (.vcprg) to load"),
                    Prop("from", "string", "Source component to copy from"),
                    Prop("program", "string", "Program of the source component (default: its auto-start program)"),
                    Prop("auto_start", "boolean", "Make the loaded or copied program the auto-start program"))));

            // ---------------------------------------------------------------- Process Modeling

            tools.Add(LibTool("vc_product_creator_mode", "product_creator_mode", false,
                "Feed mode of a Process Modeling feeder with its complete configuration. Without mode: read. " +
                "single: product_type, interval, limit. batch: batches [{product_type, count, interval}], batch_interval, looping. " +
                "distribution: entries [{product_type, probability}], interval, limit. table: rows [{time, product_type}] or file " +
                "(Excel file with creation times). Intervals may be distributions such as 'normal(10, 2)'.",
                Schema(
                    Prop("component", "string", "Name of the feeder", true),
                    Prop("mode", "string", "single | batch | distribution | table", false, "single", "batch", "distribution", "table"),
                    Prop("product_type", "string", "single: product type"),
                    Prop("interval", null, "single/distribution: seconds between products (number or distribution expression)"),
                    Prop("limit", "integer", "single/distribution: maximum number of products"),
                    Prop("batches", "array", "batch: list of {product_type, count, interval}"),
                    Prop("batch_interval", "number", "batch: seconds between batches"),
                    Prop("looping", "boolean", "batch: repeat the batch sequence"),
                    Prop("entries", "array", "distribution: list of {product_type, probability}"),
                    Prop("rows", "array", "table: list of {time, product_type}"),
                    Prop("file", "string", "table: Excel file with the rows"))));

            // ---------------------------------------------------------------- Documentation and presentation

            tools.Add(LibTool("vc_views", "views", false,
                "Saved camera views of the layout (stored with the layout): list, save (stores the current camera under a name, optionally " +
                "with shading smooth/flat/wireframe and edges), use (moves the camera to a view, optionally animated over time_s), delete, " +
                "animate (camera animator: the camera moves through the given views while the simulation runs; record it with " +
                "vc_simulation_run record_video), animation_off / animation_on (keep the animator but stop or resume it; for a single run " +
                "use vc_simulation_run camera_animation=false). Combine with vc_camera and vc_screenshot for documentation.",
                Schema(
                    Prop("action", "string", "list (default) | save | use | delete | animate | animation_off | animation_on", false,
                        "list", "save", "use", "delete", "animate", "animation_off", "animation_on"),
                    Prop("steps", "array", "animate: list of {view, delay_s, smooth}"),
                    Prop("name", "string", "Name of the view"),
                    Prop("shading", "string", "save: render shading, e.g. smooth, flat, wireframe"),
                    Prop("edges", "boolean", "save: show edges"),
                    Prop("time_s", "number", "use: duration of the camera move in seconds"))));

            tools.Add(LibTool("vc_layers", "layers", false,
                "Display layers of VC (robot positions, tool/base frames, frames, dimensions, annotations, robot traces, colliders ...): " +
                "lists which are visible, and switches them, e.g. set: {\"RobotPositions\": true, \"Dimensions\": false} or " +
                "{\"Annotations\": {\"visible\": true, \"selectable\": false}}. Useful before screenshots.",
                Schema(Prop("set", "object", "Layer name -> true/false (visibility) or {visible, selectable, snappable, collision}"))));

            tools.Add(LibTool("vc_materials", "materials", false,
                "Materials: list (optionally filtered by name), create (name, color/rgb as [r,g,b] 0..1 or 0..255 or '#rrggbb', opacity 0..1; " +
                "without name the material is named after the colour; texture image file), set (change an existing material), " +
                "assign (material to a component or to one of its nodes), replace (from -> to on all nodes and features of all or the " +
                "given components; to may be a colour).",
                Schema(
                    Prop("action", "string", "list (default) | create | set | assign | replace", false, "list", "create", "set", "assign", "replace"),
                    Prop("filter", "string", "list: part of the material name"),
                    Prop("name", "string", "create/set: material name"),
                    Prop("color", null, "create/set: [r, g, b] or '#rrggbb' (alias rgb)"),
                    Prop("opacity", "number", "create/set: 0 (transparent) .. 1 (opaque) (alias alpha)"),
                    Prop("texture", "string", "create/set: image file used as texture"),
                    Prop("material", "string", "assign: material name"),
                    Prop("component", "string", "assign: component"),
                    Prop("node", "string", "assign: node (link) of the component, default the whole component"),
                    Prop("from", "string", "replace: material to replace"),
                    Prop("to", null, "replace: new material (name, [r,g,b], '#rrggbb' or {color, opacity})"),
                    Prop("components", "array", "replace: only these components (default all)"))));

            tools.Add(LibTool("vc_annotations", "annotations", false,
                "3D annotations (text label with a leader line) and dimensions in the layout. annotate: text at a point (at [x,y,z] in mm; " +
                "relative to component if given, which then carries the label along), label_at: where the text box is. " +
                "dimension: distance between a point of from_component and a point of to_component (from/to relative to them), label_at. " +
                "list, delete (name).",
                Schema(
                    Prop("action", "string", "list (default) | annotate | dimension | delete", false, "list", "annotate", "dimension", "delete"),
                    Prop("name", "string", "Name of the item"),
                    Prop("text", "string", "annotate: text"),
                    Prop("component", "string", "annotate: component the label is attached to"),
                    Prop("at", "array", "annotate: anchor point [x, y, z] in mm"),
                    Prop("label_at", "array", "annotate/dimension: position of the text [x, y, z] in world coordinates"),
                    Prop("from_component", "string", "dimension: component of the first point"),
                    Prop("to_component", "string", "dimension: component of the second point"),
                    Prop("from", "array", "dimension: first point relative to from_component"),
                    Prop("to", "array", "dimension: second point relative to to_component"),
                    Prop("height", "number", "Text height in mm"))));

            tools.Add(LibTool("vc_component_script", "component_script", false,
                "Python 3 script behaviours of a component (component logic that runs during the simulation): list, get (source; " +
                "numbered=true or from_line/to_line gives numbered lines), set (create or replace the whole source), replace (all or nothing, " +
                "syntax-checked; prefer it for long scripts): old -> new (old must be unique), from_line/to_line -> new (whole lines; numbers " +
                "of the script before the call), or begin/end markers -> new (the lines between two unique marker lines such as " +
                "'# BEGIN nose' ... '# END nose'); several kinds can be combined in edits. delete. VC calls OnStart(), OnSignal(signal), " +
                "OnReset() and the coroutine 'async def OnRun()' (must be async; wait with 'await vc.delay(seconds)'). print() output and " +
                "errors appear in vc_get_messages. Runtime values of a running script: vc_script_eval.",
                Schema(
                    Prop("component", "string", "Name of the component", true),
                    Prop("action", "string", "list (default) | get | set | replace | delete", false, "list", "get", "set", "replace", "delete"),
                    Prop("name", "string", "Name of the script behaviour (default 'PythonScript', or the only script of the component)"),
                    Prop("script", "string", "set: Python 3 source code"),
                    Prop("numbered", "boolean", "get: return numbered lines"),
                    Prop("from_line", "integer", "get: first line to show; replace: first line to replace"),
                    Prop("to_line", "integer", "get: last line to show; replace: last line to replace (from_line - 1 inserts before from_line)"),
                    Prop("begin", "string", "replace: text of the begin marker line (must be on exactly one line)"),
                    Prop("end", "string", "replace: text of the end marker line (first one after begin)"),
                    Prop("keep_markers", "boolean", "replace with begin/end: keep the marker lines (default true)"),
                    Prop("old", "string", "replace: exact text to replace (must be unique in the script)"),
                    Prop("new", "string", "replace: replacement text (empty = delete)"),
                    Prop("replace_all", "boolean", "replace: replace every occurrence of old"),
                    Prop("edits", "array", "replace: several edits [{old, new, replace_all?} | {from_line, to_line, new} | {begin, end, new, keep_markers?}]; " +
                         "line edits are applied first (bottom-up), then the others in order; all or nothing"))));

            tools.Add(LibTool("vc_script_eval", "script_eval", false,
                "Looks into a component script while the simulation is paused or stopped (also between runs): evaluates an expression " +
                "with the script's globals (module variables, its functions, getComponent()), e.g. expr=\"len(queue)\" or " +
                "\"[p.Name for p in parts]\". code runs statements there (print output is returned; this can change the script's state, " +
                "for debugging). Without expr/code: lists the script's variables and functions. Never resets the simulation. " +
                "To log values over time use vc_simulation_run watch.",
                Schema(
                    Prop("component", "string", "Name of the component", true),
                    Prop("name", "string", "Script behaviour (default: the only one of the component)"),
                    Prop("expr", "string", "Python expression to evaluate"),
                    Prop("code", "string", "Python statements to run in the script's namespace"))));

            tools.Add(LibTool("vc_primitives", "primitives", false,
                "Builds geometry from primitives in one call: a list of boxes, cylinders, spheres, cones and texts with size, pose, " +
                "material/colour, into a component (created if missing). groups are transform features that give several primitives " +
                "a common pose frame (e.g. a tilted chute: group pose ry=15, its parts in group coordinates; nested with parent). " +
                "Anchors: box and upright cylinder/cone default 'bottom' (pose = centre of the bottom face), sphere and lying " +
                "cylinder/cone (axis x|y, e.g. rollers) 'center'; box 'corner' is VC's own origin. Colours create materials named after the colour. replace=true deletes " +
                "features with the same names first (re-run after changes); clear=true empties the node first.",
                Schema(
                    Prop("component", "string", "Component to build into (created if missing)", true),
                    Prop("position", null, "New component only: its pose {x,y,z,rx,ry,rz} or [x,y,z]"),
                    Prop("node", "string", "Node (link) to build into (default: the component root)"),
                    Prop("primitives", "array", "[{type: box|cylinder|sphere|cone|text, name, size: [L,W,H] (box), radius|diameter, height, " +
                         "top_radius (cone), text and size (text), pose: {x,y,z,rx,ry,rz} or [x,y,z,rx,ry,rz], group, anchor, axis, " +
                         "material (name | [r,g,b] | '#rrggbb' | {color, opacity}), color, opacity, collider, visible, sections, properties}]. " +
                         "Sizes may be expressions over component properties (then anchor shifts need numbers)."),
                    Prop("groups", "array", "[{name, pose, parent?}] or {name, expression} (VC matrix expression such as \"Tx(L/2).Ry(15)\")"),
                    Prop("material", null, "Default material for primitives without one"),
                    Prop("sections", "integer", "Facets of round primitives (default 24)"),
                    Prop("replace", "boolean", "Delete features with the same names before building"),
                    Prop("clear", "boolean", "Delete all features of the node before building"),
                    Prop("create", "boolean", "false: fail if the component does not exist"))));

            tools.Add(LibTool("vc_geometry", "geometry", false,
                "Geometry statistics and clean-up after a CAD import. info: triangles per component (largest first). " +
                "simplify: reduce the triangles of a component (quality 0..100 percent, max_error_mm). merge_points: weld points within " +
                "tolerance_mm. collapse: merge the feature tree of each node into plain geometry. Simplify, merge and collapse are not undoable.",
                Schema(
                    Prop("action", "string", "info (default) | simplify | merge_points | collapse | copy (geometry sets FROM from_component/" +
                         "from_feature TO to_component/to_feature, created if missing; explicit direction)", false, "info", "simplify", "merge_points", "collapse", "copy"),
                    Prop("from_component", "string", "copy: source component"), Prop("from_feature", "string", "copy: source geometry feature"),
                    Prop("to_component", "string", "copy: target component (default: same)"), Prop("to_feature", "string", "copy: target geometry feature"),
                    Prop("offset", "object", "copy: {x, y, z, rx, ry, rz} applied to the copy"),
                    Prop("component", "string", "simplify/merge_points/collapse: component"),
                    Prop("components", "array", "info: only these components"),
                    Prop("quality", "number", "simplify: quality percentage (default 50)"),
                    Prop("max_error_mm", "number", "simplify: maximum deviation in mm (default 1)"),
                    Prop("tolerance_mm", "number", "merge_points: tolerance in mm (default 0.01)"))));

            tools.Add(LibTool("vc_statistics_dashboard", "statistics_dashboard", false,
                "Charts of VC's statistics dashboard: list, create (bar/line/area/pie chart of a statistics value such as Utilization, " +
                "BusyPercentage, PartsExited for the given components; the tab grid grows if needed), data (values collected during the " +
                "last simulation run, optionally written to a CSV file), delete.",
                Schema(
                    Prop("action", "string", "list (default) | create | data | delete", false, "list", "create", "data", "delete"),
                    Prop("name", "string", "Chart name"),
                    Prop("tab", "string", "Dashboard tab (default: the first)"),
                    Prop("type", "string", "create: bar, line, area or pie", false, "bar", "line", "area", "pie"),
                    Prop("value", "string", "create: statistics value (default Utilization)"),
                    Prop("components", "array", "create: components to chart"),
                    Prop("sampling_interval_s", "number", "create: sampling interval in seconds"),
                    Prop("csv_path", "string", "data: write the rows to this CSV file"),
                    Prop("max_rows", "integer", "data: number of rows returned without csv_path (default 200)"))));

            tools.Add(LibTool("vc_navigation", "navigation", false,
                "Navigation (Beta) of Process Modeling: mobile robots, humans and vehicles find their own way on pathways and avoid " +
                "obstacles and each other. status: navigation controllers (connected pathways and transport controllers, mesh size) " +
                "and the components marked as obstacles. generate / clear: build or clear the navigation mesh of a controller " +
                "(its 'Generate Mesh' / 'Clear Mesh' buttons). obstacles: set IsObstacle of components (the controller adds the " +
                "flag to all components with the first mesh; rebuild the mesh afterwards). mesh: size and bounds of the " +
                "navigation mesh (max_polygons returns polygon vertices). agents: agents of a unit with speed, target state and path. " +
                "agent: change the settings of a component's agent (MaxVelocity mm/s, Radius mm, ...). steer: send a component to a " +
                "point (works while the simulation runs). Controller properties are changed with vc_set_property. " +
                "The navigation API of VC is Beta and may change.",
                Schema(
                    Prop("action", "string", "status (default) | generate | clear | obstacles | mesh | agents | agent | steer", false,
                        "status", "generate", "clear", "obstacles", "mesh", "agents", "agent", "steer"),
                    Prop("controller", "string", "Navigation controller component (default: the first)"),
                    Prop("unit", "string", "Navigation unit id (default: the first)"),
                    Prop("components", "array", "obstacles: component names"),
                    Prop("value", "boolean", "obstacles: IsObstacle value (default true)"),
                    Prop("component", "string", "agent/steer: component that moves"),
                    Prop("settings", "object", "agent: e.g. {\"MaxVelocity\": 1200, \"Radius\": 400}"),
                    Prop("to", "array", "steer: target [x, y] or [x, y, z] in mm (world)"),
                    Prop("heading", "number", "steer: final heading in degrees"),
                    Prop("manual", "boolean", "steer: straight line without path finding and avoidance"),
                    Prop("max_polygons", "integer", "mesh: return the vertices of up to this many polygons"))));

            tools.Add(LibTool("vc_flow_diagnose", "flow_diagnose", true,
                "Explains why a Process Modeling layout does not run as expected. Checks feeders and their product types, flow " +
                "groups and flow steps, transport links per flow group, the Source of each TransportIn (From Previous Process needs a " +
                "link, From Container needs a physical connection such as a conveyor), transport controllers without robot, unused " +
                "processes and links. After a simulation run it also reports what every process is doing now (current statement, " +
                "what it waits for, parts in/out) and recent errors (e.g. robot out of reach). Every issue comes with a hint for the " +
                "tool call that fixes it. Call it whenever vc_simulation_run produces fewer parts than expected.",
                Schema()));

            tools.Add(LibTool("vc_process_cleanup", "process_cleanup", false,
                "Lists product types that nothing uses (no feeder, no assembly pattern) and empty, unused flow groups (e.g. created " +
                "automatically for catalog feeders that are gone). apply=true deletes them.",
                Schema(Prop("apply", "boolean", "Delete the listed product types and flow groups"))));
            tools.Add(LibTool("vc_palletize", "palletize", false,
                "Turns a process into a palletizing station (VC's own pattern): TransportIn takes the pallet, TransportPatternIn " +
                "collects the parts in a grid (pattern [x, y, layers] with step = part size + gap, centred on the pallet, first layer " +
                "at pallet_height_mm), AttachProduct puts them onto the pallet, TransportOut passes the loaded pallet on. Use an " +
                "'Inline Process' (Flow Components) plugged into the pallet conveyor; bring the parts with vc_transport_link and a robot " +
                "controller. Removes a Delay of the process unless keep_delay=true. Stacking upwards: put the pallet line LOW " +
                "(ConveyorHeight 300-400 on feeder, conveyor and station, ShowRollers=true, ShowBelts=false), so the full stack ends near " +
                "the infeed height; the result reports pallet surface and stack top. All parts lie the same way round; " +
                "orient=label_outward (label on label_side) or rotations per position turn single parts: then one TransportIn " +
                "per position into its own frame PalPos_<n> instead of the pattern; the result names the variant. verify=true " +
                "after a run checks the placed parts (count, pose within tolerance, nothing stuck).",
                Schema(
                    Prop("component", "string", "Component with the process (e.g. Inline Process)", true),
                    Prop("part_size_mm", "array", "[x, y, z] of one part (vc_get_component size_mm); required unless verify"),
                    Prop("pattern", "array", "[x, y, layers] (default [3, 2, 1])"),
                    Prop("gap_mm", "number", "Gap between parts (default 10)"),
                    Prop("pallet_height_mm", "number", "Height of the pallet top above the product frame (default 144, Euro pallet)"),
                    Prop("pallet_size_mm", "array", "[x, y] of the pallet: warns if the pattern is larger"),
                    Prop("process", "string", "Process name (default: the first)"),
                    Prop("keep_delay", "boolean", "Keep an existing Delay statement"),
                    Prop("infeed_height_mm", "number", "Height of the parts' infeed (e.g. 700): warns if the pallet stands about as high"),
                    Prop("pallet_source", "string", "TransportIn Source of the pallet (default: 'From Container' when the station is plugged into a conveyor)"),
                    Prop("orient", "string", "same (default: VC's pattern) | label_outward: every part on the outside turns its label side out of the stack", false, "same", "label_outward"),
                    Prop("label_side", "string", "orient=label_outward: side of the part with the label: +x (default), +y, -x, -y"),
                    Prop("rotations", "array", "Rotation in degrees per position of a layer (x first, then y; repeated for every layer) or per position of all layers"),
                    Prop("verify", "boolean", "After a run, change nothing: count the parts per pallet, compare each part's pose on its pallet " +
                                              "with the expected position and list parts stuck on the station (accepted, variant, problems)"),
                    Prop("tolerance_mm", "number", "verify: position tolerance (default 1)"),
                    Prop("tolerance_deg", "number", "verify: angle tolerance (default 1)"))));

            McpTool layoutCheck = LibTool("vc_layout_check", "layout_check", true,
                "Self-check of what you built: by default it checks the components added, moved, connected or changed through " +
                "MCP tools since the layout was created or loaded (and their relation to everything around them), so existing " +
                "parts of a loaded layout are not reported; scope=all checks the whole layout. Changes made only with " +
                "vc_run_python are not tracked - name such components in 'components'. " +
                "General principles that hold in every domain (robot cells, " +
                "conveyors, AGVs, workstations, modeled components): geometry inside each other, too little clearance between " +
                "unconnected components, tilted or upside-down components, floating or sunken ones, a carrier (pedestal, table, " +
                "stand) smaller than the foot it carries, generic robots scaled out of proportion, and with part_size_mm a tool " +
                "too small for the part or a conveyor narrower than the part, robot transfers driven linearly across the robot, " +
                "fences inside a robot's reach (needs a safe zone, info) and conveyors running through a fence without an opening. " +
                "Resource location markers and fence segments meeting at corners are not reported. Every issue has a fix hint. Call it after building " +
                "or changing a layout, BEFORE the first simulation run, and fix errors and warnings first.",
                Schema(
                    Prop("clearance_mm", "number", "Minimum gap between components that are not connected (default 50, 0 = off)"),
                    Prop("part_size_mm", "array", "[x, y, z] of the handled part: checks tool size and conveyor width"),
                    Prop("components", "array", "Report only issues involving these components (default: the ones changed through MCP)"),
                    Prop("scope", "string", "session (default) | all", false, "session", "session", "all")));
            layoutCheck.Handler = a =>
            {
                a = a ?? new JObject();
                bool all = string.Equals(Str(a, "scope"), "all", StringComparison.OrdinalIgnoreCase);
                string scope = all ? "all" : "components";
                if (!all && !(a["components"] is JArray given && given.Count > 0))
                {
                    List<string> changed = SessionChanges.Current();
                    if (changed.Count > 0)
                    {
                        a["components"] = new JArray(changed);
                        scope = "session";
                    }
                    else scope = "all (nothing changed through MCP yet)";
                }
                if (all) a.Remove("components");
                JToken r = PythonRunner.Call("layout_check", a);
                if (r is JObject o)
                {
                    o["scope"] = scope;
                    if (scope == "session") o["checked_components"] = a["components"];
                }
                return ToolResult.FromJson(r, true);
            };
            tools.Add(layoutCheck);

            tools.Add(LibTool("vc_check_reach", "check_reach", true,
                "Checks BEFORE the first simulation run whether a robot reaches its pick and place stations from above: for each " +
                "target the grasp point on top of the part (the station's product frame + part_height_mm) and the approach point " +
                "(+ approach_mm), tool pointing down, with VC's inverse kinematics and the robot's tool (default: its last tool " +
                "frame, e.g. the gripper TCP). Reports reachable, joint margin and horizontal distance; a hint says what to change. " +
                "Then the TRANSFER from each target to the next one in the list (pick -> place) is sampled with the motion type the " +
                "robot's Pick And Place controller uses (LinkDefaults::ApproachMotion; LIN = straight line in space, PTP = turn about J1): " +
                "reach, joint flips, the robot's coupled joint limits (palletizers: J3 depends on J2) at every sample and whether a " +
                "straight line runs through the robot near J1. transfers_ok=false means the run will fail or move impossibly. " +
                "A station with a TransportPatternIn (vc_palletize) is checked at EVERY place position of its pattern (grasp and " +
                "approach), with the full stack's height and the clearance of the carried part above the parts of the same layer. " +
                "Targets outside J1's range (e.g. behind the robot) are named with the turn of the robot that brings all targets " +
                "inside with the smallest J1 swing (j1.suggestion), instead of 'move closer'. J1's zero direction and sense are " +
                "measured on the model (J1 turned 5 deg and set back, j1_convention), not assumed. Other unreachable targets get " +
                "correction: the smallest tested change of the base (raise_mm = stand higher, move_toward_targets_mm along " +
                "direction_xy, new_base_world), found by a search over height and distance with the same IK. " +
                "Use it after arranging a cell instead of waiting for 'out of reach' in a run.",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("targets", "array", "Stations or components the robot picks from / places to, in the order it visits them", true),
                    Prop("part_height_mm", "number", "Height of the part on the station (default 200; see size_mm of vc_get_component)"),
                    Prop("approach_mm", "number", "Approach distance above the part (default: the Pick And Place controller's approach, else 100)"),
                    Prop("transfer_motion", "string", "PTP or LIN (default: the controller's ApproachMotion, else PTP)", false, "PTP", "LIN"),
                    Prop("check_transfer", "boolean", "Check the transfers between the targets (default true)"),
                    Prop("transfer_samples", "integer", "Samples per transfer (default 40)"),
                    Prop("pattern_positions", "boolean", "Check every position of a station's TransportPatternIn (default true)"),
                    Prop("pattern_frame", "string", "Frame of the station the pattern starts from (default: the TransportPatternIn's " +
                                                    "ProductPositionFrame, else the station's product frame; the result names it in frame_source)"),
                    Prop("pattern_frame_target", "string", "With several pattern stations among the targets: the one pattern_frame belongs to"),
                    Prop("tool", "string", "Tool frame name (default: the robot's last tool frame)"),
                    Prop("suggest_correction", "boolean", "Search the smallest change of the base (height, distance) for unreachable targets (default true)"),
                    Prop("correction_time_s", "number", "Time limit of that search in seconds (default 30)"))));

            tools.Add(LibTool("vc_robot_placement", "robot_placement", false,
                "Searches a floor position (and rotation) for a robot from which all targets of its program are reachable (VC's " +
                "inverse kinematics) and, with active collision detectors, collision-free at the targets. The targets are the TCP " +
                "poses of the program (including called routines and blocks) at the current placement, kept fixed in the world. " +
                "Candidates on a grid (area or search_radius_mm around the current position, step_mm, rotations_deg) are ranked by " +
                "reachable targets, collisions, distance of the joints to their limits and distance from the current position. " +
                "The robot is put back afterwards unless apply=true; move it with vc_set_transform to apply a result undoably.",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("routine", "string", "Routine (default Main)"),
                    Prop("area", "object", "{x: [min, max], y: [min, max]} in mm (default: current position +/- search_radius_mm)"),
                    Prop("search_radius_mm", "number", "Half width of the search area (default 500)"),
                    Prop("step_mm", "number", "Grid step (default 100)"),
                    Prop("rotations_deg", "array", "Rotations about Z to try, e.g. [0, 90, 180, 270] (default: current)"),
                    Prop("check_collisions", "boolean", "Test the active collision detectors at the targets (default true)"),
                    Prop("top", "integer", "Number of best candidates returned (default 5)"),
                    Prop("max_time_s", "number", "Time limit (default 60)"),
                    Prop("apply", "boolean", "Move the robot to the best candidate (not undoable)"))));

            tools.Add(LibTool("vc_assembly", "assembly", false,
                "Assemblies in Process Modeling: an assembly product type is built from several products. Its steps form a tree " +
                "(position relative to the parent) and each step uses an assembly pattern whose slots say which product type goes " +
                "to which position. list shows assemblies and patterns; create_pattern creates a pattern with slots " +
                "[{product_type, position [x,y,z,rx,ry,rz], accept [types]}]; create_type creates an assembly product type; " +
                "set_root_pattern / add_step build the step tree; delete_step, delete_pattern. Build the process with GetAssembly and " +
                "Construct statements (vc_process_edit).",
                Schema(
                    Prop("action", "string", "list (default) | create_type | create_pattern | add_step | set_root_pattern | delete_step | delete_pattern",
                        false, "list", "create_type", "create_pattern", "add_step", "set_root_pattern", "delete_step", "delete_pattern"),
                    Prop("name", "string", "Name of the assembly type, pattern or step"),
                    Prop("assembly", "string", "add_step / set_root_pattern / delete_step: assembly product type"),
                    Prop("flow_group", "string", "create_type: flow group (default: same name)"),
                    Prop("slots", "array", "create_pattern: [{product_type, position, accept}]"),
                    Prop("parent", "string", "add_step: parent step (default: root step)"),
                    Prop("position", "array", "add_step: position relative to the parent [x, y, z, rx, ry, rz]"),
                    Prop("pattern", "string", "add_step / set_root_pattern: assembly pattern"))));

            tools.Add(LibTool("vc_product_filter", "product_filter", false,
                "Reads or sets the product filter of a Process Modeling statement (Transport In, Get Products, Buffer, Select, " +
                "Reserve, Detach ...), i.e. which products it accepts. Filter types: product_type (product_types, flow_groups), " +
                "property (property expression such as 'Product.Weight', operator = != > >= < <=, value), expression (boolean " +
                "expression), accept_all, combination (parts: list of filters, each with operation and/or). Without filter the " +
                "current filter is returned.",
                Schema(
                    Prop("component", "string", "Process component", true),
                    Prop("process", "string", "Process (default: the only one)"),
                    Prop("path", "array", "Path into nested blocks, as for vc_process_edit"),
                    Prop("index", "integer", "Statement index", true),
                    Prop("filter", "object", "e.g. {type: 'product_type', product_types: ['PartA']} or " +
                        "{type: 'combination', parts: [{type: 'product_type', product_types: ['A']}, {type: 'property', property: 'Product.Weight', operator: '>', value: 2, operation: 'or'}]}"))));

            tools.Add(LibTool("vc_pm_resources", "pm_resources", false,
                "Resources of Process Modeling: list shows the transport controllers (human, mobile robot ...) with the components " +
                "connected to their interfaces (Resources, Pathways, Idle/Charging locations ...); create_controller loads a " +
                "controller from the eCatalog (model human_controller or mobile_robot_controller, or a file path); add loads " +
                "resources (human, human_anna, mobile_robot or a file path) and connects them to a controller's Resources interface; " +
                "remove disconnects a resource (delete=true also deletes it); robot_stand makes a Pick And Place Transport Controller " +
                "the floor stand of its robot (the catalog version is an upside-down ceiling frame): round pedestal of pedestal_height, " +
                "Configuration Automatic, stand upright at x/y/rz, the robot on top in its standard pose (6 axes: J3=90, tool pointing " +
                "down; 4-axis palletizer: all joints 0 inside its coupled limits; home=false keeps the pose), Track::RobotJointsOnMove " +
                "with one value per joint, ApproachMotion=PTP and approach height >= 300 mm (the catalog drives the whole transfer " +
                "LINEARLY, which runs through the robot when pick and place are on different sides), AutoHoming on for 6 axes and " +
                "off for 4-axis palletizers, and a warning when a generic robot's Reach is too small. Connect processes to the " +
                "controller with vc_transport_link, then check with vc_check_reach.",
                Schema(
                    Prop("action", "string", "list (default) | create_controller | add | remove | robot_stand", false, "list", "create_controller", "add", "remove", "robot_stand"),
                    Prop("robot", "string", "robot_stand: robot component"),
                    Prop("station", "string", "robot_stand without x/y: place the robot IN FRONT of this station (its loading side from the process's " +
                         "ResourcePositionFrame, e.g. the machine door), facing it, about 0.55 x reach away"),
                    Prop("distance_mm", "number", "robot_stand with station: distance from the station's product position"),
                    Prop("x", "number", "robot_stand: position in mm"),
                    Prop("y", "number", "robot_stand: position in mm"),
                    Prop("rz", "number", "robot_stand: rotation in degrees"),
                    Prop("pedestal_height", "number", "robot_stand: height of the stand in mm (default: derived from stations, else 600)"),
                    Prop("stations", "array", "robot_stand: the stations the robot serves (pick and place; default: station). Without " +
                         "pedestal_height the stand height is derived from them: the height at which the robot reaches the grasp and " +
                         "approach points of every station (and the lowest and highest layer of a pallet pattern) with the largest joint margin"),
                    Prop("part_height_mm", "number", "robot_stand with stations: height of the part in mm (default 200)"),
                    Prop("home", "string", "robot_stand: start/home pose of a 6-axis robot: standard (forearm horizontal), retracted (arm folded " +
                         "back, default with station - keeps the arm out of the machine while it works) or false to keep the pose. AutoHoming " +
                         "returns to it after every transport."),
                    Prop("auto_homing", "boolean", "robot_stand: return to the home pose after each transport (default: true, false for a 4-axis palletizer)"),
                    Prop("approach_motion", "string", "robot_stand: motion to the approach point = the transfer between stations (default PTP)", false, "PTP", "LIN"),
                    Prop("approach_mm", "number", "robot_stand: approach height above pick and place (default 300; never lowered)"),
                    Prop("pedestal_diameter", "number", "robot_stand: stand diameter in mm (default: 1.3 x the robot's base, at least the current one)"),
                    Prop("controller", "string", "add/remove/robot_stand: transport controller component"),
                    Prop("model", "string", "create_controller: human_controller (default), mobile_robot_controller or a .vcmx path"),
                    Prop("name", "string", "create_controller: name"),
                    Prop("position", "array", "create_controller: [x, y, z] in mm"),
                    Prop("resource", "string", "add: human (default), human_anna, mobile_robot or a .vcmx path; remove: resource component"),
                    Prop("count", "integer", "add: number of resources (default 1, max 50)"),
                    Prop("interface", "string", "add: controller interface (default Resources)"),
                    Prop("spacing_mm", "number", "add: distance between new resources (default 1000)"),
                    Prop("delete", "boolean", "remove: also delete the resource"))));
        }
    }
}
