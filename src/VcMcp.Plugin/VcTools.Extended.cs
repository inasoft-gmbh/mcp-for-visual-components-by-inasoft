// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Caliburn.Micro;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;
using VisualComponents.UX.Shared;

namespace VcMcp
{
    /// <summary>
    /// Extended tools: eCatalog, connecting, simulation run, robots, processes, camera, selection, export.
    /// </summary>
    public static partial class VcTools
    {
        private static string recipesText;

        public static string RecipesText
        {
            get
            {
                string text = recipesText ?? (recipesText = PythonRunner.ReadResourceText("VcMcp.Recipes.md") ?? "(no recipes available)");
                // the table of known API pitfalls (known_pitfalls.json) comes first
                int i = text.IndexOf("\n## ", StringComparison.Ordinal);
                string section = KnownIssues.RecipeSection();
                return i < 0 ? text + "\n\n" + section : text.Substring(0, i + 1) + section + "\n" + text.Substring(i + 1);
            }
        }

        /// <summary>Tool that calls a function of the Python library vcmcp_lib.py.</summary>
        private static McpTool LibTool(string name, string function, bool readOnly, string description, JObject schema)
        {
            return new McpTool
            {
                Name = name,
                ReadOnly = readOnly,
                Description = description,
                InputSchema = schema,
                Handler = a => ToolResult.FromJson(PythonRunner.Call(function, a), true)
            };
        }

        private static void AddExtendedTools(List<McpTool> tools)
        {
            tools.Add(new McpTool
            {
                Name = "vc_recipes",
                ReadOnly = true,
                Description =
                    "Verified Python examples and pitfalls for the VC API (modeling, connecting, robots, Process Modeling, simulation). " +
                    "Read before the first vc_run_python.",
                InputSchema = Schema(Prop("topic", "string", "Optional: only sections whose title contains this text")),
                Background = (a, timeout) => ToolResult.FromText(Recipes(Str(a, "topic")))
            });

            tools.Add(new McpTool
            {
                Name = "vc_catalog_search",
                ReadOnly = true,
                Description =
                    "Searches the eCatalog (local model folders) for components and layouts. All search words must occur in the name, manufacturer or category. " +
                    "Returns the file path for vc_add_component. Without 'query': overview of the manufacturers or categories. " +
                    "Hits from Visual Components' own library come first, generic and parametric models marked adjustable: use them " +
                    "(robots: Generic Articulated Robot with Reach, Generic Cobot; grippers: Parametric Suction Cup / Box Gripper) and set " +
                    "their size with parameters, unless a manufacturer's model is asked for. Keep the Generic Articulated Robot's " +
                    "Reach >= 1400 mm (smaller looks folded); place it farther away instead.",
                InputSchema = Schema(
                    Prop("query", "string", "Search words, e.g. 'conveyor', 'KUKA KR 10', 'feeder'"),
                    Prop("manufacturer", "string", "Only this manufacturer (folder name, e.g. 'Visual Components', 'ABB')"),
                    Prop("category", "string", "Only categories that contain this text (e.g. 'Robots', 'Conveyors')"),
                    Prop("limit", "integer", "Maximum number of hits (default 25)")),
                Background = (a, timeout) => CatalogSearch(a)
            });

            // ---------------------------------------------------------------- Connecting

            tools.Add(LibTool("vc_list_interfaces", "interfaces", true,
                "Lists the interfaces (plug and play) and signals of a component, including existing connections, and for every " +
                "section the world position of its port frame and the direction of its X axis (sections[].world) - where a " +
                "conveyor docks to a turntable, wrapper or machine port.",
                Schema(Prop("component", "string", "Name of the component", true))));

            tools.Add(LibTool("vc_connect", "connect", false,
                "Connects two components through their interfaces (like plug and play). component_b is docked to component_a and moved in the process. " +
                "For material flow: component_a is the upstream component (its output to the input of component_b). " +
                "Interfaces on all nodes count (also on robot links), checked with VC's own canConnect. Without interface names it " +
                "connects only if there is one candidate or one clear material flow pair (output to input); otherwise it returns " +
                "the candidates and you choose with interface_a / interface_b. Robot onto a Pick And Place Transport Controller: " +
                "component_a = robot, component_b = controller (RobotPositioner <-> RobotPnP). A conveyor as component_b: the " +
                "result says which way products run on it (flow). At a port that is both input and output (e.g. ioPort1 of a " +
                "turntable or wrapper) the conveyor runs away from component_a (outfeed, the upstream convention); one docked " +
                "the wrong way round is docked again with its other end ('corrected'). flow=b_to_a for an infeed. A port with " +
                "several sections (flowIn / flowOut of a wrapper or turntable port) is docked with the section that puts " +
                "component_b away from component_a's centre; a conveyor that still lies over a neighbour afterwards is reported " +
                "as error (overlap in mm). A process docked with its input at a conveyor end gets TransportIn Source " +
                "'From Container' (process_source; with several processes a warning). Components " +
                "that are already connected are reported (already_connected) instead of an error.",
                Schema(
                    Prop("component_a", "string", "Component that stays in place", true),
                    Prop("component_b", "string", "Component that is docked", true),
                    Prop("interface_a", "string", "Interface of component_a (optional)"),
                    Prop("interface_b", "string", "Interface of component_b (optional)"),
                    Prop("snap", "boolean", "false: connect logically only, do not move component_b (default true)"),
                    Prop("flow", "string", "Conveyor as component_b: a_to_b = products run from component_a onto it (outfeed), " +
                                           "b_to_a = from it into component_a (infeed)", false, "a_to_b", "b_to_a"))));

            tools.Add(LibTool("vc_move_group", "move_group", false,
                "Moves several components together by one delta in world coordinates: dx, dy, dz (mm) and rz (degrees, about " +
                "the group's centre or pivot). Components attached to another component of the group (vc_list_components shows " +
                "their parent) move with it and are not moved twice. Undoable with vc_undo.",
                Schema(
                    Prop("components", "array", "Names of the components", true),
                    Prop("dx", "number", "mm"),
                    Prop("dy", "number", "mm"),
                    Prop("dz", "number", "mm"),
                    Prop("rz", "number", "Rotation about the vertical axis in degrees"),
                    Prop("pivot", "array", "rz: [x, y] in world mm (default: centre of the group)"))));

            tools.Add(LibTool("vc_disconnect", "disconnect", false,
                "Disconnects the interfaces of a component: all of them, one interface, or only the connections to another component.",
                Schema(
                    Prop("component", "string", "Name of the component", true),
                    Prop("interface", "string", "Disconnect only this interface"),
                    Prop("other", "string", "Disconnect only the connections to this component"))));

            tools.Add(LibTool("vc_connect_signals", "connect_signals", false,
                "Wires a signal of one component to a signal of another (or disconnects it with disconnect=true).",
                Schema(
                    Prop("from_component", "string", "Component of the source signal", true),
                    Prop("from_signal", "string", "Name of the source signal", true),
                    Prop("to_component", "string", "Component of the target signal", true),
                    Prop("to_signal", "string", "Name of the target signal", true),
                    Prop("disconnect", "boolean", "true: remove the connection"))));

            // ---------------------------------------------------------------- Simulation

            tools.Add(new McpTool
            {
                Name = "vc_simulation_run",
                Description =
                    "Runs the simulation for a given amount of simulation time, pauses it and reports the result: " +
                    "time reached, new messages from the Output panel, statistics of the components, exceeded joint limits " +
                    "(if joint limit tests are enabled in vc_simulation_settings) and optionally collisions. " +
                    "The VC user interface stays usable in the meantime; the VC status bar shows the progress. " +
                    "If the client sends a progress token, the simulation time reached is reported about once per second. " +
                    "For testing whether a layout works.",
                InputSchema = Schema(
                    Prop("duration_s", "number", "Run this many seconds of simulation time (from the current time)"),
                    Prop("until_s", "number", "Alternatively: run until this simulation time"),
                    Prop("reset", "boolean", "true: reset first and start at 0. VC's reset restores the state of the LAST RUN START: " +
                         "changes made since then while stopped at t > 0 are lost (the server warns). Order: reset, change, start without reset."),
                    Prop("speed_factor", "number", "Speed during the run (default 20 = 20 times real time; with collision check 5; with recording 1). Afterwards the previous value applies again."),
                    Prop("warmup_s", "number", "Warm-up time in seconds for this run (blocking runs): VC's percentages (busy, idle...) start " +
                                               "after it, its part counters still count from t=0, so the result adds after_warmup with the " +
                                               "products in and out after the warm-up; afterwards the previous value applies again. " +
                                               "Cycle times: vc_throughput"),
                    Prop("detect_collisions", "boolean", "Use it for the FINAL check once the layout runs (it slows the run down). This is the acceptance run: VC's joint limit " +
                                                         "value test is switched on for it (VC has it off by default), exceeded joint limits come back as errors, and " +
                                                         "acceptance_passed is true only without collisions and joint limit errors. true: report collisions of the robots (or of the components named in collision_components) with all other components " +
                                                         "(exact geometry, not bounding boxes; hidden nodes, features and geometry are ignored). One entry per component pair with the parts in contact " +
                                                         "(Component/Node/Feature) with each part pair's own time ranges, and the number of hits. Uses the collision events of VC " +
                                                         "plus a check about every 0.1 s real time (0.5 s with background=true). VC's collision detection is switched on for the run if it is off. " +
                                                         "Long checks: background=true, the report comes with vc_simulation_status."),
                    Prop("stop_on_collision", "boolean", "true: stop the run at the first collision (implies detect_collisions)"),
                    Prop("collision_components", "array", "Names of the components that are checked for collisions (default: all robots). Pairs among them are checked too."),
                    Prop("collision_against", "array", "Only check against these components (default: all others)"),
                    Prop("collision_ignore", "array", "Wanted contacts that are not reported, e.g. [\"Worker <-> Door/Handle\", \"Worker|Sheet\", \"Fixture\"]. " +
                         "A name matches a component, node or feature, or \"Component/Node\", \"Component/Feature\"; \"*\" matches all; a single name ignores every contact of it."),
                    Prop("record_video", "string", "Path of an .avi or .mp4 file: record the run as a video (in real time; .mp4 is converted " +
                         "with ffmpeg if it is installed, otherwise the AVI is kept). Long videos: combine with background=true (no 110 s limit)."),
                    Prop("video_width", "integer", "Video width in pixels (with video_height; default: size of the 3D view)"),
                    Prop("video_height", "integer", "Video height in pixels"),
                    Prop("video_fps", "integer", "Video frame rate (default 24)"),
                    Prop("record_pdf", "string", "Path of a .pdf file: record the run as an animated 3D PDF"),
                    Prop("camera_animation", "boolean", "false: the camera animator of the layout (vc_views animate) stays still during this run; " +
                         "true: switch it on for this run. Afterwards the previous state applies again."),
                    Prop("watch", "array", "Variables of component scripts to log during the run: [\"Line_Control: len(queue)\", " +
                         "{component, expr, script?, label?}]. Each change is recorded with its simulation time (read after every script step)."),
                    Prop("watch_max_samples", "integer", "Maximum logged changes per watch entry (default 300)"),
                    Prop("hide_messages", "array", "Regular expressions of Output messages to leave out of new_messages (known start-up noise " +
                         "such as robot controller SOAP communication is hidden anyway)"),
                    Prop("include_noise", "boolean", "true: show all new messages, also the known noise (same as all_messages)"),
                    Prop("all_messages", "boolean", "true: show all new messages, also the known noise"),
                    Prop("max_wait_s", "integer", "Maximum real waiting time in seconds (default and maximum 110, below the ~140 s client timeout; " +
                         "then the run pauses and can be continued)"),
                    Prop("background", "boolean", "true: return at once with a run_id and let the run continue in VC (long or slow runs, " +
                         "e.g. many physics bodies, long collision checks); check it with vc_simulation_status"),
                    Prop("stop_on_message", "string", "background: stop when a new Output message matches this regular expression"),
                    Prop("stop_when", "string", "background: Python expression checked about once per second real time, stop when true " +
                         "(names from vc_run_python persist, e.g. define a function there first; example: \"len(app.WorldManager.ActiveWorld.Components) > 50\")")),
                Background = SimulationRun
            });

            tools.Add(new McpTool
            {
                Name = "vc_simulation_status",
                Description =
                    "Status of a background run started with vc_simulation_run background=true: simulation time, progress, real " +
                    "time per simulated second, estimated remaining time, warnings so far; when finished the full result (stop reason, " +
                    "messages, statistics). wait_s waits for the end (or a collision) in one call. action=stop ends the run early and restores the speed. Without a background run: the " +
                    "simulation state.",
                InputSchema = Schema(
                    Prop("action", "string", "status (default) | stop", false, "status", "status", "stop"),
                    Prop("wait_s", "number", "status: wait up to this many seconds (max 110) until the run has finished or a new " +
                                             "collision occurred, instead of asking again and again")),
                Background = SimulationStatusTool
            });

            tools.Add(LibTool("vc_statistics", "statistics", true,
                "Reads the statistics (utilization, states, part counters) of one or all components.",
                Schema(
                    Prop("component", "string", "Name of the component; if omitted, all components with throughput"),
                    Prop("csv_path", "string", "Optional: also save the statistics as a CSV file"))));

            // ---------------------------------------------------------------- Robots

            tools.Add(LibTool("vc_robot_info", "robot_info", true,
                "State of a robot: joint values with limits, flange position (world), routines and statements of the program.",
                Schema(Prop("component", "string", "Name of the robot", true))));

            tools.Add(LibTool("vc_robot_set_joints", "robot_set_joints", false,
                "Sets the joint values of a robot immediately (degrees or mm).",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("joints", null, "List of values in joint order, e.g. [0,0,90,0,0,0], or object {\"J1\": 30}", true))));

