// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Caliburn.Micro;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// Third expansion stage: layout basics, editing Process Modeling, robot extensions,
    /// CAD import, simulation settings, Connectivity.
    /// </summary>
    public static partial class VcTools
    {
        private static readonly PropDef[] Pose =
        {
            Prop("x", "number", "X in mm"), Prop("y", "number", "Y in mm"), Prop("z", "number", "Z in mm"),
            Prop("rx", "number", "Rotation about X in degrees"), Prop("ry", "number", "Rotation about Y in degrees"),
            Prop("rz", "number", "Rotation about Z in degrees")
        };

        private static PropDef[] With(PropDef[] first, params PropDef[] more)
        {
            return first.Concat(more).ToArray();
        }

        /// <summary>Records the layout changes of a Python tool for undo (see <see cref="UndoHelper.AroundSnapshot"/>).</summary>
        private static McpTool Undoable(McpTool tool, Func<JObject, LayoutSnapshot> prepare)
        {
            if (tool.Handler != null) tool.Handler = UndoHelper.AroundSnapshot(tool.Handler, prepare);
            return tool;
        }

        private static void AddMoreTools(List<McpTool> tools)
        {
            // ---------------------------------------------------------------- Layout

            // vc_clone and vc_attach run in Python; their effects (new components, parent node and position)
            // are recorded in C# so that each call is one undo entry.
            tools.Add(Undoable(LibTool("vc_clone", "clone", false,
                "Clones a component, singly or as a pattern. Linear pattern: count and step dx/dy/dz. " +
                "Circular pattern: count and angle_step (degrees) about the vertical axis through pivot_x/pivot_y. Undoable with vc_undo.",
                Schema(
                    Prop("component", "string", "Name of the template component", true),
                    Prop("count", "integer", "Number of clones (default 1)"),
                    Prop("dx", "number", "Offset per clone in X (mm)"), Prop("dy", "number", "Offset per clone in Y (mm)"),
                    Prop("dz", "number", "Offset per clone in Z (mm)"),
                    Prop("angle_step", "number", "Rotation per clone in degrees (circular pattern)"),
                    Prop("pivot_x", "number", "Pivot point X (mm)"), Prop("pivot_y", "number", "Pivot point Y (mm)"),
                    Prop("name", "string", "Name of the clones (numbered if there are several)"),
                    Prop("shared", "boolean", "true: share the geometry with the template (saves memory)"))),
                a => new LayoutSnapshot(World, true, null, false)));

            tools.Add(Undoable(LibTool("vc_attach", "attach", false,
                "Attaches a component to a node of another one so that it moves along with it (hierarchy), or detaches it again " +
                "(omit parent). The world position is kept, except with snap or a position relative to the node. " +
                "Grippers and tools with a matching interface are better mounted with vc_connect. Undoable with vc_undo.",
                Schema(With(new[]
                {
                    Prop("component", "string", "Component that is attached", true),
                    Prop("parent", "string", "Target component; if omitted: detach (attach to the world)"),
                    Prop("node", "string", "Node in the target component; 'flange' = robot flange; if omitted: root node"),
                    Prop("snap", "boolean", "true: place exactly on the target node")
                }, Pose))),
                a =>
                {
                    ISimComponent c = TryFindComponent(Str(a, "component"));
                    return c == null ? null : new LayoutSnapshot(World, false, new[] { c }, false);
                }));

            tools.Add(LibTool("vc_sublayout", "sublayout", false,
                "Sublayouts (areas of the layout): list, create (creates one and moves components into it), move, delete.",
                Schema(
                    Prop("action", "string", "list | create | move | delete", true, "list", "create", "move", "delete"),
                    Prop("name", "string", "Name of the sublayout"),
                    Prop("components", "array", "Components that are moved into it"),
                    Prop("delete_components", "boolean", "For delete: true also deletes the contained components"))));

            tools.Add(LibTool("vc_save_component", "save_component", false,
                "Saves a component as a separate .vcmx file, e.g. one you modeled yourself, so that it can be loaded later with " +
                "vc_add_component. my_models=true saves it into the eCatalog's 'My Models' folder (optionally a category subfolder) " +
                "with category and description, so vc_catalog_search finds it.",
                Schema(
                    Prop("component", "string", "Name of the component", true),
                    Prop("path", "string", "Target file (.vcmx); not needed with my_models"),
                    Prop("my_models", "boolean", "Save into My Models of the eCatalog"),
                    Prop("category", "string", "Category (component property and subfolder)"),
                    Prop("description", "string", "Description (BOMdescription)"),
                    Prop("file_name", "string", "File name without .vcmx (default: component name)"))));

            tools.Add(LibTool("vc_measure", "measure", true,
                "Measures between two components: distance between the origins, smallest distance between the geometry and whether they touch.",
                Schema(
                    Prop("component_a", "string", "First component", true),
                    Prop("component_b", "string", "Second component", true))));

            tools.Add(LibTool("vc_bom", "bom", true,
                "Bill of materials of the layout: components grouped by BOM name with quantity, optionally as a CSV file.",
                Schema(
                    Prop("include_all", "boolean", "true: also components for which the bill of materials option is off"),
                    Prop("csv_path", "string", "Optional: path of a CSV file"))));

            tools.Add(new McpTool
            {
                Name = "vc_import_cad",
                Description =
                    "Imports a CAD file (e.g. STEP, IGES, STL, DWG, SolidWorks, CATIA) into the layout as new component(s). " +
                    "Uses the import settings saved in VC unless specified otherwise. Undoable with vc_undo.",
                InputSchema = Schema(With(new[]
                {
                    Prop("path", "string", "Path of the CAD file", true),
                    Prop("name", "string", "Name of the new component (if exactly one is created)"),
                    Prop("tessellation", "string", "Tessellation level of detail, e.g. Low, Medium, High"),
                    Prop("structure", "string", "How the CAD tree is mapped (values of the NodeTreeStructure enumeration)"),
                    Prop("analyze_only", "boolean", "true: only report the scope of the file, import nothing")
                }, Pose)),
                Handler = ImportCad
            });

            // ---------------------------------------------------------------- Process Modeling

            tools.Add(LibTool("vc_process_edit", "process_edit", false,
                "Edits the processes of a process component. Actions: list, create, delete, rename, clear, " +
                "add (insert a statement), set (change properties of a statement), delete_statement. " +
                "Statements (short forms): transport_in, transport_out, delay, work, print, if, while, set_property, send_signal, " +
                "wait_signal, create, remove, change_type, attach, detach, python, run_robot_routine, move_joint, set_state, comment, halt " +
                "- or a name from vcExecutor.vcStatementType. The response shows all properties of the statement; " +
                "references (product type, component, signal 'Component.Signal', frame) are passed by name. " +
                "Times and conditions are expressions given as text, e.g. {\"Expression\": \"5\"}.",
                Schema(
                    Prop("component", "string", "Process component", true),
                    Prop("action", "string", "list | create | delete | rename | clear | add | set | delete_statement", true,
                        "list", "create", "delete", "rename", "clear", "add", "set", "delete_statement"),
                    Prop("process", "string", "Name of the process (omit if the component has only one)"),
                    Prop("new_name", "string", "For rename"),
                    Prop("statement", "string", "For add: kind of statement"),
                    Prop("properties", "object", "For add/set: properties of the statement"),
                    Prop("index", "integer", "For add: insert position; for set/delete_statement: affected statement"),
                    Prop("path", "array", "For statements inside If/While blocks: list of [statement index, block index], e.g. [[3,0]]"))));

            tools.Add(LibTool("vc_process_flow", "process_flow", false,
                "Reads or sets the sequence of a flow group: the order of the processes its products pass through. " +
                "steps is a list of process names; a step with alternatives is a list of names. Without steps: read only.",
                Schema(
                    Prop("flow_group", "string", "Flow group (omit if there is only one)"),
                    Prop("steps", "array", "New step sequence, e.g. [\"Feeder\", \"Process #1\", [\"SinkA\", \"SinkB\"]]"))));

            tools.Add(LibTool("vc_transport_link", "transport_link", false,
                "Transport links between process components: list, create, delete. Without a link no product gets from one " +
                "process to the next. controller: 'interpolating' (direct movement, default), 'conveyor' or the name of a " +
                "transport controller component (e.g. Human Transport Controller, Pick And Place Transport Controller). Without " +
                "flow_group the link is created in the flow groups whose flow steps have the source right before the destination " +
                "(set the flow steps first with vc_process_flow); flow_group='*' creates it in all groups. A robot link (Pick And " +
                "Place controller) drives the WHOLE transfer with its ApproachMotion: LIN between stations on different sides of " +
                "the robot runs through the robot, so create robot links with approach_motion=PTP (warnings say so). A conveyor " +
                "link warns when conveyors lie physically between the two processes.",
                Schema(
                    Prop("action", "string", "list | create | delete", true, "list", "create", "delete"),
                    Prop("from", "string", "Source component"),
                    Prop("to", "string", "Target component"),
                    Prop("flow_group", "string", "Flow group (default: the groups whose flow uses this step; '*' = all)"),
                    Prop("controller", "string", "Kind or name of the transport controller"),
                    Prop("transport_time", "number", "Transport time in seconds (interpolating)"),
                    Prop("approach_motion", "string", "Robot link: PTP or LIN for the move to the approach point (= the transfer)", false, "PTP", "LIN"),
                    Prop("approach_mm", "number", "Robot link: approach height above pick and place in mm (e.g. 300)"))));

            tools.Add(LibTool("vc_product_creator", "product_creator", false,
                "Reads or sets what a Process Modeling feeder creates: product type, interval in seconds, quantity.",
                Schema(
                    Prop("component", "string", "Feeder component", true),
                    Prop("product_type", "string", "Name of the product type"),
                    Prop("interval", "number", "Interval between two products in seconds"),
                    Prop("limit", "integer", "Maximum quantity"))));

            // ---------------------------------------------------------------- Robots

            tools.Add(LibTool("vc_robot_frames", "robot_frames", false,
                "Reads or sets the tool and base frames of a robot. With frame and values the frame is set " +
                "(tool relative to the flange, base relative to the robot), otherwise it is only read.",
                Schema(With(new[]
                {
                    Prop("component", "string", "Name of the robot", true),
                    Prop("kind", "string", "tool or base", true, "tool", "base"),
                    Prop("frame", null, "Name (e.g. 'TOOL[1]') or index of the frame")
                }, Pose))));

            tools.Add(LibTool("vc_robot_connect_io", "robot_connect_io", false,
                "Connects a signal of a component to a digital output or input of the robot, e.g. the close signal " +
                "of a gripper to output 10. In the program a set_output statement then switches the signal.",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("direction", "string", "output (robot switches) or input (robot reads)", true, "output", "input"),
                    Prop("port", "integer", "Number of the input or output", true),
                    Prop("signal_component", "string", "Component that has the signal"),
                    Prop("signal", "string", "Name of the signal"),
                    Prop("disconnect", "boolean", "true: remove the connection of the port"))));

            tools.Add(LibTool("vc_collision_detector", "collision_detector", false,
                "Persistent collision detectors (saved with the layout and also effective in the VC user interface): " +
                "list, create (components a against b; without b: against all others), delete, test (checks now and otherwise returns the smallest distance). " +
                "By default each component in a is taken with everything attached to it (gripper, tool, held parts), so a robot's " +
                "tool is checked too.",
                Schema(
                    Prop("action", "string", "list | create | delete | test", true, "list", "create", "delete", "test"),
                    Prop("name", "string", "Name of the detector"),
                    Prop("a", "array", "Components to check"),
                    Prop("b", "array", "Against these components (default: all others except those attached to a)"),
                    Prop("include_attached", "boolean", "create: include the components attached to a (default true); false = only their own geometry"),
                    Prop("tolerance", "number", "Distance in mm below which it counts as a collision"))));

            // ---------------------------------------------------------------- Simulation, Connectivity

            tools.Add(new McpTool
            {
                Name = "vc_simulation_settings",
                Description =
                    "Reads or sets simulation settings: warm-up time, run time (automatic stop), repeat, statistics interval. " +
                    "Without parameters: read only. Changes are undoable with vc_undo.",
                InputSchema = Schema(
                    Prop("warmup_s", "number", "Warm-up time in seconds (statistics start after it)"),
                    Prop("run_time_s", "number", "Run time in seconds after which the simulation stops"),
                    Prop("repeat", "boolean", "true: start over when the run time has elapsed"),
                    Prop("statistics_interval_s", "number", "Sampling interval of the statistics in seconds")),
                Handler = SimulationSettings
            });

            tools.Add(new McpTool
            {
                Name = "vc_connectivity",
                Description =
                    "Connectivity (OPC UA, MQTT and other controller connections). Prerequisite: the add-on is enabled in VC under " +
                    "File > Options > Add-on. Actions: status (plugins, servers, variable groups, paired variables), " +
                    "plugins (available connection plugins with their connection settings), add_server (plugin, settings), remove_server, " +
                    "connect / disconnect (server by name), browse_server (variables of a connected server; path 'Folder/Sub', depth), " +
                    "browse_simulation (variables of the layout; component, depth), add_group (server, direction simulation_to_server or " +
                    "server_to_simulation, update_ms), remove_group, add_pair (server, group, variable 'component::behavior::property', " +
                    "server_item 'Folder/Variable'), remove_pair, lock / unlock (keep a variable at a value), " +
                    "export / import (configuration as XML), clear.",
                InputSchema = Schema(
                    Prop("action", "string", "status | plugins | add_server | remove_server | connect | disconnect | browse_server | " +
                                             "browse_simulation | add_group | remove_group | add_pair | remove_pair | lock | unlock | export | import | clear", true,
                        "status", "plugins", "add_server", "remove_server", "connect", "disconnect", "browse_server", "browse_simulation",
                        "add_group", "remove_group", "add_pair", "remove_pair", "lock", "unlock", "export", "import", "clear"),
                    Prop("server", "string", "Name of the server"),
                    Prop("plugin", "string", "add_server: connection plugin, e.g. 'OPC UA'"),
                    Prop("settings", "object", "add_server: connection settings by name (see action=plugins), e.g. {\"ServerAddress\": \"opc.tcp://localhost:4840\"}"),
                    Prop("start_with_simulation", "boolean", "add_server: connect automatically when the simulation starts"),
                    Prop("group", "string", "Variable group"),
                    Prop("direction", "string", "add_group: simulation_to_server or server_to_simulation", false, "simulation_to_server", "server_to_simulation"),
                    Prop("update_ms", "number", "add_group: cyclic update rate in milliseconds"),
                    Prop("variable", "string", "add_pair/remove_pair/lock: simulation variable 'component::behavior::property' (from browse_simulation) or pair name"),
                    Prop("server_item", "string", "add_pair: server variable as path of display names 'Folder/Sub/Variable' (from browse_server)"),
                    Prop("value", null, "lock: value to keep"),
                    Prop("component", "string", "browse_simulation: only this component"),
                    Prop("depth", "integer", "browse_*: levels to show (default 2 or 3)"),
                    Prop("path", "string", "browse_server: start folder; export/import: XML file"),
                    Prop("xml", "string", "For import: configuration directly as text")),
                Handler = a => VcConnectivity.Run(a, Str(a, "action", true), Str(a, "server"), Str(a, "path"), Str(a, "xml"))
            });
        }

        // ---------------------------------------------------------------- CAD import

        private static ToolResult ImportCad(JObject a)
        {
            Uri uri = ToUri(Str(a, "path", true));
            if (uri.IsFile && !File.Exists(uri.LocalPath)) throw new FileNotFoundException("File not found: " + uri.LocalPath);

            ICADReader reader = IoC.GetAll<ICADReader>().FirstOrDefault(r =>
            {
                try { return r.CanHandle(uri); } catch (Exception) { return false; }
            });
            if (reader == null)
                throw new NotSupportedException("No CAD importer found for this file (format not supported?).");

            if (Bool(a, "analyze_only"))
            {
                ImportSummaryMessage s = reader.Analyze(uri);
                return ToolResult.FromJson(new JObject
                {
                    ["file"] = uri.LocalPath, ["is_cad"] = s.IsCAD, ["is_3d"] = s.Is3D, ["components"] = s.ComponentsCount,
                    ["nodes"] = s.NodesCount, ["geometry_features"] = s.GeometryFeaturesCount,
                    ["triangles_approx"] = s.TriangleApproxCount, ["materials"] = s.MaterialCount
                });
            }

            CADSettings settings = CADSettingsReader.Read() ?? new CADSettings();
            string tess = Str(a, "tessellation");
            if (!string.IsNullOrEmpty(tess)) settings.TessellationLevelOfDetail = ParseEnum<TessellationDetail>(tess, "tessellation");
            string structure = Str(a, "structure");
            if (!string.IsNullOrEmpty(structure)) settings.NodeStructureTreeMode = ParseEnum<NodeTreeStructure>(structure, "structure");

            // One undo entry: undo removes the imported components, redo restores them
            using (UndoScope scope = UndoScope.CreateNew())
            {
                var before = new HashSet<ISimComponent>(World.Components);
                bool ok = reader.Import(uri, settings, World, new CADCancellationToken());
                List<ISimComponent> created = World.Components.Where(c => !before.Contains(c)).ToList();
                UndoHelper.AddCreated(scope, World, created);
                if (!ok && created.Count == 0)
                    return ToolResult.FromText("The import failed. See vc_get_messages.", true);
                return PlaceImported(a, created);
            }
        }

        /// <summary>Names and positions the components created by vc_import_cad and describes them.</summary>
        private static ToolResult PlaceImported(JObject a, List<ISimComponent> created)
        {

            string name = Str(a, "name");
            if (!string.IsNullOrEmpty(name) && created.Count == 1) created[0].Name = name;

            bool move = new[] { "x", "y", "z", "rx", "ry", "rz" }.Any(k => a[k] != null);
            var arr = new JArray();
            foreach (ISimComponent c in created)
            {
                if (move)
                {
                    Matrix m = c.TransformationInWorld;
                    Vector3 p = m.GetP();
                    Vector3 wpr = m.GetWPR();
                    m.SetWPR(new Vector3(Num(a, "rx") ?? wpr.X, Num(a, "ry") ?? wpr.Y, Num(a, "rz") ?? wpr.Z));
                    m.SetP(new Vector3(Num(a, "x") ?? p.X, Num(a, "y") ?? p.Y, Num(a, "z") ?? p.Z));
                    c.TransformationInWorld = m;
                }
                JObject o = Transform(c.TransformationInWorld);
                o.AddFirst(new JProperty("name", c.Name));
                try
                {
                    if (c.BoundBox != null && c.BoundBox.IsDefined)
                    {
                        Vector3 h = c.BoundBox.HalfDiagonal;
                        o["size_mm"] = new JArray(R(h.X * 2), R(h.Y * 2), R(h.Z * 2));
                    }
                }
                catch (Exception)
                {
                }
                arr.Add(o);
            }
            App.SetLayoutModified();
            return ToolResult.FromJson(new JObject { ["imported"] = arr });
        }

        private static T ParseEnum<T>(string value, string parameter) where T : struct
        {
            T result;
            if (Enum.TryParse(value.Replace(" ", ""), true, out result)) return result;
            throw new ArgumentException("Unknown value '" + value + "' for " + parameter + ". Allowed: " +
                                        string.Join(", ", Enum.GetNames(typeof(T))));
        }

        // ---------------------------------------------------------------- Simulation settings

        private static ToolResult SimulationSettings(JObject a)
        {
            IApplication app = App;
            ISimulation sim = app.Simulation;
            double? warmup = Num(a, "warmup_s"), runTime = Num(a, "run_time_s"), interval = Num(a, "statistics_interval_s");
            // One undo entry for all values set in this call
            using (UndoScope scope = UndoScope.CreateNew())
            {
                if (warmup.HasValue)
                {
                    double old = sim.WarmupTime;
                    sim.WarmupTime = Math.Max(0, warmup.Value);
                    UndoHelper.AddValueChange(scope, sim, "WarmupTime", old, sim.WarmupTime, (s, v) => s.WarmupTime = (double)v);
                }
                if (runTime.HasValue)
                {
                    double old = sim.RunTime;
                    sim.RunTime = Math.Max(0, runTime.Value);
                    UndoHelper.AddValueChange(scope, sim, "RunTime", old, sim.RunTime, (s, v) => s.RunTime = (double)v);
                }
                if (a["repeat"] != null)
                {
                    bool old = sim.IsLooping;
                    sim.IsLooping = Bool(a, "repeat");
                    UndoHelper.AddValueChange(scope, sim, "IsLooping", old, sim.IsLooping, (s, v) => s.IsLooping = (bool)v);
                }
                if (interval.HasValue)
                {
                    IStatisticsManager stats = app.StatisticsManager;
                    double old = stats.StatisticsInterval;
                    stats.StatisticsInterval = Math.Max(0.001, interval.Value);
                    UndoHelper.AddValueChange(scope, stats, "StatisticsInterval", old, stats.StatisticsInterval,
                                              (s, v) => s.StatisticsInterval = (double)v);
                }
            }

            return ToolResult.FromJson(new JObject
            {
                ["warmup_s"] = sim.WarmupTime,
                ["run_time_s"] = sim.RunTime,
                ["repeat"] = sim.IsLooping,
                ["statistics_interval_s"] = app.StatisticsManager.StatisticsInterval,
                ["speed_factor"] = IoC.Get<ISimulationService>().SpeedFactor,
                ["time_mode"] = sim.TimeMode.ToString()
            });
        }
    }
}
