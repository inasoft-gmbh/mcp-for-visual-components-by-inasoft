// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Linq;
using Caliburn.Micro;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// Modeling and physics tools from the practice tests (parametric CAD cell, physics with many small parts): features, colliders,
    /// component properties, links with joints, mesh cutting, parametric stretching, physics settings and statistics,
    /// a recorder in simulation time and scattering of clones. Implemented in Python\vcmcp_lib.py.
    /// </summary>
    public static partial class VcTools
    {
        private static void AddToolkitTools(List<McpTool> tools)
        {
            tools.Add(LibTool("vc_feature", "feature", false,
                "Features (modeling tree) of a component: list; create block, cylinder, sphere, cone, frame, transform, geometry, " +
                "text or linear_clone (dims/properties, pose, centered=true for a block whose origin is otherwise its CORNER, " +
                "material, collider, visible); set properties (expressions are checked: functions are case-sensitive Tx, Ty, Tz, " +
                "Rx, Ry, Rz, Sx, Sy, Sz - VC silently ignores 'TX(100)'); delete. Feature names are made unique automatically. " +
                "type=mesh: own triangle geometry (e.g. a logo) from sets [{points, triangles, material}], made visible the way " +
                "VC needs it; save_reload=true saves the component and loads it again so that the mesh survives later rebuilds " +
                "(the reloaded component is a new object: connections are reported and must be made again).",
                Schema(
                    Prop("component", "string", "Component", true),
                    Prop("action", "string", "list (default) | create | set | delete", false, "list", "list", "create", "set", "delete"),
                    Prop("type", "string", "create: block | cylinder | sphere | cone | frame | transform | geometry | text | linear_clone | mesh"),
                    Prop("name", "string", "create: feature name"),
                    Prop("feature", "string", "set/delete: feature name"),
                    Prop("parent", "string", "create: parent feature (default: the node's root)"),
                    Prop("node", "string", "Node (link) of the component (default: root node)"),
                    Prop("dims", "object", "create: e.g. {\"length\": 200, \"width\": 100, \"height\": 50} or {\"radius\": 40, \"height\": 100}"),
                    Prop("properties", "object", "create/set: property values; expressions as text, e.g. {\"Expression\": \"Tx((Laenge-1200)/2)\"}"),
                    Prop("pose", "object", "create/set: {x, y, z, rx, ry, rz} relative to the parent"),
                    Prop("centered", "boolean", "create block: centre it on the pose"),
                    Prop("collider", "string", "create: BOX | BOXES | DEFAULT | PRECISE | NONE"),
                    Prop("visible", "boolean", "create: false for invisible helper features (they still collide)"),
                    Prop("sets", "array", "type=mesh: [{\"points\": [[x, y, z], ...] (mm, node coordinates), \"triangles\": [[i, j, k], ...] " +
                                          "(point indices, counter-clockwise seen from the visible side), \"material\": \"name\", " +
                                          "\"crease_angle\": 30}]; one set per material"),
                    Prop("save_reload", "boolean", "type=mesh: save the component as .vcmx and load it again (stable geometry)"))));

            tools.Add(LibTool("vc_colliders", "colliders", false,
                "Effective physics colliders of a component: which feature has which collider, which ones a parent overrides, and " +
                "pitfalls (collider on the root wraps everything and cannot be unset; BOX under a clone feature encloses all clones). " +
                "set: collider of one feature (BOX, BOXES, DEFAULT, PRECISE, NONE).",
                Schema(
                    Prop("component", "string", "Component", true),
                    Prop("action", "string", "list (default) | set", false, "list", "list", "set"),
                    Prop("feature", "string", "set: feature"),
                    Prop("collider", "string", "set: BOX | BOXES | DEFAULT | PRECISE | NONE"))));

            tools.Add(LibTool("vc_props", "props", false,
                "Reads and writes several properties of several components in ONE call; use it instead of vc_run_python for " +
                "properties (e.g. status values of a component or a behaviour). read: {\"Component\": [\"Prop\", ...]} " +
                "(\"*\" = all); write: {\"Component\": {\"Prop\": value}}. Writes come first, so a read in the same call shows the " +
                "new values. Per property: value, type, and for writes the previous value (not undoable) or an error (with " +
                "similar names); one failing property does not stop the others. Step properties (e.g. Presets): a value that is " +
                "not one of the allowed values is an error with the allowed values (VC itself keeps the old value silently); " +
                "a different spelling of an allowed value is corrected. Interface connections that a write drops (some models " +
                "re-create their interfaces when ports change) come back as lost_connections with a warning. Component references (lists like " +
                "SignalActions::ExcludeGrasping) are given by name and resolved; vectors as [x, y, z]. A behavior's properties: " +
                "key \"Component/Behavior\". Reading never resets a run simulation; writing does like other changes.",
                Schema(
                    Prop("read", "object", "{\"Component\": [\"Prop\", ...]} or {\"Component\": \"*\"}"),
                    Prop("write", "object", "{\"Component\": {\"Prop\": value, ...}}"))));

            McpTool relpose = LibTool("vc_relpose", "relpose", true,
                "Pose of B relative to A (B expressed in A's coordinate system: x/y/z mm, rx/ry/rz degrees), the distance and the " +
                "world poses of both. A and B: \"Component\", \"Component/Node\", \"Component/Frame\" (frame feature), " +
                "\"Robot/flange\" or \"Robot/TOOL[1]\" (tool frame). E.g. gripper relative to the robot flange, tray relative to " +
                "the conveyor. at_time_s: the pose at exactly that simulation time, read inside the run (also in the middle of a " +
                "srv.move); the simulation is reset afterwards. Use it instead of computing matrices in vc_run_python.",
                Schema(
                    Prop("a", "string", "Reference (coordinate system)", true),
                    Prop("b", "string", "Thing whose pose in A is wanted", true),
                    Prop("at_time_s", "number", "Optional: simulation time from 0 to read at (runs the simulation; reset afterwards)")));
            Func<JObject, ToolResult> plain = relpose.Handler;
            relpose.Handler = null;
            relpose.Background = (a, timeout) =>
            {
                double? at = Num(a, "at_time_s");
                if (!at.HasValue) return VcDispatcher.Invoke(() => plain(a), timeout);
                if (at.Value <= 0) throw new ArgumentException("at_time_s must be > 0.");
                if (GltfJobRunning) throw new ArgumentException("A glTF export is recording; wait for it (vc_export_animation action=status).");
                // servo values advance only at scheduler events: a helper script reads at exactly t inside the simulation;
                // order as for every helper: reset, create, run without reset, reset, delete, save the start state again
                bool modified = false;
                JToken pose = null;
                string error = null;
                try
                {
                    VcDispatcher.Invoke(() =>
                    {
                        modified = App.LayoutModified;
                        ResetSimulationIfNeeded();
                        return PythonRunner.Call("relpose_at_prepare", new JObject { ["a"] = a["a"], ["b"] = a["b"], ["at_time_s"] = at.Value });
                    }, timeout);
                    ToolResult run = SimulationRun(new JObject { ["until_s"] = at.Value + 0.05 }, timeout);
                    if (run.IsError) error = string.Join("\n", run.Content.Select(c => (string)c["text"]));
                    else pose = VcDispatcher.Invoke(() => PythonRunner.Call("relpose_at_result", new JObject()), timeout);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                finally
                {
                    VcDispatcher.Invoke(() =>
                    {
                        ISimulationService sim = IoC.Get<ISimulationService>();
                        if (sim.IsSimulationRunning) sim.PauseSimulation();
                        if (App.Simulation.Elapsed > 0) sim.ResetSimulation();
                        RepairScriptScheduler();
                        PythonRunner.Call("relpose_at_cleanup", new JObject { ["layout_modified"] = modified });
                        if (App.Simulation.Elapsed <= 0) sim.SaveSimulationState();
                        return true;
                    }, timeout);
                }
                if (error != null) return ToolResult.FromText(error, true);
                var r = ToolResult.FromJson(pose, true);
                r.Content.Add(new JObject { ["type"] = "text", ["text"] = "Read inside the simulation at exactly t=" +
                    at.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " s (helper script); the simulation was reset afterwards." });
                return r;
            };
            tools.Add(relpose);

            tools.Add(LibTool("vc_human_pose", "human_pose", false,
                "Human kinematics for VC's human models (Human (Otto/Anna), Mannequin ...): set a joint pose (degrees; Pelvis in mm; " +
                "joints Pelvis, Spine, Chest, Neck, Head, R/LThigh, R/LCalf, R/LFoot, R/LArm, R/LArmTwist, R/LElbow, R/LForeArm, " +
                "R/LWrist) and get boxes of body parts from the REAL mesh points (not the inflated bounding box) in the person's " +
                "coordinate system (+X = forward, -Y = right side, Z up, origin on the floor) or the world. path_check: a sequence of " +
                "poses, interpolated in joint space, checked against obstacles - an edge {x, z, toward} the parts must stay above " +
                "when reaching beyond it (e.g. a table or machine edge), or a box {min, max}; returns violations with segment and " +
                "t, the smallest clearance above each edge and the swept boxes. The pose is restored afterwards (keep_pose=true keeps it).",
                Schema(
                    Prop("component", "string", "Human model", true),
                    Prop("pose", "object", "Joint values, e.g. {\"RArm\": 60, \"RElbow\": 30, \"Spine\": 20}; missing joints keep their value"),
                    Prop("report", "array", "Body parts: right_hand, left_hand, head, pelvis, chest, right/left_forearm, right/left_foot or node names (default: hands, head, pelvis)"),
                    Prop("frame", "string", "person (default) | world", false, "person", "person", "world"),
                    Prop("path_check", "object", "{poses: [{...}, {...}], steps: 20, parts: [...], obstacles: [{name, edge: {x, z, toward: '+x'|'-x', y_min, y_max}} | {name, min: [x,y,z], max: [x,y,z]}]} in the chosen frame"),
                    Prop("keep_pose", "boolean", "true: leave the human in the (last) pose"))));

            tools.Add(LibTool("vc_human", "human_program", false,
                "Motion program for a human model WITHOUT Process Modeling (e.g. a worker walking to a machine, picking up a part, " +
                "carrying it to a table and working there; for videos and glTF export). Writes the component script " +
                "McpHumanProgram into the human; it runs when the simulation starts. Steps: walk {to: [x, y], via: [[x, y], ...], " +
                "rz, speed} (world mm; turns into curves while walking, turns on the spot only above 60 deg), turn {rz}, pose " +
                "{pose: stand|carry|pick|place|tool|reach_forward|reach_low|squat or {Joint: degrees}, time_s}, grasp {part, hand: " +
                "both (default, held between the palms as in the carry pose)|right|left, snap}, release {part, onto: component, at: " +
                "[x, y, z]}, work {time_s} (the model's work cycle), wait {time_s}. The walk/carry/pick/work motions are the " +
                "keyframes of the model's own animation routines, interpolated with splines, eased in and out, gait tied to the " +
                "distance walked (no sliding feet). Returns the timeline (start/end per step). action=plan: timeline only; get; " +
                "poses; delete. Humans driven by a transport controller (vc_pm_resources) must not get a program.",
                Schema(
                    Prop("component", "string", "Human model (Human (Otto/Anna) ...)", true),
                    Prop("action", "string", "set (default) | plan | get | poses | delete", false, "set", "set", "plan", "get", "poses", "delete"),
                    Prop("steps", "array", "set/plan: the steps, e.g. [{\"type\": \"walk\", \"to\": [2000, 0]}, {\"type\": \"pose\", \"pose\": \"pick\"}, " +
                         "{\"type\": \"grasp\", \"part\": \"Box\"}, {\"type\": \"pose\", \"pose\": \"carry\"}, {\"type\": \"walk\", \"to\": [4000, 1500], \"rz\": 90}, " +
                         "{\"type\": \"pose\", \"pose\": \"place\"}, {\"type\": \"release\", \"onto\": \"Table\", \"at\": [4000, 2000, 700]}]"),
                    Prop("speed", "number", "Walking speed in mm/s (default: the model's MoveSpeed)"),
                    Prop("speed_loaded", "number", "Walking speed while holding a part (default: MoveSpeedLoaded)"),
                    Prop("turn_speed", "number", "Turning speed in deg/s (default: TurnSpeed)"),
                    Prop("start_s", "number", "Simulation time at which the program starts (default 0)"),
                    Prop("repeat", "integer", "Run the steps this many times (default 1)"),
                    Prop("trace", "boolean", "Print a message after each step (vc_get_messages contains='vc_human')"),
                    Prop("dt", "number", "Animation step in seconds (default 0.04 = 25 frames per second)"))));

            tools.Add(LibTool("vc_property", "component_property", false,
                "Component properties for parametric models: create (type real/int/bool/string, default, step values given as a list " +
                "or as min/max/step - e.g. a length 700..2000 in steps of 100 -, rebuild on change), list, delete. Use the property " +
                "name in feature expressions (vc_feature) and link offsets (vc_link). Creating, listing and deleting properties: " +
                "this tool instead of vc_run_python; reading or writing values: vc_props.",
                Schema(
                    Prop("component", "string", "Component", true),
                    Prop("action", "string", "list (default) | create | delete", false, "list", "list", "create", "delete"),
                    Prop("name", "string", "create/delete: property name"),
                    Prop("type", "string", "create: real (default) | int | bool | string"),
                    Prop("default", "string", "create: default value"),
                    Prop("step_values", "array", "create: allowed values"),
                    Prop("min", "number", "create: smallest value (with step)"),
                    Prop("max", "number", "create: largest value (with step)"),
                    Prop("step", "number", "create: step between min and max"))));

            tools.Add(LibTool("vc_link", "link", false,
                "Moving parts in a component: create a link (child node) with a joint - rotational or translational, axis, offset at the " +
                "pivot as an expression (so the pivot follows size properties, e.g. \"Tx(Laenge/2-20)\"), limits (min/max as text; " +
                "vcDof attributes cannot be set directly), a servo controller for jogging (created if missing) - and move features " +
                "into it (e.g. a door panel). set changes an existing link.",
                Schema(
                    Prop("component", "string", "Component", true),
                    Prop("action", "string", "create (default) | set", false, "create", "create", "set"),
                    Prop("name", "string", "Link name", true),
                    Prop("parent", "string", "create: parent node (default: root)"),
                    Prop("type", "string", "rotational (default) | translational | fixed"),
                    Prop("axis", "string", "Joint axis X, Y or Z"),
                    Prop("offset", "string", "Pivot: expression text or {x, y, z, rx, ry, rz}"),
                    Prop("min", "number", "Lower limit (degrees or mm)"),
                    Prop("max", "number", "Upper limit"),
                    Prop("joint_name", "string", "Name of the joint"),
                    Prop("controller", "string", "Servo controller (default <component>Servo)"),
                    Prop("move_features", "array", "Features to move into the link"))));

            tools.Add(LibTool("vc_mesh", "mesh_cut", false,
                "Cuts geometry features (triangle meshes, e.g. imported CAD) at planes perpendicular to an axis in component " +
                "coordinates (Sutherland-Hodgman per triangle, material and crease angle kept). Basis for stretching without " +
                "distortion. Not undoable: save the layout before.",
                Schema(
                    Prop("component", "string", "Component", true),
                    Prop("axis", "string", "x (default) | y | z"),
                    Prop("at", "array", "Plane positions along the axis in mm", true),
                    Prop("features", "array", "Only these geometry features (default: all)"),
                    Prop("min_length_mm", "number", "Only meshes at least this long along the axis"))));

            tools.Add(LibTool("vc_parametrize", "parametrize_stretch", false,
                "Makes an imported component stretchable along one axis, driven by a property (created if missing, e.g. Laenge " +
                "700..2000 step 100): fixed middle zone (fixed_half, e.g. a logo stays centred and undistorted), a narrow band on each " +
                "side where all length change happens, outer zones move rigidly by +/- delta/2. Long meshes crossing zone borders are " +
                "cut there (vc_mesh); small parts move rigidly with their zone; every piece gets a transform expression on the property. " +
                "Run once per axis (Laenge on x, Breite on y). Not undoable: save the layout before.",
                Schema(
                    Prop("component", "string", "Component", true),
                    Prop("axis", "string", "x (default) | y"),
                    Prop("property", "string", "Size property, e.g. Laenge", true),
                    Prop("default", "number", "Size at which the geometry is now (default: its extent)"),
                    Prop("fixed_half", "number", "Half width of the fixed middle zone in mm"),
                    Prop("band", "number", "Width of the stretch band on each side (default 50)"),
                    Prop("long_threshold", "number", "Meshes longer than this are cut (default 2 x band)"),
                    Prop("center", "number", "Centre along the axis (default: middle of the geometry)"),
                    Prop("min", "number", "Property minimum"), Prop("max", "number", "Property maximum"), Prop("step", "number", "Property step"))));

            tools.Add(LibTool("vc_physics_settings", "physics_settings", false,
                "Physics settings and material values: time step (set with time_step_s where VC exposes it, VC 5.2: 0.004 for thin " +
                "parts instead of the default 0.017), real-time mode, and min/max/mean of the physics entity values (Mass, friction, " +
                "restitution, damping, density) of all entities matching filter; set={...} applies values to all of them.",
                Schema(
                    Prop("filter", "string", "Only components whose name contains this"),
                    Prop("time_step_s", "number", "Physics time step in seconds"),
                    Prop("set", "object", "Values for all matching entities, e.g. {\"Restitution\": 0}"))));

            tools.Add(LibTool("vc_physics_stats", "physics_stats", false,
                "Statistics of physics bodies instead of hand-written Python: snapshot stores the poses; after vc_simulation_run, compare " +
                "gives the movement (median/p90/max mm, max rotation, at_rest); volume counts bodies inside/outside a box local to a " +
                "component (e.g. a crate: min/max in its coordinates); fill gives the fill height on a grid inside that box.",
                Schema(
                    Prop("action", "string", "snapshot | compare (default) | volume | fill", false, "compare", "snapshot", "compare", "volume", "fill"),
                    Prop("filter", "string", "Only bodies whose component name contains this"),
                    Prop("volume_component", "string", "volume/fill: component whose coordinates min/max refer to"),
                    Prop("min", "array", "volume/fill: [x, y, z] local minimum"),
                    Prop("max", "array", "volume/fill: [x, y, z] local maximum"),
                    Prop("grid", "integer", "fill: cells per side (default 4)"),
                    Prop("rest_mm", "number", "compare: median movement below this counts as at rest (default 0.5)"))));

            tools.Add(LibTool("vc_recorder", "recorder", false,
                "Records poses in SIMULATION time inside VC (outside readings lag 40-60 ms behind physics): start {components or " +
                "name_filter, interval_s, frame = component for relative poses} before a run, then vc_simulation_run, then stop (rows " +
                "t, x, y, z, rx, ry, rz per component; csv_path writes a CSV) - e.g. to measure friction, acceleration, paths, cycles.",
                Schema(
                    Prop("action", "string", "start | status (default) | stop", false, "status", "start", "status", "stop"),
                    Prop("components", "array", "start: components"),
                    Prop("name_filter", "string", "start: all components whose name contains this"),
                    Prop("interval_s", "number", "start: sampling interval in simulation seconds (default 0.01)"),
                    Prop("frame", "string", "start: record relative to this component"),
                    Prop("csv_path", "string", "stop: write all rows to this CSV file"),
                    Prop("max_rows", "integer", "stop: rows returned without csv_path (default 200)"))));

            tools.Add(LibTool("vc_scatter", "scatter", false,
                "Clones a template component many times in one call: grid {count:[nx,ny,nz], step:[...], origin:[...]} or random in a " +
                "volume {min, max} with count; random rotation_ranges {rz:[0,360]} and property_ranges (component property or " +
                "\"Behaviour.Property\", e.g. {\"PhysicsEntity.StaticFriction\": [0.30, 0.40]}) - varied friction keeps parts from moving as one block.",
                Schema(
                    Prop("template", "string", "Component to clone", true),
                    Prop("grid", "object", "{count, step, origin}"),
                    Prop("volume", "object", "{min: [x,y,z], max: [x,y,z]}"),
                    Prop("count", "integer", "volume: number of clones"),
                    Prop("rotation_ranges", "object", "{rx: [a,b], ry: [a,b], rz: [a,b]} in degrees"),
                    Prop("property_ranges", "object", "{name: [min, max]}"),
                    Prop("name_prefix", "string", "Names prefix_001 ... (default: template name)"),
                    Prop("seed", "integer", "Random seed (default 1)"))));
        }
    }
}