            tools.Add(LibTool("vc_robot_move_to", "robot_move_to", false,
                "Moves the robot flange immediately to a target in world coordinates (inverse kinematics) and reports whether it is reachable. " +
                "Values not given stay as in the current pose. If the target is unreachable, the robot does not move.",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("x", "number", "X in mm"), Prop("y", "number", "Y in mm"), Prop("z", "number", "Z in mm"),
                    Prop("rx", "number", "Rotation about X in degrees"), Prop("ry", "number", "Rotation about Y in degrees"),
                    Prop("rz", "number", "Rotation about Z in degrees"))));

            tools.Add(LibTool("vc_robot_teach", "robot_teach", false,
                "Creates a motion statement in the robot program for the current robot pose (teach a point). " +
                "Position the robot beforehand with vc_robot_set_joints or vc_robot_move_to.",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("motion", "string", "joint (PTP, default) or linear", false, "joint", "linear"),
                    Prop("routine", "string", "Name of the routine (default: Main; created if needed)"),
                    Prop("name", "string", "Name of the point"),
                    Prop("speed", "number", "linear: speed in mm/s; joint: factor 0..1"),
                    Prop("tool", null, "Tool frame for this motion (name or index)"),
                    Prop("base", null, "Base frame for this motion (name or index)"),
                    Prop("index", "integer", "Position in the routine (default: at the end)"))));

            tools.Add(LibTool("vc_robot_edit_program", "robot_edit_program", false,
                "Edits the robot program. action=add inserts a non-motion statement (statement: delay, comment, print, call, " +
                "set_output, wait_input, halt, set_tool, set_base, if, while, switch, break, continue, return, set_property, set_state; " +
                "values via properties, e.g. {\"Delay\": 1.5}, {\"OutputPort\": 10, \"OutputValue\": true}, {\"Condition\": \"IN[1]\"}, {\"Routine\": \"Pick\"}). " +
                "action=set changes properties of a statement (including motions, e.g. JointSpeed), delete removes the statement at index, " +
                "clear empties the routine, create_routine / delete_routine manage routines. " +
                "For statements inside If/While blocks, specify path, e.g. [[2,0]] = then block of statement 2, [[2,1]] = else block.",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("action", "string", "add | set | delete | clear | create_routine | delete_routine", true,
                        "add", "set", "delete", "clear", "create_routine", "delete_routine"),
                    Prop("path", "array", "Descent into blocks: list of [statement index, block index]"),
                    Prop("routine", "string", "Name of the routine (default: Main)"),
                    Prop("statement", "string", "For add: kind of statement"),
                    Prop("properties", "object", "For add: properties of the statement"),
                    Prop("index", "integer", "For add: insert position; for delete: statement to delete"))));

            // ---------------------------------------------------------------- Process Modeling

            tools.Add(LibTool("vc_process_overview", "process_overview", true,
                "Overview of Process Modeling: product types, flow groups with their steps, processes of the components, transport links and transport controllers.",
                Schema()));

            tools.Add(LibTool("vc_create_product_type", "create_product_type", false,
                "Creates a product type (including its flow group if it is missing) and optionally assigns it a component as its appearance.",
                Schema(
                    Prop("name", "string", "Name of the product type", true),
                    Prop("flow_group", "string", "Flow group (default: same name)"),
                    Prop("component_uri", "string", "Path of a .vcmx component as product geometry"),
                    Prop("assembly", "boolean", "true: assembly product type"))));

            // ---------------------------------------------------------------- User interface

            tools.Add(new McpTool
            {
                Name = "vc_camera",
                Description =
                    "Adjusts the camera of the 3D view: standard view, fit the whole layout, zoom to components or parts of them " +
                    "(nodes, features), or aim at a point (target, distance, pan, elevation). Then use vc_screenshot. " +
                    "No helper components are needed for close-ups.",
                InputSchema = Schema(
                    Prop("view", "string", "front | back | left | right | top | bottom", false, "front", "back", "left", "right", "top", "bottom"),
                    Prop("focus", "array", "Names of components to zoom to, or parts: \"Component/Node\", \"Component/Feature\", \"Component/Node/Feature\""),
                    Prop("target", "array", "[x, y, z] world point in mm to look at (centre of interest)"),
                    Prop("distance", "number", "Camera distance from the target in mm"),
                    Prop("fill", "boolean", "true: fit all visible components (hidden ones such as controllers are ignored)"),
                    Prop("pan", "number", "Rotation about the vertical axis in degrees"),
                    Prop("elevation", "number", "View angle above the horizontal in degrees: 0 = level, 45 = from 45 degrees above, 90 = straight down"),
                    Prop("tilt", "number", "VC's raw tilt value in degrees: negative looks down from above (-45 = from 45 degrees above), positive looks up from below. Prefer elevation."),
                    Prop("orthographic", "boolean", "true: orthographic projection, false: perspective"),
                    Prop("margin", "number", "Framing margin for fill/focus (default 1.1; larger = more space around)")),
                Handler = Camera
            });

            tools.Add(new McpTool
            {
                Name = "vc_bounds",
                ReadOnly = true,
                Description =
                    "World bounding boxes (axis-aligned, mm) of components or parts of them: \"Component\", \"Component/Node\", " +
                    "\"Component/Feature\", \"Component/Node/Feature\". For a component, visible=true (default) counts only drawn " +
                    "geometry (hidden nodes and features left out); parts always use the feature's own box, also when hidden. " +
                    "Without items: all top-level components. Each box has min, max, size, center and half_diagonal (world). " +
                    "Useful after moving features (attachChild) and for placing things next to each other; use it instead of " +
                    "reading BoundingBox in vc_run_python (that box is local and has no Min/Max).",
                InputSchema = Schema(
                    Prop("items", "array", "Names, e.g. [\"Line\", \"Line/Slicer/Chute\"]; omitted = all top-level components"),
                    Prop("visible", "boolean", "Components: only visible geometry (default true); false = VC's BoundingBox of the whole component")),
                Handler = Bounds
            });

            tools.Add(new McpTool
            {
                Name = "vc_selection",
                Description = "Reads or sets the selection in Visual Components. action=get returns what the user has selected.",
                InputSchema = Schema(
                    Prop("action", "string", "get | set | clear", true, "get", "set", "clear"),
                    Prop("components", "array", "For set: names of the components")),
                Handler = Selection
            });

            tools.Add(new McpTool
            {
                Name = "vc_undo",
                Description = "Undoes or redoes the user's last action in Visual Components. " +
                              "Caution: changes made through this interface (loading components, programs, Python) are NOT in VC's undo list. " +
                              "Therefore save with vc_save_layout before larger changes.",
                InputSchema = Schema(
                    Prop("redo", "boolean", "true: redo instead of undo"),
                    Prop("steps", "integer", "Number of steps (default 1)")),
                Handler = Undo
            });

            tools.Add(new McpTool
            {
                Name = "vc_export",
                Description =
                    "Exports the layout as a geometry file. The format follows from the file extension (e.g. .step, .stl, .obj, .fbx, .dwg). " +
                    "Images: vc_screenshot with save_path. Video and PDF: vc_simulation_run with record_video / record_pdf.",
                InputSchema = Schema(
                    Prop("path", "string", "Target file with extension", true),
                    Prop("selected_only", "boolean", "true: only the selected components")),
                Handler = a =>
                {
                    Uri uri = ToUri(Str(a, "path", true));
                    string ext = uri.IsFile ? Path.GetExtension(uri.LocalPath).ToLowerInvariant() : "";
                    const string Working = "Checked to work: .obj (static, groups are not named after the nodes). Animated " +
                                           "export for Blender: vc_export_animation (glTF, needs no extra licence).";
                    // VC's FBX exporter is an add-on that is not active in every edition: ExportToFBX then writes 0 bytes
                    // and still reports success ("Could not locate any instances of contract ...IFBXExporterAction")
                    if (ext == ".fbx" && !FbxExporterAvailable())
                        return ToolResult.FromText("The FBX exporter is not available in this VC edition/licence (no IFBXExporterAction). " + Working, true);
                    if (uri.IsFile) Directory.CreateDirectory(Path.GetDirectoryName(uri.LocalPath));
                    int messages = VcConnectivity.MessageCount();
                    App.ExportLayout(uri, Bool(a, "selected_only"));
                    if (uri.IsFile && (!File.Exists(uri.LocalPath) || new FileInfo(uri.LocalPath).Length == 0))
                    {
                        bool empty = File.Exists(uri.LocalPath);
                        if (empty) { try { File.Delete(uri.LocalPath); } catch (Exception) { } }
                        var lines = VcConnectivity.MessagesSince(messages);
                        return ToolResult.FromText((empty ? "The export wrote 0 bytes (file removed)" : "The export did not create a file") +
                            ": format '" + ext + "' is probably not available in this VC licence/edition. " + Working +
                            (lines.Count > 0 ? "\nMessages:\n" + string.Join("\n", lines) : ""), true);
                    }
                    return ToolResult.FromText("Exported: " + (uri.IsFile ? uri.LocalPath + " (" + new FileInfo(uri.LocalPath).Length + " bytes)" : uri.ToString()));
                }
            });
        }

        /// <summary>True if an implementation of VC's FBX export contract is registered (null type = unknown, try anyway).</summary>
        private static bool FbxExporterAvailable()
        {
            try
            {
                Type contract = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(x => { try { return x.GetType("VisualComponents.UX.Shared.Actions.IFBXExporterAction", false); } catch (Exception) { return null; } })
                    .FirstOrDefault(x => x != null);
                if (contract == null) return true;
                return IoC.GetAllInstances(contract).Any(x => x != null);
            }
            catch (Exception)
            {
                return true;
            }
        }

        // ---------------------------------------------------------------- Recipes

        private static string Recipes(string topic)
        {
            string text = RecipesText;
            if (string.IsNullOrWhiteSpace(topic)) return text;
            var parts = new List<string>();
            foreach (string section in text.Split(new[] { "\n## " }, StringSplitOptions.None).Skip(1))
            {
                string title = section.Split('\n')[0];
                if (title.IndexOf(topic, StringComparison.OrdinalIgnoreCase) >= 0) parts.Add("## " + section.TrimEnd());
            }
            if (parts.Count > 0) return string.Join("\n\n", parts);
            var titles = text.Split('\n').Where(l => l.StartsWith("## ")).Select(l => l.Substring(3).Trim());
            return "No section for '" + topic + "'. Available: " + string.Join("; ", titles);
        }

        // ---------------------------------------------------------------- eCatalog

        private class CatalogItem
        {
            public string Path, Name, Manufacturer, Category, Kind, Haystack;
        }

        private static List<CatalogItem> catalog;
        private static DateTime catalogTime;
        private static readonly object catalogLock = new object();

        private static IEnumerable<string> CatalogRoots()
        {
            Version v = typeof(IApplication).Assembly.GetName().Version;
            string ver = v.Major + "." + v.Minor;
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "Visual Components", ver, "Models");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Visual Components", ver, "My Models");
        }

        private static List<CatalogItem> LoadCatalog()
        {
            lock (catalogLock)
            {
                if (catalog != null && (DateTime.Now - catalogTime).TotalMinutes < 10) return catalog;
                var items = new List<CatalogItem>();
                foreach (string root in CatalogRoots())
                {
                    if (!Directory.Exists(root)) continue;
                    bool mine = root.EndsWith("My Models", StringComparison.OrdinalIgnoreCase);
                    foreach (string file in Directory.EnumerateFiles(root, "*.vcmx", SearchOption.AllDirectories))
                    {
                        string[] parts = file.Substring(root.Length).TrimStart('\\').Split('\\');
                        var item = new CatalogItem { Path = file, Name = System.IO.Path.GetFileNameWithoutExtension(file) };
                        // Structure: Components\<manufacturer>\<category...>\file  or  Layouts\<folder...>\file
                        if (mine)
                        {
                            item.Kind = "component";
                            item.Manufacturer = "My Models";
                            item.Category = string.Join("/", parts.Take(parts.Length - 1));
                        }
                        else
                        {
                            item.Kind = parts[0].StartsWith("Layout", StringComparison.OrdinalIgnoreCase) ? "layout" : "component";
                            item.Manufacturer = parts.Length > 2 ? parts[1] : "";
                            item.Category = parts.Length > 3 ? string.Join("/", parts.Skip(2).Take(parts.Length - 3)) : "";
                        }
                        item.Haystack = (item.Name + " " + item.Manufacturer + " " + item.Category + " " + item.Kind).ToLowerInvariant();
                        items.Add(item);
                    }
                }
                catalog = items;
                catalogTime = DateTime.Now;
                return items;
            }
        }

        private static ToolResult CatalogSearch(JObject a)
        {
            List<CatalogItem> items = LoadCatalog();
            if (items.Count == 0)
                return ToolResult.FromText("No models found. Folders searched: " + string.Join("; ", CatalogRoots()), true);

            string query = (Str(a, "query") ?? "").Trim().ToLowerInvariant();
            string manufacturer = Str(a, "manufacturer");
            string category = Str(a, "category");
            int limit = Math.Max(1, Math.Min(200, (int)(Num(a, "limit") ?? 25)));

            IEnumerable<CatalogItem> filtered = items;
            if (!string.IsNullOrEmpty(manufacturer))
                filtered = filtered.Where(i => i.Manufacturer.IndexOf(manufacturer, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!string.IsNullOrEmpty(category))
                filtered = filtered.Where(i => i.Category.IndexOf(category, StringComparison.OrdinalIgnoreCase) >= 0);

            if (query.Length == 0)
            {
                // Overview instead of a hit list
                List<CatalogItem> list = filtered.ToList();
                if (string.IsNullOrEmpty(manufacturer))
                {
                    var byManufacturer = list.GroupBy(i => i.Manufacturer).OrderByDescending(g => g.Count())
                        .Select(g => g.Key + " (" + g.Count() + ")");
                    return ToolResult.FromText(list.Count + " models. Manufacturers: " + string.Join(", ", byManufacturer));
                }
                var byCategory = list.GroupBy(i => i.Category).OrderBy(g => g.Key).Select(g => g.Key + " (" + g.Count() + ")");
                return ToolResult.FromText(list.Count + " models. Categories: " + string.Join(", ", byCategory));
            }

            string[] tokens = query.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var hits = filtered.Where(i => tokens.All(t => i.Haystack.Contains(t)))
                .Select(i =>
                {
                    string n = i.Name.ToLowerInvariant();
                    int score = n == query ? 0 : n.StartsWith(query) ? 1 : tokens.All(t => n.Contains(t)) ? 2 : 3;
                    if (i.Category.IndexOf("Deprecated", StringComparison.OrdinalIgnoreCase) >= 0) score += 10;   // deprecated models go last
                    return new { Item = i, Score = score };
                })
                // Visual Components' own library first (generic and parametric models can be adjusted with parameters),
                // other manufacturers after it, deprecated models last
                .OrderBy(x => x.Score >= 10 ? 1 : 0)
                .ThenBy(x => x.Item.Manufacturer == "Visual Components" ? 0 : 1)
                .ThenBy(x => IsAdjustableModel(x.Item.Name) ? 0 : 1)
                .ThenBy(x => x.Score)
                .ThenBy(x => x.Item.Name.Length).ThenBy(x => x.Item.Name)
                .ToList();

            var arr = new JArray();
            foreach (var h in hits.Take(limit))
            {
                var o = new JObject
                {
                    ["name"] = h.Item.Name, ["manufacturer"] = h.Item.Manufacturer, ["category"] = h.Item.Category,
                    ["kind"] = h.Item.Kind, ["path"] = h.Item.Path
                };
                if (h.Item.Manufacturer == "Visual Components" && IsAdjustableModel(h.Item.Name)) o["adjustable"] = true;
                arr.Add(o);
            }
            var res = new JObject { ["total_hits"] = hits.Count, ["shown"] = arr.Count, ["results"] = arr };
            if (arr.OfType<JObject>().Any(o => o["adjustable"] != null))
                res["note"] = "Prefer Visual Components models, above all the generic and parametric ones (adjustable: true): their size " +
                              "is set with parameters (e.g. Generic Articulated Robot: Reach; Generic Cobot: link lengths; Parametric " +
                              "Suction Cup Gripper: number and distance of cups). vc_get_component lists the parameters after loading. " +
                              "Use a manufacturer's model only when it is asked for.";
            return ToolResult.FromJson(res);
        }

        private static bool IsAdjustableModel(string name)
        {
            return name.IndexOf("Generic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Parametric", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ---------------------------------------------------------------- Simulation run

        /// <summary>
        /// Records what happens during vc_simulation_run. The event handlers of VC may run on the simulation thread,
        /// so they only record here (under a lock) and never wait for the UI thread.
        /// </summary>
        private class SimRunMonitor
        {
            private const int MaxEntries = 50;
            private readonly object sync = new object();
            private readonly Dictionary<string, PairHits> collisions = new Dictionary<string, PairHits>();
            private readonly Dictionary<string, JObject> jointLimits = new Dictionary<string, JObject>();
            private int collisionEvents, ignoredHits, hiddenHits;
            private volatile bool hasCollision;

            /// <summary>Contacts of one pair (component pair or part pair): hits and the time ranges of contact.</summary>
            private class Hits
            {
                public double First = double.NaN;
                public int Count;
                public bool Open, SeenInTest;
                public readonly List<double[]> Intervals = new List<double[]>();

                public void Add(double time)
                {
                    Count++;
                    SeenInTest = true;
                    if (double.IsNaN(time)) return;
                    if (double.IsNaN(First) || time < First) First = time;
                    double[] last = Intervals.Count > 0 ? Intervals[Intervals.Count - 1] : null;
                    if (Open && last != null) last[1] = Math.Max(last[1], time);
                    else if (Intervals.Count < 20) Intervals.Add(new[] { time, time });
                    Open = true;
                }

                public void TestDone()
                {
                    if (!SeenInTest) Open = false;
                    SeenInTest = false;
                }

                public JArray Ranges()
                {
                    return new JArray(Intervals.Select(i => Seconds(i[0]) + (i[1] > i[0] ? "-" + Seconds(i[1]) : "")));
                }
            }

            /// <summary>All contacts of one component pair, and per part pair its own time ranges (a contact at the start
            /// pose and another one later are otherwise mixed up).</summary>
            private class PairHits : Hits
            {
                public readonly Dictionary<string, Hits> Parts = new Dictionary<string, Hits>();
            }

            public bool HasCollision { get { return hasCollision; } }

            /// <summary>Number of collision events raised by VC (hits of the fallback check not counted).</summary>
            public int CollisionEvents { get { lock (sync) return collisionEvents; } }

            public bool HasJointLimits { get { lock (sync) return jointLimits.Count > 0; } }

            public void CountIgnored(bool hidden)
            {
                lock (sync) { if (hidden) hiddenHits++; else ignoredHits++; }
            }

            public void AddCollision(string pair, string parts, double time, bool fromEvent)
            {
                lock (sync)
                {
                    if (fromEvent) collisionEvents++;
                    PairHits p;
                    if (!collisions.TryGetValue(pair, out p))
                    {
                        if (collisions.Count >= MaxEntries) { hasCollision = true; return; }
                        p = new PairHits();
                        collisions[pair] = p;
                    }
                    // the component pair's ranges and, separately, those of each part pair
                    p.Add(time);
                    if (!string.IsNullOrEmpty(parts))
                    {
                        Hits h;
                        if (!p.Parts.TryGetValue(parts, out h) && p.Parts.Count < 8) p.Parts[parts] = h = new Hits();
                        if (h != null) h.Add(time);
                    }
                    hasCollision = true;
                }
            }

            /// <summary>Called after each check: contacts not seen in it end (their time range is closed).</summary>
            public void TestDone()
            {
                lock (sync)
                {
                    foreach (PairHits p in collisions.Values)
                    {
                        p.TestDone();
                        foreach (Hits h in p.Parts.Values) h.TestDone();
                    }
                }
            }

            /// <summary>The earliest collision as text, e.g. "Robot <-> Table (first at t=1.25 s)".</summary>
            public string FirstCollision()
            {
                lock (sync)
                {
                    if (collisions.Count == 0) return "";
                    var first = collisions.OrderBy(c => double.IsNaN(c.Value.First) ? double.MaxValue : c.Value.First).First();
                    var part = first.Value.Parts.OrderBy(x => double.IsNaN(x.Value.First) ? double.MaxValue : x.Value.First).FirstOrDefault();
                    return first.Key + " (first at t=" + Seconds(first.Value.First) + " s" + (part.Key != null ? ", " + part.Key : "") + ")";
                }
            }

            /// <summary>One entry per component pair: parts in contact, time ranges, number of hits.</summary>
            public JArray CollisionList()
            {
                lock (sync)
                {
                    return new JArray(collisions.OrderBy(c => double.IsNaN(c.Value.First) ? double.MaxValue : c.Value.First).Select(c => new JObject
                    {
                        ["pair"] = c.Key,
                        ["first_at_s"] = double.IsNaN(c.Value.First) ? null : (JToken)Math.Round(c.Value.First, 3),
                        ["time_ranges_s"] = c.Value.Ranges(),
                        ["parts"] = new JArray(c.Value.Parts.OrderBy(x => double.IsNaN(x.Value.First) ? double.MaxValue : x.Value.First).Select(x => new JObject
                        {
                            ["parts"] = x.Key,
                            ["time_ranges_s"] = x.Value.Ranges(),
                            ["hits"] = x.Value.Count
                        })),
                        ["hits"] = c.Value.Count
                    }));
                }
            }

            public int IgnoredHits { get { lock (sync) return ignoredHits; } }
            public int HiddenHits { get { lock (sync) return hiddenHits; } }

            public void AddJointLimit(string component, string joint, string test, double value, double limit, double time)
            {
                string key = component + "|" + joint + "|" + test;
                lock (sync)
                {
                    JObject o;
                    if (jointLimits.TryGetValue(key, out o))
                    {
                        o["count"] = (int)o["count"] + 1;
                        return;
                    }
                    if (jointLimits.Count >= MaxEntries) return;
                    jointLimits[key] = new JObject
                    {
                        ["component"] = component, ["joint"] = joint, ["test"] = test,
                        ["value"] = R(value), ["limit"] = R(limit),
                        ["first_at_s"] = double.IsNaN(time) ? null : (JToken)R(time), ["count"] = 1
                    };
                }
            }

            public JArray JointLimitList()
            {
                lock (sync) return new JArray(jointLimits.Values.Select(o => o.DeepClone()));
            }
        }

        /// <summary>True while the fallback collision check runs on this thread (events raised by it are not counted twice).</summary>
        [ThreadStatic] private static bool inCollisionTest;

        private static string Seconds(double time)
        {
            return double.IsNaN(time) ? "?" : Math.Round(time, 4).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Component, node and feature name of one side of a collision record.</summary>
        private static string[] CollisionSide(ISimNode node, IFeature feature)
        {
            string comp = "?", nodeName = "", feat = "";
            try { if (node != null && node.Component != null) comp = node.Component.Name; } catch (Exception) { }
            try { if (node != null && !node.IsComponentRoot) nodeName = node.Name; } catch (Exception) { }
            try { if (feature != null) feat = feature.Name; } catch (Exception) { }
            return new[] { comp, nodeName, feat };
        }

        private static string SideText(string[] s)
        {
            string detail = string.Join("/", new[] { s[1], s[2] }.Where(x => !string.IsNullOrEmpty(x)));
            return detail.Length > 0 ? s[0] + "/" + detail : s[0];
        }

        /// <summary>
        /// True if the geometry of this side is hidden: geometry set invisible, a node of the hierarchy hidden or
        /// a feature (or one of its parents) with Visible = false. VC's IgnoreInvisible does not cover all of these.
        /// </summary>
        private static bool CollisionSideHidden(ISimNode node, IFeature feature, IGeometrySet set)
        {
            try
            {
                if (set != null && !set.IsVisible) return true;
                for (IFeature f = feature; f != null; f = f.Parent)
                {
                    IProperty p = f.GetProperty("Visible");
                    if (p != null && p.Value is bool && !(bool)p.Value) return true;
                }
                for (ISimNode n = node; n != null && !n.IsWorldRootNode; n = n.Parent)
                {
                    if (!n.NodeVisible) return true;
                    if (n.IsComponentRoot) break;
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        /// <summary>
        /// Ignore rules for the collision check: "A <-> B" (or "A|B") ignores contacts between A and B, a single name
        /// ignores every contact of it. A name matches a component, a node, a feature, "Component/Node" or "Component/Feature"; "*" matches all.
        /// </summary>
        private static List<string[]> ParseCollisionIgnore(JArray list)
        {
            var rules = new List<string[]>();
            if (list == null) return rules;
            foreach (JToken t in list)
            {
                string s = (t.ToString() ?? "").Trim();
                if (s.Length == 0) continue;
                string[] parts = s.Split(new[] { "<->", "|" }, StringSplitOptions.None).Select(x => x.Trim()).ToArray();
                rules.Add(parts.Length >= 2 ? new[] { parts[0], parts[1] } : new[] { parts[0] });
            }
            return rules;
        }

        private static bool SideMatches(string spec, string[] side)
        {
            if (spec == "*") return true;
            Func<string, bool> eq = x => !string.IsNullOrEmpty(x) && string.Equals(spec, x, StringComparison.OrdinalIgnoreCase);
            return eq(side[0]) || eq(side[1]) || eq(side[2]) ||
                   (side[1].Length > 0 && eq(side[0] + "/" + side[1])) || (side[2].Length > 0 && eq(side[0] + "/" + side[2]));
        }

        private static bool CollisionIgnored(List<string[]> rules, string[] a, string[] b)
        {
            foreach (string[] r in rules)
            {
                if (r.Length == 1 ? SideMatches(r[0], a) || SideMatches(r[0], b)
                                  : (SideMatches(r[0], a) && SideMatches(r[1], b)) || (SideMatches(r[0], b) && SideMatches(r[1], a)))
                    return true;
            }
            return false;
        }

        /// <summary>Records one collision record, unless hidden geometry or an ignore rule is involved.</summary>
        private static void RecordCollision(SimRunMonitor monitor, List<string[]> ignore, ICollisionRecord r, double time, bool fromEvent)
        {
            if (CollisionSideHidden(r.NodeA, r.FeatureA, r.GeometrySetA) || CollisionSideHidden(r.NodeB, r.FeatureB, r.GeometrySetB))
            {
                monitor.CountIgnored(true);
                return;
            }
            string[] a = CollisionSide(r.NodeA, r.FeatureA), b = CollisionSide(r.NodeB, r.FeatureB);
            if (CollisionIgnored(ignore, a, b))
            {
                monitor.CountIgnored(false);
                return;
            }
            monitor.AddCollision(a[0] + " <-> " + b[0], SideText(a) + " <-> " + SideText(b), time, fromEvent);
        }

        /// <summary>Simulation time without throwing (event handlers on the simulation thread).</summary>
        private static double SafeElapsed(ISimulation simulation)
        {
            try
            {
                return simulation != null ? simulation.Elapsed : double.NaN;
            }
            catch (Exception)
            {
                return double.NaN;
            }
        }

        // The status bar of VC (IApplicationStatusService). UpdateProgressBar takes a fraction 0..1 (VC shows it as percent);
        // the value 2 (= 200 %) is what VC itself uses to hide the bar and show "Ready". The text goes through VC's
        // localization, so it is set only once per run; updates change only the percentage. UI thread only.

        private static void StatusBarStart(string text)
        {
            try { IoC.Get<IApplicationStatusService>().UpdateProgressBar(text, 0); } catch (Exception) { }
        }

        private static void StatusBarProgress(double fraction)
        {
            if (double.IsNaN(fraction)) return;
            try { IoC.Get<IApplicationStatusService>().ProgressPercentage = Math.Round(Math.Max(0, Math.Min(1, fraction)) * 100); } catch (Exception) { }
        }

        private static void StatusBarDone()
        {
            try { IoC.Get<IApplicationStatusService>().UpdateProgressBar("ProgressBarStatus_Ready", 2); } catch (Exception) { }
        }

        private static ToolResult SimulationRun(JObject a, int timeout)
        {
            return SimulationRunCore(a, timeout, null);
        }

        /// <summary>The blocking run; motionLog (vc_robot_motion_log) records the robots' joints during it.</summary>
        private static ToolResult SimulationRunCore(JObject a, int timeout, IRunObserver motionLog)
        {
            if (motionLog == null && Bool(a, "background")) return StartBackgroundRun(a, timeout);
            lock (BackgroundSync)
            {
                if (backgroundRun != null && backgroundRun.State == "running")
                    throw new ArgumentException("A background run is active (" + backgroundRun.Id + "); wait for it (vc_simulation_status) or stop it first.");
            }
            double? duration = Num(a, "duration_s");
            double? until = Num(a, "until_s");
            if (!duration.HasValue && !until.HasValue) throw new ArgumentException("Please specify duration_s or until_s.");
            bool reset = Bool(a, "reset");
            string video = Str(a, "record_video");
            string pdf = Str(a, "record_pdf");
            bool recording = !string.IsNullOrEmpty(video) || !string.IsNullOrEmpty(pdf);
            bool stopOnCollision = Bool(a, "stop_on_collision");
            bool detectCollisions = stopOnCollision || Bool(a, "detect_collisions");
            double speed = Math.Max(0.01, Math.Min(1000, Num(a, "speed_factor") ?? (recording ? 1 : detectCollisions ? 5 : 20)));
            double? warmup = Num(a, "warmup_s");
            int requestedWait = (int)(Num(a, "max_wait_s") ?? MaxBlockingWait);
            int maxWait = Math.Max(1, Math.Min(MaxBlockingWait, requestedWait));
            ToolProgress progress = ToolProgress.Current;

            var monitor = new SimRunMonitor();
            CollisionCheck collisions = null;
            ISimWorld world = null;
            ISimulation simulation = null;
            JointLimitWatch jointWatch = null;
            ThroughputLog warmupCounts = null;
            bool speedChanged = false, runStarted = false;
            RunExtras extras = null;
            double? previousWarmup = null;

            double target = 0, startTime = 0;
            int messageCount = 0;
            double previousSpeed = 1, previousRunTime = 86400;
            var notes = new List<string>();
            JObject result = null;
            var watch = new Stopwatch();

            try
            {
                VcDispatcher.Invoke(() =>
                {
                    ISimulationService sim = IoC.Get<ISimulationService>();
                    IApplication app = App;
                    if (reset)
                    {
                        ResetSimulationIfNeeded();
                        string lost = TakeLostChangesWarning();
                        if (lost != null) notes.Add(lost);
                    }
                    simulation = app.Simulation;
                    world = World;
                    startTime = simulation.Elapsed;
                    target = until ?? (startTime + duration.Value);
                    if (target <= startTime)
                        throw new ArgumentException("The simulation time is already " + R(startTime) + " s; until_s must be greater (or use reset=true).");

                    messageCount = IoC.Get<IMessageService>().Messages.Count;
                    previousSpeed = sim.SpeedFactor;
                    previousRunTime = simulation.RunTime;
                    if (sim.IsSimulationRunning) sim.PauseSimulation();
                    sim.SpeedFactor = speed;
                    speedChanged = true;
                    if (warmup.HasValue)
                    {
                        previousWarmup = simulation.WarmupTime;
                        simulation.WarmupTime = Math.Max(0, warmup.Value);
                        // VC's part counters keep counting from t=0: count the products after the warm-up ourselves
                        warmupCounts = ThroughputLog.Create(world, null, Math.Max(0, warmup.Value), true, false);
                        warmupCounts.Start(simulation);
                    }

                    // VC raises an event when a joint limit test fails; an acceptance run (detect_collisions) switches the value test on
                    jointWatch = JointLimitWatch.Start(simulation, monitor, detectCollisions);
                    motionLog?.Start(simulation);

                    if (detectCollisions)
                        collisions = CollisionCheck.Setup(a, world, simulation, monitor, notes, stopOnCollision);

                    extras = StartRunExtras(a);
                    StatusBarStart("MCP: simulation run to t=" + Seconds(target) + " s");
                    StartSimulation(target);
                    runStarted = true;
                    return true;
                }, timeout);

                watch.Start();
                string stopReason = "Target time reached";
                double lastReport = double.NegativeInfinity;
                try
                {
                    while (true)
                    {
                        VcDispatcher.Sleep(100);
                        double elapsed = 0;
                        bool report = watch.Elapsed.TotalSeconds - lastReport >= 1.0;
                        bool running = VcDispatcher.Invoke(() =>
                        {
                            elapsed = simulation.Elapsed;
                            collisions?.Test(elapsed);
                            if (report) StatusBarProgress((elapsed - startTime) / (target - startTime));
                            return IoC.Get<ISimulationService>().IsSimulationRunning;
                        }, timeout);
                        if (report)
                        {
                            lastReport = watch.Elapsed.TotalSeconds;
                            progress.Report(elapsed - startTime, target - startTime,
                                "Simulation time " + Seconds(Math.Round(elapsed, 1)) + " s of " + Seconds(target) + " s");
                        }
                        if (elapsed >= target - 0.05) break;
                        if (stopOnCollision && monitor.HasCollision)
                        {
                            stopReason = "Stopped at the first collision (stop_on_collision): " + monitor.FirstCollision();
                            break;
                        }
                        if (!running && watch.Elapsed.TotalSeconds > 1.5)
                        {
                            stopReason = VcDispatcher.Invoke(() => StopCause(simulation, monitor, messageCount), timeout);
                            break;
                        }
                        if (watch.Elapsed.TotalSeconds > maxWait)
                        {
                            stopReason = "Maximum waiting time of " + maxWait + " s reached; the simulation is paused and can be continued " +
                                         "(vc_simulation_run without reset). For long runs use background=true." +
                                         (requestedWait > MaxBlockingWait ? " (max_wait_s is limited to " + MaxBlockingWait + " s because MCP clients give up after about 140 s.)" : "");
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    stopReason = "Cancelled by the user or the client";
                }

                result = VcDispatcher.Invoke(() =>
                {
                    ISimulationService sim = IoC.Get<ISimulationService>();
                    if (sim.IsSimulationRunning) sim.PauseSimulation();
                    double end = simulation.Elapsed;
                    collisions?.Test(end);
                    var r = new JObject
                    {
                        ["stopped_because"] = stopReason,
                        ["simulation_time_s"] = R(end),
                        ["simulated_s"] = R(end - startTime),
                        ["real_time_s"] = Math.Round(watch.Elapsed.TotalSeconds, 1)
                    };
                    if (warmup.HasValue) r["warmup_s"] = simulation.WarmupTime;
                    StopRunExtras(extras, r);
                    r["new_messages"] = RunMessages(a, messageCount, notes);
                    if (collisions != null) collisions.Report(r, notes);
                    ReportJointLimits(r, monitor, jointWatch, detectCollisions, notes);
                    motionLog?.Report(r);
                    warmupCounts?.Report(r);
                    if (notes.Count > 0) r["notes"] = new JArray(notes);
                    try
                    {
                        r["statistics"] = PythonRunner.Call("statistics", new JObject())["statistics"];
                    }
                    catch (Exception ex)
                    {
                        r["statistics_error"] = ex.Message;
                    }
                    return r;
                }, timeout);
            }
            finally
            {
                // Always (also after an error or timeout): restore the settings and remove the temporary detectors
                try
                {
                    VcDispatcher.Invoke(() =>
                    {
                        ISimulationService sim = IoC.Get<ISimulationService>();
                        if (runStarted && sim.IsSimulationRunning) sim.PauseSimulation();
                        StopRunExtras(extras, null);
                        if (simulation != null)
                        {
                            jointWatch?.Stop();
                            motionLog?.Stop();
                            warmupCounts?.Stop();
                            if (previousWarmup.HasValue) simulation.WarmupTime = previousWarmup.Value;
                            if (speedChanged) sim.SpeedFactor = previousSpeed;
                            if (runStarted)
                                simulation.RunTime = previousRunTime > simulation.Elapsed + 1 ? previousRunTime : simulation.Elapsed + 86400;
                        }
                        collisions?.Dispose();
                        if (runStarted) StatusBarDone();
                        return true;
                    }, timeout);
                }
                catch (Exception)
                {
                }
            }

            return ToolResult.FromJson(result);
        }

        private static bool IsAttachedTo(ISimComponent component, ISimComponent parent)
        {
            ISimNode n = component.RootNode != null ? component.RootNode.Parent : null;
            for (int guard = 0; n != null && guard < 200; guard++)
            {
                if (n.Component == parent) return true;
                n = n.Parent;
            }
            return false;
        }

        // ---------------------------------------------------------------- Simulation settings (extension)

        /// <summary>
        /// Called once by McpHandler with the complete tool list. Extends vc_simulation_settings (defined in VcTools.More.cs)
        /// with the time mode and the joint limit tests; the original handler keeps doing the rest.
        /// </summary>
        internal static void ExtendTools(List<McpTool> tools)
        {
            McpTool settings = tools.FirstOrDefault(t => t.Name == "vc_simulation_settings");
            JObject props = settings != null && settings.InputSchema != null ? settings.InputSchema["properties"] as JObject : null;
            if (settings == null || settings.Handler == null || props == null || props["time_mode"] != null) return;

            JObject extra = (JObject)Schema(
                Prop("time_mode", "string", "Simulation time mode of VC: real_time or virtual_time (as in VC's simulation settings)",
                     false, "real_time", "virtual_time"),
                Prop("joint_limit_tests", "array", "Joint limit tests during the simulation, any of: value, speed, acceleration, singularity. " +
                                                   "[] switches them off. vc_simulation_run reports the exceeded limits."),
                Prop("joint_limit_actions", "array", "What VC itself does when a joint limit is exceeded, any of: highlight, stop, message. [] = nothing."),
                Prop("joint_limit_test_interval_s", "number", "Interval of the joint limit tests in seconds of simulation time"))["properties"];
            foreach (JProperty p in extra.Properties()) props[p.Name] = p.Value.DeepClone();
            settings.Description =
                "Reads or sets simulation settings: warm-up time, run time (automatic stop), repeat, statistics interval, " +
                "time mode (real time / virtual time) and joint limit tests. Without parameters: read only.";

            Func<JObject, ToolResult> original = settings.Handler;
            settings.Handler = a =>
            {
                ApplySimulationSettings(a);
                ToolResult r = original(a);
                return AddSimulationSettings(r);
            };
        }

        private static readonly Dictionary<string, JointLimitTests> JointTestNames = new Dictionary<string, JointLimitTests>
        {
            { "value", JointLimitTests.Value }, { "speed", JointLimitTests.Speed },
            { "acceleration", JointLimitTests.Acceleration }, { "singularity", JointLimitTests.Singularity },
            { "none", JointLimitTests.None }
        };

        private static readonly Dictionary<string, JointLimitTestSettings> JointActionNames = new Dictionary<string, JointLimitTestSettings>
        {
            { "highlight", JointLimitTestSettings.NodeHighlight }, { "stop", JointLimitTestSettings.StopAtLimit },
            { "message", JointLimitTestSettings.MessagePanelOutput }, { "none", JointLimitTestSettings.None }
        };

        private static void ApplySimulationSettings(JObject a)
        {
            ISimulation sim = App.Simulation;
            string mode = Str(a, "time_mode");
            if (!string.IsNullOrEmpty(mode)) SetTimeMode(ParseTimeMode(mode));
            // VC keeps joint limit tests only while an action is set (tests without an action read back as none):
            // actions first, and 'message' when tests are switched on without any action
            if (a["joint_limit_actions"] != null && a["joint_limit_actions"].Type != JTokenType.Null)
                sim.JointLimitTestSettings = (JointLimitTestSettings)ParseFlags(a["joint_limit_actions"], JointActionNames.ToDictionary(p => p.Key, p => (int)p.Value), "joint_limit_actions");
            if (a["joint_limit_tests"] != null && a["joint_limit_tests"].Type != JTokenType.Null)
            {
                var tests = (JointLimitTests)ParseFlags(a["joint_limit_tests"], JointTestNames.ToDictionary(p => p.Key, p => (int)p.Value), "joint_limit_tests");
                if (tests != JointLimitTests.None && sim.JointLimitTestSettings == JointLimitTestSettings.None)
                    sim.JointLimitTestSettings = JointLimitTestSettings.MessagePanelOutput;
                sim.JointLimitTests = tests;
            }
            double? interval = Num(a, "joint_limit_test_interval_s");
            if (interval.HasValue) sim.JointLimitTestInterval = Math.Max(0.001, interval.Value);
        }

        private static ToolResult AddSimulationSettings(ToolResult r)
        {
            try
            {
                JObject o = JObject.Parse((string)r.Content[0]["text"]);
                ISimulation sim = App.Simulation;
                o["time_mode"] = sim.TimeMode == SimulationTimeMode.VirtualTime ? "virtual_time" : "real_time";
                o["joint_limit_tests"] = new JArray(JointTestNames.Where(p => p.Value != JointLimitTests.None && (sim.JointLimitTests & p.Value) != 0).Select(p => p.Key));
                o["joint_limit_actions"] = new JArray(JointActionNames.Where(p => p.Value != JointLimitTestSettings.None && (sim.JointLimitTestSettings & p.Value) != 0).Select(p => p.Key));
                o["joint_limit_test_interval_s"] = sim.JointLimitTestInterval;
                return ToolResult.FromJson(o);
            }
            catch (Exception)
            {
                return r;
            }
        }

        private static SimulationTimeMode ParseTimeMode(string value)
        {
            switch (value.Replace("_", "").Replace(" ", "").ToLowerInvariant())
            {
                case "realtime":
                case "real":
                    return SimulationTimeMode.RealTime;
                case "virtualtime":
                case "virtual":
                    return SimulationTimeMode.VirtualTime;
                default:
                    throw new ArgumentException("Unknown time_mode '" + value + "'. Allowed: real_time, virtual_time.");
            }
        }

        /// <summary>
        /// Sets the time mode the way the simulation settings of VC do it (ISimulationSettingViewModel.SimulationMode:
        /// ISimulationService.SetSimulationMode, ISimulation.TimeMode, user configuration, display). If the view model is not
        /// available, the two documented calls are made directly. Throws if VC has no licence for the simulation settings API.
        /// </summary>
        private static void SetTimeMode(SimulationTimeMode mode)
        {
            ISimulation sim = App.Simulation;
            try
            {
                IoC.Get<ISimulationSettingViewModel>().SimulationMode = mode;
            }
            catch (Exception)
            {
                // Fall through to the direct calls (they report a licence problem themselves)
            }
            if (sim.TimeMode != mode)
            {
                IoC.Get<ISimulationService>().SetSimulationMode(mode, false);
                sim.TimeMode = mode;
            }
        }

        /// <summary>Flags from a list of names (array or comma-separated text); [] / "none" = 0.</summary>
        private static int ParseFlags(JToken value, Dictionary<string, int> names, string parameter)
        {
            IEnumerable<string> items = value is JArray arr
                ? arr.Select(t => t.ToString())
                : value.ToString().Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int flags = 0;
            foreach (string item in items)
            {
                int f;
                if (!names.TryGetValue(item.Trim().ToLowerInvariant(), out f))
                    throw new ArgumentException("Unknown value '" + item + "' for " + parameter + ". Allowed: " + string.Join(", ", names.Keys));
                flags |= f;
            }
            return flags;
        }

        // ---------------------------------------------------------------- Camera, selection, undo

        private static ToolResult Camera(JObject a)
        {
            IApplication app = App;
            IWindow3D window = app.ActiveWindow ?? app.MainWindow;
            if (window == null || window.Camera == null) throw new InvalidOperationException("No 3D view available.");
            ICamera cam = window.Camera;
            var done = new List<string>();

            if (a["orthographic"] != null)
            {
                cam.IsOrthographic = Bool(a, "orthographic");
                done.Add(cam.IsOrthographic ? "orthographic projection" : "perspective");
            }

            string view = (Str(a, "view") ?? "").ToLowerInvariant();
            switch (view)
            {
                case "": break;
                case "front": cam.ViewFront(); break;
                case "back": cam.ViewBack(); break;
                case "left": cam.ViewLeft(); break;
                case "right": cam.ViewRight(); break;
                case "top": cam.ViewTop(); break;
                case "bottom": cam.ViewBottom(); break;
                default: throw new ArgumentException("Unknown view '" + view + "'. Allowed: front, back, left, right, top, bottom.");
            }
            if (view.Length > 0) done.Add("view " + view);

            double? pan = Num(a, "pan"), tilt = Num(a, "tilt"), elevation = Num(a, "elevation");
            if (pan.HasValue) { cam.SetPanValue(pan.Value, true); done.Add("pan " + pan.Value); }
            if (elevation.HasValue) tilt = -elevation.Value;      // VC: negative tilt = looking down from above
            if (tilt.HasValue) { cam.SetTiltValue(tilt.Value, true); done.Add("elevation " + (-tilt.Value) + " (tilt " + tilt.Value + ")"); }

            JArray focus = a["focus"] as JArray;
            List<ISimComponent> frame = null;
            double margin = Num(a, "margin") ?? 1.1;
            JArray target = a["target"] as JArray;
            double? distance = Num(a, "distance");
            if (focus != null && focus.Any(n => n.ToString().Contains("/")))
            {
                // parts of components (nodes, features): frame their world box
                Vector3? lo = null, hi = null;
                foreach (JToken n in focus)
                {
                    Vector3 l, h;
                    PartBounds(n.ToString(), out l, out h);
                    lo = lo == null ? l : new Vector3(Math.Min(lo.Value.X, l.X), Math.Min(lo.Value.Y, l.Y), Math.Min(lo.Value.Z, l.Z));
                    hi = hi == null ? h : new Vector3(Math.Max(hi.Value.X, h.X), Math.Max(hi.Value.Y, h.Y), Math.Max(hi.Value.Z, h.Z));
                }
                FitBox(cam, lo.Value, hi.Value, margin);
                done.Add("focus on " + string.Join(", ", focus.Select(n => n.ToString())) + " (box " +
                         R(hi.Value.X - lo.Value.X) + " x " + R(hi.Value.Y - lo.Value.Y) + " x " + R(hi.Value.Z - lo.Value.Z) + " mm)");
            }
            else if (focus != null && focus.Count > 0)
            {
                frame = focus.Select(n => FindComponent(n.ToString())).ToList();
                done.Add("focus on " + string.Join(", ", frame.Select(o => o.Name)));
            }
            else if (target == null && (Bool(a, "fill") || view.Length > 0))
            {
                // FillWorld also counts hidden components (controllers, process helpers), so the layout is off-centre
                frame = World.Components.Where(IsVisibleComponent).ToList();
                done.Add("visible components fitted (" + frame.Count + ")");
            }
            if (frame != null)
            {
                if (frame.Count == 0) cam.FillWorld();
                else if (!FitCamera(cam, frame, margin)) cam.ChangeFocus(frame.Cast<IVisualObject>().ToList());
            }
            if (target != null)
            {
                if (target.Count != 3) throw new ArgumentException("target needs [x, y, z] in mm (world coordinates).");
                cam.CenterOfInterest = new Vector3((double)target[0], (double)target[1], (double)target[2]);
                done.Add("target " + string.Join(", ", target.Select(v => R((double)v))));
            }
            if (distance.HasValue)
            {
                if (distance.Value <= 0) throw new ArgumentException("distance must be > 0 mm.");
                cam.GazeLength = distance.Value;
                done.Add("distance " + R(distance.Value) + " mm");
            }

            cam.Update();
            window.Render();
            Vector3 coi = cam.CenterOfInterest;
            done.Add("target now " + R(coi.X) + ", " + R(coi.Y) + ", " + R(coi.Z) + ", distance " + R(cam.GazeLength) + " mm, pan " + R(cam.PanValue));
            double elev = -cam.TiltValue;
            done.Add("camera " + (elev >= 0 ? "above" : "BELOW") + " the floor plane, elevation " + Math.Round(elev, 1) + " deg");
            return ToolResult.FromText(done.Count == 0 ? "No change (no parameters given)." : string.Join("; ", done));
        }

        /// <summary>
        /// Frames the components tightly: centre of interest = centre of their world box, distance so that the box's
        /// bounding sphere fits the narrower field of view (times margin). VC's ChangeFocus leaves much empty floor.
        /// </summary>
        private static bool FitCamera(ICamera cam, List<ISimComponent> components, double margin)
        {
            try
            {
                double[] lo, hi;
                if (!VisibleBounds(components, out lo, out hi)) return false;
                var center = new Vector3((lo[0] + hi[0]) / 2, (lo[1] + hi[1]) / 2, (lo[2] + hi[2]) / 2);
                double dx = hi[0] - lo[0], dy = hi[1] - lo[1], dz = hi[2] - lo[2];
                double radius = 0.5 * Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (radius < 1) return false;
                if (cam.IsOrthographic) return false;       // VC's own fitting (the width cannot be set)
                cam.CenterOfInterest = center;
                {
                    double fovY = cam.FieldOfViewY;
                    if (fovY > Math.PI) fovY *= Math.PI / 180.0;     // degrees or radians
                    double fovX = 2 * Math.Atan(Math.Tan(fovY / 2) * Math.Max(0.1, cam.AspectRatio));
                    double half = Math.Min(fovY, fovX) / 2;
                    // the sphere is conservative for flat cells; 0.8 of it fits the box well from usual angles
                    cam.GazeLength = 0.8 * radius * margin / Math.Sin(half);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// World box of what is actually drawn: visible nodes and visible features only (hidden features, nodes and
        /// geometry parked below the floor do not count; annotations never do). Flat floor markings are left out when
        /// other components exist, so a large floor plate does not shrink the cell in the picture.
        /// </summary>
        private static bool VisibleBounds(List<ISimComponent> components, out double[] lo, out double[] hi)
        {
            var boxes = new List<double[][]>();
            foreach (ISimComponent c in components)
            {
                double[] l, h;
                if (VisibleBox(c, out l, out h)) boxes.Add(new[] { l, h });
            }
            lo = hi = null;
            if (boxes.Count == 0) return false;
            // parked below the floor (fully under z = -1 mm) only counts if nothing else is there
            List<double[][]> used = boxes.Where(b => b[1][2] > -1).ToList();
            if (used.Count == 0) used = boxes;
            List<double[][]> solid = used.Where(b => b[1][2] - b[0][2] >= 30).ToList();
            if (solid.Count > 0) used = solid;
            lo = new[] { used.Min(b => b[0][0]), used.Min(b => b[0][1]), used.Min(b => b[0][2]) };
            hi = new[] { used.Max(b => b[1][0]), used.Max(b => b[1][1]), used.Max(b => b[1][2]) };
            return true;
        }

        private static bool FeatureVisible(IFeature f)
        {
            try
            {
                IProperty p = f.GetProperty("Visible");
                return !(p != null && p.Value is bool && !(bool)p.Value);
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>World box of the visible geometry of one component (its own nodes, not attached components).</summary>
        private static bool VisibleBox(ISimComponent comp, out double[] lo, out double[] hi)
        {
            double[] l = { double.MaxValue, double.MaxValue, double.MaxValue }, h = { double.MinValue, double.MinValue, double.MinValue };
            bool any = false;
            var allVisible = new Dictionary<IFeature, bool>();
            Func<IFeature, bool> subtreeVisible = null;
            subtreeVisible = f =>
            {
                bool v;
                if (allVisible.TryGetValue(f, out v)) return v;
                v = FeatureVisible(f) && f.Children.Cast<IFeature>().All(ch => subtreeVisible(ch));
                allVisible[f] = v;
                return v;
            };
            Action<ISimNode, IFeature> addBox = (node, f) => { if (AddFeatureBox(node, f, l, h)) any = true; };
            Action<ISimNode, IFeature> visit = null;
            visit = (node, f) =>
            {
                if (!FeatureVisible(f)) return;
                if (subtreeVisible(f)) { addBox(node, f); return; }
                // something below is hidden: take the visible children one by one (geometry is in the leaves)
                foreach (IFeature ch in f.Children) visit(node, ch);
            };
            Action<ISimNode> walk = null;
            walk = n =>
            {
                if (!n.NodeVisible) return;
                if (n.RootFeature != null) visit(n, n.RootFeature);
                foreach (ISimNode ch in n.Children) if (ch.Component == comp) walk(ch);
            };
            try
            {
                if (comp.RootNode != null) walk(comp.RootNode);
            }
            catch (Exception)
            {
                any = false;
            }
            lo = l;
            hi = h;
            return any;
        }

        /// <summary>Centre of interest = box centre, distance so that the box fits the narrower field of view.</summary>
        private static void FitBox(ICamera cam, Vector3 lo, Vector3 hi, double margin)
        {
            cam.CenterOfInterest = new Vector3((lo.X + hi.X) / 2, (lo.Y + hi.Y) / 2, (lo.Z + hi.Z) / 2);
            double dx = hi.X - lo.X, dy = hi.Y - lo.Y, dz = hi.Z - lo.Z;
            double radius = Math.Max(20, 0.5 * Math.Sqrt(dx * dx + dy * dy + dz * dz));
            double fovY = cam.FieldOfViewY;
            if (fovY > Math.PI) fovY *= Math.PI / 180.0;
            double fovX = 2 * Math.Atan(Math.Tan(fovY / 2) * Math.Max(0.1, cam.AspectRatio));
            cam.GazeLength = radius * margin / Math.Sin(Math.Min(fovY, fovX) / 2);
        }

        /// <summary>
        /// World box of a part: "Component/Node", "Component/Feature" or "Component/Node/Feature" (names of the
        /// component's node tree and feature tree). Works for hidden features and primitives too.
        /// </summary>
        private static void PartBounds(string spec, out Vector3 lo, out Vector3 hi)
        {
            string[] parts = spec.Split('/').Select(x => x.Trim()).ToArray();
            ISimComponent comp = FindComponent(parts[0]);
            var nodes = new List<ISimNode>();
            Action<ISimNode> walk = null;
            walk = n => { nodes.Add(n); foreach (ISimNode ch in n.Children) if (ch.Component == comp) walk(ch); };
            walk(comp.RootNode);
            Func<ISimNode, string, IFeature> findFeature = (n, name) =>
            {
                var stack = new Stack<IFeature>();
                if (n.RootFeature != null) stack.Push(n.RootFeature);
                while (stack.Count > 0)
                {
                    IFeature f = stack.Pop();
                    if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) return f;
                    foreach (IFeature ch in f.Children) stack.Push(ch);
                }
                return null;
            };
            ISimNode node = null;
            IFeature feature = null;
            string rest = parts.Length > 1 ? parts[1] : "";
            node = nodes.FirstOrDefault(n => string.Equals(n.Name, rest, StringComparison.OrdinalIgnoreCase));
            if (node != null && parts.Length > 2)
            {
                feature = findFeature(node, parts[2]);
                if (feature == null) throw new ArgumentException("Feature '" + parts[2] + "' not found in node " + node.Name + " of " + comp.Name + ".");
            }
            else if (node == null)
            {
                foreach (ISimNode n in nodes)
                {
                    feature = findFeature(n, rest);
                    if (feature != null) { node = n; break; }
                }
                if (feature == null)
                    throw new ArgumentException("'" + rest + "' is neither a node nor a feature of " + comp.Name + ". Nodes: " +
                                                string.Join(", ", nodes.Select(n => n.Name)));
            }
            if (feature == null) feature = node.RootFeature;
            double[] l = { double.MaxValue, double.MaxValue, double.MaxValue }, h = { double.MinValue, double.MinValue, double.MinValue };
            if (!AddFeatureBox(node, feature, l, h))
                throw new ArgumentException("'" + spec + "' has no geometry (empty bounding box).");
            lo = new Vector3(l[0], l[1], l[2]);
            hi = new Vector3(h[0], h[1], h[2]);
        }

        /// <summary>
        /// Extends the world box l/h by a feature's TotalBoundBox. That box is given in the frame of the feature's PARENT
        /// (it already contains the feature's own position), so it is transformed with the parent's world matrix.
        /// </summary>
        private static bool AddFeatureBox(ISimNode node, IFeature f, double[] l, double[] h)
        {
            Tuple<Vector3, Vector3> box = f.TotalBoundBox;
            if (box == null || box.Item1.X > box.Item2.X || box.Item1.Y > box.Item2.Y || box.Item1.Z > box.Item2.Z) return false;
            if (box.Item1.X == box.Item2.X && box.Item1.Y == box.Item2.Y && box.Item1.Z == box.Item2.Z) return false;
            Matrix m = node.GetFeatureTransformationInWorld(f.Parent ?? f);
            foreach (double x in new[] { box.Item1.X, box.Item2.X })
                foreach (double y in new[] { box.Item1.Y, box.Item2.Y })
                    foreach (double z in new[] { box.Item1.Z, box.Item2.Z })
                    {
                        Vector3 p = Matrix.Transform(m, new Vector3(x, y, z, 1));
                        l[0] = Math.Min(l[0], p.X); l[1] = Math.Min(l[1], p.Y); l[2] = Math.Min(l[2], p.Z);
                        h[0] = Math.Max(h[0], p.X); h[1] = Math.Max(h[1], p.Y); h[2] = Math.Max(h[2], p.Z);
                    }
            return true;
        }

        private static ToolResult Bounds(JObject a)
        {
            // world matrices can be stale after a script moved nodes or set a PositionMatrix: update them first
            try { PythonRunner.Call("sim_update", new JObject()); } catch (Exception) { }
            JArray items = a["items"] as JArray;
            bool all = items == null || items.Count == 0;
            if (all)
                items = new JArray(World.Components.Where(c => c.RootNode == null || c.RootNode.Parent == null ||
                                                               c.RootNode.Parent.IsWorldRootNode || c.RootNode.Parent.Component == null)
                                                   .Select(c => c.Name));
            bool visibleOnly = a["visible"] == null || Bool(a, "visible");
            var list = new JArray();
            foreach (JToken t in items.Take(500))
            {
                string spec = t.ToString();
                double[] lo, hi;
                var o = new JObject { ["item"] = spec };
                if (!all && spec.Contains("/") && TryFindComponent(spec) == null)
                {
                    Vector3 l, h;
                    PartBounds(spec, out l, out h);
                    lo = new[] { l.X, l.Y, l.Z };
                    hi = new[] { h.X, h.Y, h.Z };
                }
                else
                {
                    ISimComponent c = FindComponent(spec);
                    o["item"] = c.Name;
                    if (visibleOnly)
                    {
                        if (!VisibleBox(c, out lo, out hi))
                        {
                            o["empty"] = "no visible geometry";
                            list.Add(o);
                            continue;
                        }
                    }
                    else
                    {
                        JToken b = PythonRunner.Call("visible_bounds", new JObject { ["components"] = new JArray(c.Name) });
                        if (b["min"] == null) { o["empty"] = "no geometry"; list.Add(o); continue; }
                        lo = b["min"].Select(v => (double)v).ToArray();
                        hi = b["max"].Select(v => (double)v).ToArray();
                    }
                }
                o["min"] = new JArray(lo.Select(v => R(v)));
                o["max"] = new JArray(hi.Select(v => R(v)));
                o["size"] = new JArray(Enumerable.Range(0, 3).Select(k => R(hi[k] - lo[k])));
                o["center"] = new JArray(Enumerable.Range(0, 3).Select(k => R((hi[k] + lo[k]) / 2)));
                o["half_diagonal"] = new JArray(Enumerable.Range(0, 3).Select(k => R((hi[k] - lo[k]) / 2)));
                list.Add(o);
            }
            var res = new JObject { ["boxes"] = list, ["note"] = "World coordinates in mm, axis-aligned (a rotated part gives a larger box)." };
            if (all && items.Count > 500) res["truncated"] = "Only the first 500 of " + items.Count + " components; give items for the rest.";
            return ToolResult.FromJson(res);
        }

        private static bool IsVisibleComponent(ISimComponent c)
        {
            try
            {
                IProperty p = c.GetProperty("Visible");
                if (p != null && p.Value is bool && !(bool)p.Value) return false;
                return c.RootNode == null || c.RootNode.Parent == null || !(c.RootNode.Parent.Component != null && !IsVisibleComponent(c.RootNode.Parent.Component));
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static ToolResult Selection(JObject a)
        {
            ISelectionManager selection = App.SelectionManager;
            string action = (Str(a, "action", true) ?? "").ToLowerInvariant();
            switch (action)
            {
                case "clear":
                    selection.Clear();
                    break;
                case "set":
                    JArray names = a["components"] as JArray;
                    if (names == null || names.Count == 0) throw new ArgumentException("Parameter 'components' is missing.");
                    selection.SetSelection(names.Select(n => (object)FindComponent(n.ToString())).ToList(), false);
                    break;
                case "get":
                    break;
                default:
                    throw new ArgumentException("Unknown action '" + action + "'. Allowed: get, set, clear.");
            }

            var arr = new JArray();
            foreach (object item in selection.GetAllSelected())
            {
                INamed named = item as INamed;
                string type = item is ISimComponent ? "component" : item is ISimNode ? "node" : item is IBehavior ? "behavior"
                    : item.GetType().Name;
                var o = new JObject { ["type"] = type, ["name"] = named != null ? named.Name : item.ToString() };
                ISimNode node = item as ISimNode;
                if (node != null && !(item is ISimComponent) && node.Component != null) o["component"] = node.Component.Name;
                arr.Add(o);
            }
            return ToolResult.FromJson(new JObject { ["count"] = arr.Count, ["selected"] = arr });
        }

        private static ToolResult Undo(JObject a)
        {
            string id = Bool(a, "redo") ? "Redo" : "Undo";
            int steps = Math.Max(1, Math.Min(100, (int)(Num(a, "steps") ?? 1)));
            ICommandRegistry registry = IoC.Get<ICommandRegistry>();
            IActionItem item = registry.FindItem(id);
            if (item == null) throw new InvalidOperationException("Command '" + id + "' not found.");
            int done = 0;
            for (int i = 0; i < steps; i++)
            {
                item.EvaluateCanExecute();
                if (!item.CanExecute) break;
                registry.ExecuteAction(id, false, true);
                done++;
            }
            return ToolResult.FromText(done == 0
                ? "Nothing to " + (id == "Undo" ? "undo" : "redo") + "."
                : done + " step(s) " + (id == "Undo" ? "undone" : "redone") + ".");
        }
    }
}
