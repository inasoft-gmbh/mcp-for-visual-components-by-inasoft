// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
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
    /// The MCP tools. All handlers run on the UI thread of Visual Components.
    /// </summary>
    public static partial class VcTools
    {
        private static IApplication App { get { return IoC.Get<IApplication>(); } }

        private static ISimWorld World { get { return App.WorldManager.ActiveWorld; } }

        public static List<McpTool> Create()
        {
            var tools = new List<McpTool>();

            tools.Add(new McpTool
            {
                Name = "vc_get_info",
                ReadOnly = true,
                Description = "Status of Visual Components: version, loaded layout, number of components, simulation state, " +
                              "and the identity of this instance (process id, start time, port in use, layout name). " +
                              "If several instances run, each one has its own port.",
                InputSchema = Schema(),
                Handler = a => ToolResult.FromJson(GetInfo())
            });

            tools.Add(new McpTool
            {
                Name = "vc_run_python",
                Description =
                    "Runs Python 3 code directly inside Visual Components (full access to the VC Python API). " +
                    "Predefined in EVERY call (no import line needed, also after reset or loading a layout): vc (vcCore), app " +
                    "(vc.getApplication()), world (app.WorldManager.ActiveWorld; vc.getWorld() does not work here). Further modules, " +
                    "e.g. vcBehaviors, vcGeometry, vcRobotics, vcProcessModel. Helpers: vec(x, y, z) and mat(x, y, z, rx, ry, rz) build " +
                    "a vcVector / vcMatrix; they are set again before every call (also as _vc_vec / _vc_mat, which your code should not reuse). Returns everything printed with print(), plus the value of the variable 'result' if it " +
                    "is set. Other variables persist between calls. A known API mistake in an error gets a 'Hint:' with the right " +
                    "spelling (list: vc_recipes topic='pitfalls'). The code blocks the VC user interface until it has finished: " +
                    "no endless loops, no waiting for simulation time. Prefer the dedicated tools where they fit: vc_props " +
                    "(read/write properties), vc_bounds (world boxes), vc_relpose (pose of one thing relative to another), " +
                    "vc_get_component (overview of a component). Look up unknown API with vc_python_api first.",
                InputSchema = Schema(
                    Prop("code", "string", "Python 3 source code", true),
                    Prop("timeout_s", "integer", "Maximum wait time in seconds (default: server setting)"),
                    Prop("transaction_components", "array", "Components to save before the code runs; if the code raises an error they are " +
                         "restored (e.g. a half-finished remodelling of a component)"),
                    Prop("reset", "boolean", "true: reset the simulation first, so that layout changes are kept. VC's reset restores " +
                         "the state of the LAST RUN START: changes made while stopped at t > 0 are lost by any later reset (the server " +
                         "warns). Order: reset, change, start without reset."),
                    Prop("show_warnings", "boolean", "true: show ResourceWarning and DeprecationWarning (hidden by default)")),
                Handler = a =>
                {
                    string code = Str(a, "code", true);
                    string lost = null;
                    if (Bool(a, "reset")) { ResetSimulationIfNeeded(); lost = TakeLostChangesWarning(); }
                    JArray tx = a["transaction_components"] as JArray;
                    bool transaction = tx != null && tx.Count > 0;
                    if (transaction) PythonRunner.Call("snapshot_components", new JObject { ["components"] = tx });
                    ToolResult r = RunPython(code, true, Bool(a, "show_warnings"));
                    if (transaction)
                    {
                        JToken back = PythonRunner.Call("restore_components", new JObject { ["restore"] = r.IsError });
                        if (r.IsError)
                            r.Content.Add(new JObject { ["type"] = "text", ["text"] = "Transaction: the code failed, so these components were restored " +
                                "to their state before the call: " + string.Join(", ", (back["restored"] as JArray ?? new JArray()).Select(x => (string)x)) +
                                ". (Their connections to other components must be made again.)" });
                    }
                    if (lost != null) r.Content.Add(new JObject { ["type"] = "text", ["text"] = lost });
                    double t = App.Simulation.Elapsed;
                    if (t > 0 && LayoutChange.IsMatch(code))
                    {
                        if (pausedChanges == null) pausedChanges = "t=" + R(t) + " s";
                        string note = code.Contains("setInitialState")
                            ? "Warning: setInitialState() at t=" + R(t) + " s makes the RUN state the start state of the layout. Reset first."
                            : "Note: the simulation is at t=" + R(t) + " s. Layout changes made now are lost on reset; " +
                              "call again with reset=true (or vc_simulation action=reset first) to keep them.";
                        r.Content.Add(new JObject { ["type"] = "text", ["text"] = note });
                    }
                    return r;
                }
            });

            tools.Add(new McpTool
            {
                Name = "vc_python_api",
                ReadOnly = true,
                Description =
                    "Looks up the VC Python API. Without 'name': list of the vc* modules and their classes. " +
                    "With 'name' (e.g. 'vcCore.vcApplication', 'vcCore.vcComponent.createBehavior'): documentation and members. " +
                    "With 'search': finds classes, methods and properties whose name contains the text (inherited members only on the base class).",
                InputSchema = Schema(
                    Prop("name", "string", "Full name of a module, class or member"),
                    Prop("search", "string", "Search text (part of a name, case-insensitive)")),
                Handler = a => PythonApi(Str(a, "name"), Str(a, "search"))
            });

            tools.Add(new McpTool
            {
                Name = "vc_simulation",
                Description = "Controls the simulation: start, pause, reset or status. Optionally sets the speed factor. " +
                              "Important: only change the layout while the simulation is reset; changes made during a pause are lost on reset.",
                InputSchema = Schema(
                    Prop("action", "string", "start | pause | reset | status | repair_scheduler (removes orphaned script modules that " +
                         "cause 'Invalid use of schedule'; done automatically on every reset)", true, "start", "pause", "reset", "status", "repair_scheduler"),
                    Prop("speed_factor", "number", "Speed factor of the simulation (1 = real time)")),
                Handler = Simulation
            });

            tools.Add(new McpTool
            {
                Name = "vc_list_components",
                ReadOnly = true,
                Description = "Lists the components in the current layout with position and rotation in world coordinates (mm, " +
                              "degrees). 'parent': the component it is attached to (e.g. a wrap inside a wrapper, a part on a " +
                              "conveyor): it moves with its parent, and its PositionMatrix is relative to it; move a group with " +
                              "vc_move_group.",
                InputSchema = Schema(Prop("filter", "string", "Only components whose name contains this text")),
                Handler = a => ListComponents(Str(a, "filter"))
            });

            tools.Add(new McpTool
            {
                Name = "vc_get_component",
                ReadOnly = true,
                Description = "Details of a component: properties with values, behaviors (incl. signals), node tree, position. " +
                              "Use this instead of vc_run_python to get an overview of an unknown component; vc_props reads or " +
                              "writes selected properties of several components at once.",
                InputSchema = Schema(Prop("name", "string", "Name of the component", true)),
                Handler = a => ToolResult.FromJson(DescribeComponent(FindComponent(Str(a, "name", true))))
            });

            tools.Add(new McpTool
            {
                Name = "vc_set_property",
                Description =
                    "Sets a property of a component or of one of its behaviors (e.g. the value of a signal via property='Value'). Undoable with vc_undo. " +
                    "For several properties or components at once, reading and writing together, or component references by name: vc_props.",
                InputSchema = Schema(
                    Prop("component", "string", "Name of the component", true),
                    Prop("property", "string", "Name of the property", true),
                    Prop("value", null, "New value (number, text or true/false)", true),
                    Prop("behavior", "string", "Name of the behavior, if the property belongs to a behavior")),
                Handler = SetProperty
            });

            tools.Add(new McpTool
            {
                Name = "vc_set_transform",
                Description =
                    "Positions a component in world coordinates. Values that are not given remain unchanged. " +
                    "Position in mm, rotation in degrees about X, Y, Z. Undoable with vc_undo.",
                InputSchema = Schema(
                    Prop("component", "string", "Name of the component", true),
                    Prop("x", "number", "X in mm"), Prop("y", "number", "Y in mm"), Prop("z", "number", "Z in mm"),
                    Prop("rx", "number", "Rotation about X in degrees"), Prop("ry", "number", "Rotation about Y in degrees"),
                    Prop("rz", "number", "Rotation about Z in degrees")),
                Handler = SetTransform
            });

            tools.Add(new McpTool
            {
                Name = "vc_add_component",
                Description =
                    "Loads a component (.vcmx) from a file or URL into the current layout and places it at the given position. Undoable with vc_undo.",
                InputSchema = Schema(
                    Prop("path", "string", "File path or URI of the .vcmx file", true),
                    Prop("x", "number", "X in mm"), Prop("y", "number", "Y in mm"), Prop("z", "number", "Z in mm"),
                    Prop("name", "string", "New name for the component (the top one if the model brings attached components, e.g. a wrapper with its film)")),
                Handler = AddComponent
            });

            tools.Add(new McpTool
            {
                Name = "vc_delete_component",
                Description = "Deletes components from the layout (undoable with vc_undo as one step): name, names, or all=true (empties " +
                              "the layout but keeps saved views, the camera animator, annotations not attached to components and the " +
                              "layout settings; unlike vc_new_layout). keep: names that stay with all=true. Attached components " +
                              "(grippers, parts on a robot) go with their parent.",
                InputSchema = Schema(
                    Prop("name", "string", "Name of the component"),
                    Prop("names", "array", "Several components"),
                    Prop("all", "boolean", "true: delete all components"),
                    Prop("keep", "array", "all=true: components to keep")),
                Handler = DeleteComponents
            });

            tools.Add(new McpTool
            {
                Name = "vc_load_layout",
                Description = "Opens a layout (.vcmx). The current layout is closed first; unsaved changes are lost, unless merge=true.",
                InputSchema = Schema(
                    Prop("path", "string", "File path or URI of the layout", true),
                    Prop("merge", "boolean", "true: load into the current layout instead of replacing it")),
                Handler = LoadLayout
            });

            tools.Add(new McpTool
            {
                Name = "vc_save_layout",
                Description = "Saves the current layout as a .vcmx file.",
                InputSchema = Schema(Prop("path", "string", "Target path. If omitted, the layout is saved under its existing path.")),
                Handler = SaveLayout
            });

            tools.Add(new McpTool
            {
                Name = "vc_new_layout",
                Description = "Closes the current layout and starts an empty one. Unsaved changes are lost.",
                InputSchema = Schema(),
                Handler = a =>
                {
                    App.CloseLayout();
                    LayoutWatch.Replaced();
                    return ToolResult.FromText("Empty layout.");
                }
            });

            tools.Add(new McpTool
            {
                Name = "vc_get_messages",
                ReadOnly = true,
                Description = "Reads the most recent messages from the Output panel of Visual Components. Known noise that appears " +
                              "in every run (e.g. a robot controller's 'SOAP communication initialize', 'Invalid URI: The hostname could not be " +
                              "parsed') is left out and only counted; include_noise=true shows it.",
                InputSchema = Schema(
                    Prop("count", "integer", "Number of messages (default 30)"),
                    Prop("min_level", "string", "Trace | Debug | Info | Warning | Error (default Info)"),
                    Prop("contains", "string", "Only messages containing this text, e.g. a component name (script output and errors)"),
                    Prop("include_noise", "boolean", "true: also show the known noise messages")),
                Handler = GetMessages
            });

            tools.Add(new McpTool
            {
                Name = "vc_screenshot",
                ReadOnly = true,
                Description = "Renders the 3D view as a PNG image. For checking what the layout looks like.",
                InputSchema = Schema(
                    Prop("width", "integer", "Width in pixels (default 1280)"),
                    Prop("height", "integer", "Height in pixels (default 720)"),
                    Prop("fill", "boolean", "true: first adjust the camera so that the whole layout is visible"),
                    Prop("save_path", "string", "Optional: also save the image as a PNG file")),
                Handler = Screenshot
            });

            tools.Add(new McpTool
            {
                Name = "vc_list_commands",
                ReadOnly = true,
                Description = "Lists the commands of the VC user interface (ribbon and context menu actions) with their id.",
                InputSchema = Schema(Prop("filter", "string", "Only commands whose id or label contains this text")),
                Handler = a => ListCommands(Str(a, "filter"))
            });

            tools.Add(new McpTool
            {
                Name = "vc_execute_command",
                Description =
                    "Executes a command of the VC user interface (id from vc_list_commands). " +
                    "Commands that open a dialog or a control panel then wait for the user.",
                InputSchema = Schema(Prop("id", "string", "Id of the command", true)),
                Handler = a =>
                {
                    string id = Str(a, "id", true);
                    ICommandRegistry registry = IoC.Get<ICommandRegistry>();
                    IActionItem item = registry.FindItem(id);
                    if (item == null) throw new ArgumentException("Command not found: " + id);
                    if (!item.CanExecute) return ToolResult.FromText("Command '" + id + "' cannot be executed in the current state.", true);
                    registry.ExecuteAction(id, false, true);
                    return ToolResult.FromText("Command '" + id + "' executed.");
                }
            });

            AddExtendedTools(tools);
            AddMoreTools(tools);
            AddFeatureTools(tools);
            AddToolkitTools(tools);
            AddGltfTools(tools);
            AddDrawingTools(tools);
            AddViaSolverTools(tools);
            AddPhysicsTools(tools);
            AddStudyTools(tools);
            AddBatchTools(tools);
            AddMotionLogTools(tools);
            AddThroughputTools(tools);
            AddUndoSupport(tools);
            registeredTools = tools;
            return tools;
        }

        /// <summary>
        /// Undo for tools defined in VcTools.Extended.cs that run Python: their effects are recorded in C#
        /// (see <see cref="UndoHelper.AroundSnapshot"/>). Also states in the description of vc_undo what is undoable.
        /// </summary>
        private static void AddUndoSupport(List<McpTool> tools)
        {
            // vc_connect: component_b may be moved (snap) and attached; the interface connections change
            WrapWithSnapshot(tools, "vc_connect", a =>
            {
                var components = new List<ISimComponent>();
                ISimComponent ca = TryFindComponent(Str(a, "component_a")), cb = TryFindComponent(Str(a, "component_b"));
                if (ca != null) components.Add(ca);
                if (cb != null) components.Add(cb);
                return components.Count == 0 ? null : new LayoutSnapshot(World, false, components, true);
            });
            WrapWithSnapshot(tools, "vc_move_group", a =>
            {
                var components = new List<ISimComponent>();
                JArray names = a["components"] as JArray;
                if (names != null)
                    foreach (JToken n in names)
                    {
                        ISimComponent c = TryFindComponent((string)n);
                        if (c != null && !components.Contains(c)) components.Add(c);
                    }
                return components.Count == 0 ? null : new LayoutSnapshot(World, false, components, false);
            });
            WrapWithSnapshot(tools, "vc_disconnect", a =>
            {
                ISimComponent c = TryFindComponent(Str(a, "component"));
                return c == null ? null : new LayoutSnapshot(World, false, new[] { c }, true);
            });

            // robot programs: snapshot of the affected robots' programs before and after the call
            WrapWithProgramSnapshot(tools, "vc_robot_teach", a => new[] { Str(a, "component") });
            WrapWithProgramSnapshot(tools, "vc_robot_edit_program", a => new[] { Str(a, "component") });
            WrapWithProgramSnapshot(tools, "vc_via_solver", a => new[] { Str(a, "component") });
            WrapWithProgramSnapshot(tools, "vc_robot_program", a =>
                string.Equals(Str(a, "action"), "copy", StringComparison.OrdinalIgnoreCase) ? new[] { Str(a, "to") } :
                string.Equals(Str(a, "action"), "import", StringComparison.OrdinalIgnoreCase) ? new[] { Str(a, "component") } :
                new string[0]);

            McpTool undo = tools.FirstOrDefault(t => t.Name == "vc_undo");
            if (undo != null)
            {
                undo.Description =
                    "Undoes or redoes the last entry of the undo list of Visual Components (the user's actions and the undoable tool calls). " +
                    "Undoable, one entry per call: vc_set_property, vc_set_transform, vc_add_component, vc_delete_component, vc_clone, " +
                    "vc_attach, vc_connect, vc_disconnect, vc_move_group, vc_import_cad, vc_load_layout with merge=true, vc_simulation_settings. " +
                    "NOT undoable: vc_run_python and every other tool that changes things through Python (robots, robot programs, " +
                    "Process Modeling, signal wiring, sublayouts, collision detectors, product types), vc_load_layout without merge, " +
                    "vc_new_layout, vc_connectivity, simulation start/reset, vc_execute_command (depends on the command). " +
                    "Undoing an older entry also undoes everything after it. Save with vc_save_layout before larger changes.";
            }
        }

        /// <summary>Replaces the handler of a tool so that its layout changes are recorded for undo.</summary>
        private static void WrapWithSnapshot(List<McpTool> tools, string name, Func<JObject, LayoutSnapshot> prepare)
        {
            McpTool tool = tools.FirstOrDefault(t => t.Name == name);
            if (tool == null || tool.Handler == null) return;
            tool.Handler = UndoHelper.AroundSnapshot(tool.Handler, prepare);
        }

        /// <summary>Replaces the handler of a tool so that its robot program changes are recorded for undo.</summary>
        private static void WrapWithProgramSnapshot(List<McpTool> tools, string name, Func<JObject, IEnumerable<string>> robots)
        {
            McpTool tool = tools.FirstOrDefault(t => t.Name == name);
            if (tool == null || tool.Handler == null) return;
            tool.Handler = ProgramUndo.Around(tool.Handler, robots);
        }

        /// <summary>Like FindComponent, but returns null instead of throwing (the tool itself reports the error).</summary>
        private static ISimComponent TryFindComponent(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try
            {
                return FindComponent(name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- Schema helpers

        private class PropDef
        {
            public string Name, Type, Description;
            public bool Required;
            public string[] Enum;
        }

        private static PropDef Prop(string name, string type, string description, bool required = false, params string[] enumValues)
        {
            return new PropDef { Name = name, Type = type, Description = description, Required = required, Enum = enumValues };
        }

        private static JObject Schema(params PropDef[] props)
        {
            var properties = new JObject();
            var required = new JArray();
            foreach (PropDef p in props)
            {
                var o = new JObject { ["description"] = p.Description };
                if (p.Type != null) o["type"] = p.Type;
                if (p.Enum != null && p.Enum.Length > 0) o["enum"] = new JArray(p.Enum);
                properties[p.Name] = o;
                if (p.Required) required.Add(p.Name);
            }
            var schema = new JObject { ["type"] = "object", ["properties"] = properties };
            if (required.Count > 0) schema["required"] = required;
            return schema;
        }

        private static string Str(JObject a, string name, bool required = false)
        {
            JToken t = a[name];
            if (t == null || t.Type == JTokenType.Null)
            {
                if (required) throw new ArgumentException("Parameter '" + name + "' is missing.");
                return null;
            }
            return t.Type == JTokenType.String ? (string)t : t.ToString();
        }

        private static double? Num(JObject a, string name)
        {
            JToken t = a[name];
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) return (double)t;
            return double.Parse(t.ToString(), CultureInfo.InvariantCulture);
        }

        private static bool Bool(JObject a, string name)
        {
            JToken t = a[name];
            if (t == null || t.Type == JTokenType.Null) return false;
            return t.Type == JTokenType.Boolean ? (bool)t : string.Equals(t.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        // ---------------------------------------------------------------- General

        private static JObject GetInfo()
        {
            IApplication app = App;
            ISimulationService sim = IoC.Get<ISimulationService>();
            var info = new JObject
            {
                ["product"] = "Visual Components",
                ["version"] = typeof(IApplication).Assembly.GetName().Version.ToString(),
                ["plugin_version"] = typeof(VcTools).Assembly.GetName().Version.ToString(3),
                ["layout"] = World.SourceUri != null ? DisplayPath(World.SourceUri) : "(new, unsaved layout)",
                ["layout_modified"] = app.LayoutModified,
                ["component_count"] = World.Components.Count,
                ["simulation"] = SimulationStatus(sim),
                ["units"] = "lengths in mm, angles in degrees"
            };
            try
            {
                info["script_languages"] = new JArray(app.CommandManager.GetAvailableScriptLanguages().Select(l => l.ToString()));
            }
            catch (Exception)
            {
            }
            info["instance"] = InstanceInfo();
            return info;
        }

        /// <summary>
        /// Identifies this instance of Visual Components: with several instances, the second one takes the next free port,
        /// so clients can tell them apart by process id, port, start time and open layout.
        /// </summary>
        private static JObject InstanceInfo()
        {
            var o = new JObject();
            try
            {
                using (System.Diagnostics.Process process = System.Diagnostics.Process.GetCurrentProcess())
                {
                    o["process_id"] = process.Id;
                    o["process_start_time"] = process.StartTime.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
                }
            }
            catch (Exception)
            {
            }
            McpPlugin plugin = McpPlugin.Instance;
            if (plugin != null && plugin.Settings != null)
            {
                McpSettings s = plugin.Settings;
                bool running = plugin.Server != null && plugin.Server.IsRunning;
                o["port"] = running && s.ActivePort > 0 ? s.ActivePort : (int?)null;
                o["configured_port"] = s.Port;
                if (running) o["url"] = s.GetClientUrl();
            }
            Uri layout = World.SourceUri;
            o["layout_uri"] = layout != null ? layout.ToString() : null;
            string layoutName = null;
            try
            {
                layoutName = layout != null
                    ? Path.GetFileNameWithoutExtension(layout.IsFile ? layout.LocalPath : layout.AbsolutePath)
                    : World.Name;
            }
            catch (Exception)
            {
            }
            o["layout_name"] = string.IsNullOrEmpty(layoutName) ? null : layoutName;
            return o;
        }

        private static JObject SimulationStatus(ISimulationService sim)
        {
            string state = sim.IsSimulationRunning ? "running" : sim.IsSimulationAtStart ? "stopped" : "paused";
            return new JObject
            {
                ["state"] = state,
                ["elapsed_s"] = Math.Round(App.Simulation.Elapsed, 3),
                ["speed_factor"] = sim.SpeedFactor
            };
        }

        /// <summary>
        /// Starts the simulation with an automatic stop at the given simulation time.
        /// ISimulationService.RunSimulation() is deliberately not used: it sets the run time to 0,
        /// whereupon the simulation stops again immediately.
        /// </summary>
        private static void StartSimulation(double? stopAt)
        {
            ISimulation simulation = App.Simulation;
            // Save the initial state, otherwise a later reset moves all components to the origin
            if (simulation.Elapsed <= 0 && !simulation.IsRunning)
            {
                IoC.Get<ISimulationService>().SaveSimulationState();
                RepairScriptScheduler();   // also after a reset with VC's own button
            }
            double runTime = stopAt ?? (simulation.RunTime > simulation.Elapsed + 1 ? simulation.RunTime : simulation.Elapsed + 86400);
            simulation.Run(runTime);
        }

        /// <summary>
        /// Resets the simulation only if it has run. A reset at time 0 would restore the most recently saved
        /// initial state and thereby undo layout changes made since the last run.
        /// </summary>
        /// <summary>
        /// Tools that change the layout but must not trigger the automatic reset (simulation control, view, Python,
        /// saving, drawings ...). All other tools that are not read-only reset a simulation that has run first.
        /// </summary>
        private static readonly HashSet<string> NoAutoReset = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "vc_simulation", "vc_simulation_run", "vc_simulation_status", "vc_simulation_settings", "vc_parameter_study", "vc_camera", "vc_selection",
            "vc_views", "vc_layers", "vc_screenshot", "vc_run_python", "vc_execute_command", "vc_undo", "vc_save_layout",
            "vc_export", "vc_new_layout", "vc_load_layout", "vc_drawing", "vc_statistics_dashboard", "vc_connectivity",
            "vc_batch", "vc_save_component", "vc_bom", "vc_robot_set_joints", "vc_robot_move_to", "vc_physics_stats", "vc_recorder",
            "vc_script_eval", "vc_export_animation", "vc_robot_motion_log", "vc_throughput"
        };

        /// <summary>
        /// Before a tool changes the layout: if the simulation has run (or runs), reset it first. VC's reset restores the
        /// state saved when the run started, so a change made at simulation time > 0 would silently be lost at the next
        /// reset (e.g. a new connection). Returns the simulation time before the reset, or null if nothing was done.
        /// </summary>
        private static readonly HashSet<string> ReadingActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "list", "status", "get", "export", "info", "check", "read", "test", "mesh", "agents", "data", "plan", "poses"
        };

        /// <summary>vc_run_python code that probably changes the layout.</summary>
        private static readonly System.Text.RegularExpressions.Regex LayoutChange =
            new System.Text.RegularExpressions.Regex(@"\.(PositionMatrix|WorldPositionMatrix|Value|Script|Name)\s*=(?!=)|\.(create\w*|delete|connect|attachChild|rebuild|setInitialState)\(");

        /// <summary>vc_run_python code that changes a script behaviour (text or a new one).</summary>
        private static readonly System.Text.RegularExpressions.Regex ScriptChange =
            new System.Text.RegularExpressions.Regex(@"\.Script\s*=(?!=)|PYTHON_SCRIPT");

        internal static double? ResetBeforeLayoutChange(McpTool tool, JObject args = null)
        {
            // Changing a script while the simulation is paused breaks VC's script scheduler ("Invalid use of schedule"):
            // vc_run_python normally never resets, but does when its code changes a script
            bool scriptChange = tool.Name == "vc_run_python" && args != null && ScriptChange.IsMatch((string)args["code"] ?? "");
            if (!scriptChange && (tool.ReadOnly || NoAutoReset.Contains(tool.Name))) return null;
            if (GltfJobRunning)
                throw new ArgumentException("A glTF export is recording (vc_export_animation); '" + tool.Name + "' would disturb it. " +
                                            "Wait for it (vc_export_animation action=status) or stop it (action=stop).");
            lock (BackgroundSync)
            {
                if (backgroundRun != null && backgroundRun.State == "running")
                    throw new ArgumentException("A background simulation run is active (" + backgroundRun.Id + "); '" + tool.Name +
                                                "' would reset it. Wait for it (vc_simulation_status) or stop it first.");
            }
            // tools that both read and change: reading actions (and calls without action that default to reading)
            // must not reset, otherwise inspecting a stopped simulation would erase the state being inspected
            string action = args != null ? (string)args["action"] : null;
            if (action != null && ReadingActions.Contains(action)) return null;
            if (action == null && args != null && ReadsWithoutAction(tool.Name, args)) return null;
            ISimulationService sim = IoC.Get<ISimulationService>();
            double t = App.Simulation.Elapsed;
            if (t <= 0 && !sim.IsSimulationRunning) return null;
            if (sim.IsSimulationRunning) sim.PauseSimulation();
            if (pausedChanges != null)
                lostChangesWarning = "Warning: this reset discarded the layout changes made with vc_run_python while the simulation stood at " +
                                     pausedChanges + ". Order: reset first, then change, then start without reset=true.";
            pausedChanges = null;
            sim.ResetSimulation();
            RepairScriptScheduler();
            return t;
        }

        /// <summary>Removes orphaned script modules from VC's Python scheduler after a reset (see repair_scheduler).</summary>
        internal static JToken RepairScriptScheduler()
        {
            try
            {
                return PythonRunner.Call("repair_scheduler", new JObject());
            }
            catch (Exception ex)
            {
                return new JObject { ["error"] = ex.Message };
            }
        }

        /// <summary>Tools whose call without 'action' (or without values to set) only reads.</summary>
        private static bool ReadsWithoutAction(string tool, JObject args)
        {
            switch (tool)
            {
                case "vc_robot_frames":
                case "vc_robot_signal_actions":
                case "vc_product_creator_mode":
                case "vc_product_creator":
                case "vc_process_edit":
                case "vc_collision_detector":
                case "vc_navigation":
                case "vc_assembly":
                case "vc_pm_resources":
                case "vc_physics":
                case "vc_annotations":
                case "vc_materials":
                case "vc_component_script":
                case "vc_geometry":
                case "vc_transport_link":
                case "vc_product_filter":
                    // read when nothing to change is given
                    return !args.Properties().Any(p => p.Name != "component" && p.Name != "name" && p.Name != "process" &&
                                                       p.Name != "index" && p.Name != "path" && p.Name != "kind" && p.Name != "timeout_s");
                case "vc_props":
                    return args["write"] == null || !args["write"].HasValues;
                case "vc_human_pose":
                    return !Bool(args, "keep_pose");   // the pose is restored: reading only
                case "vc_process_flow":
                    return args["steps"] == null;
                case "vc_palletize":
                    return Bool(args, "verify");   // checks the parts placed in the last run: a reset would remove them
                case "vc_physics_settings":
                    return args["set"] == null && args["time_step_s"] == null;
                default:
                    return false;
            }
        }

        // Layout changes made with vc_run_python while the simulation stood at t > 0: VC's reset restores the state of the
        // last run start, so they are lost at the next reset. Remembered here to warn when that reset comes.
        private static string pausedChanges;
        private static string lostChangesWarning;

        internal static string TakeLostChangesWarning()
        {
            string w = lostChangesWarning;
            lostChangesWarning = null;
            return w;
        }

        private static void ResetSimulationIfNeeded()
        {
            ISimulationService sim = IoC.Get<ISimulationService>();
            if (App.Simulation.Elapsed > 0 || sim.IsSimulationRunning)
            {
                if (pausedChanges != null)
                    lostChangesWarning = "Warning: this reset discarded the layout changes made with vc_run_python while the simulation stood at " +
                                         pausedChanges + " (VC's reset restores the state of the last run start). Order: reset first, then " +
                                         "change, then start without reset=true.";
                pausedChanges = null;
                if (sim.IsSimulationRunning) sim.PauseSimulation();
                sim.ResetSimulation();
            }
            RepairScriptScheduler();
        }

        private static ToolResult Simulation(JObject a)
        {
            ISimulationService sim = IoC.Get<ISimulationService>();
            double? speed = Num(a, "speed_factor");
            if (speed.HasValue) sim.SpeedFactor = speed.Value;

            string action = (Str(a, "action", true) ?? "").ToLowerInvariant();
            BackgroundRun bg;
            lock (BackgroundSync) bg = backgroundRun;
            if (bg != null && bg.State == "running" && (action == "pause" || action == "stop" || action == "reset"))
                FinishBackgroundRun(bg, "Ended by vc_simulation action=" + action, "stopped");
            switch (action)
            {
                case "start":
                case "run":
                    if (!sim.IsSimulationRunning) StartSimulation(null);
                    break;
                case "pause":
                case "stop":
                    if (sim.IsSimulationRunning) sim.PauseSimulation();
                    break;
                case "reset":
                    ResetSimulationIfNeeded();
                    break;
                case "status":
                    break;
                case "repair_scheduler":
                    {
                        JObject st = SimulationStatus(sim);
                        st["scheduler"] = RepairScriptScheduler();
                        return ToolResult.FromJson(st);
                    }
                default:
                    throw new ArgumentException("Unknown action '" + action + "'. Allowed: start, pause, reset, status, repair_scheduler.");
            }
            return ToolResult.FromJson(SimulationStatus(sim));
        }

        // ---------------------------------------------------------------- Python

        private static ToolResult RunPython(string code, bool userScope = false, bool showWarnings = false)
        {
            JObject r = PythonRunner.Run(code, userScope, showWarnings);
            bool ok = (bool?)r["ok"] ?? false;
            var parts = new List<string>();
            string output = (string)r["output"];
            if (!string.IsNullOrEmpty(output)) parts.Add(output.TrimEnd());
            if (r["result"] != null)
            {
                JToken res = r["result"];
                parts.Add("result = " + (res.Type == JTokenType.String ? (string)res : res.ToString()));
            }
            if (!ok)
            {
                string error = (string)r["error"] ?? "Unknown error";
                parts.Add(error.TrimEnd());
                // known API mistakes: the right spelling right away instead of another failed attempt
                if (userScope)
                    foreach (string hint in KnownIssues.HintsFor(error))
                        parts.Add("Hint: " + hint);
            }
            // calls that fail silently (e.g. app.loadComponent returns None): a hint from the code itself
            if (userScope)
                foreach (string hint in KnownIssues.HintsForCode(code))
                    if (!parts.Contains("Hint: " + hint)) parts.Add("Hint: " + hint);
            if (parts.Count == 0) parts.Add("(executed, no output)");
            return ToolResult.FromText(string.Join("\n", parts), !ok);
        }

        private const string PythonApiScript = @"
import sys, inspect, importlib, pkgutil
_q_name = {NAME}
_q_search = {SEARCH}
_out = []

def _vc_modules():
    names = set(m for m in sys.modules if m.startswith('vc'))
    names.update(m for m in sys.builtin_module_names if m.startswith('vc'))
    try:
        names.update(m.name for m in pkgutil.iter_modules() if m.name.startswith('vc'))
    except Exception:
        pass
    mods = []
    for n in sorted(names):
        try:
            mods.append(importlib.import_module(n))
        except Exception:
            pass
    return mods

def _members(obj):
    res = []
    for n in dir(obj):
        if n.startswith('_'):
            continue
        try:
            res.append((n, getattr(obj, n)))
        except Exception:
            res.append((n, None))
    return res

def _kind(v):
    if inspect.ismodule(v): return 'module'
    if inspect.isclass(v): return 'class'
    if callable(v): return 'method'
    return 'property'

def _doc(v):
    d = inspect.getdoc(v) or ''
    return d.strip()

if _q_search:
    s = _q_search.lower()
    hits = 0
    for m in _vc_modules():
        if m.__name__.startswith('vcInfra') or m.__name__ == 'vcInternalAPI':
            continue
        for cn, c in _members(m):
            full = m.__name__ + '.' + cn
            if s in cn.lower():
                _out.append(_kind(c) + ' ' + full); hits += 1
            if inspect.isclass(c):
                own = vars(c)
                for mn, mv in _members(c):
                    if mn not in own:
                        continue
                    if s in mn.lower():
                        d = _doc(mv).split('\n')[0]
                        _out.append(_kind(mv) + ' ' + full + '.' + mn + ((' - ' + d) if d else '')); hits += 1
            if hits > 300: break
        if hits > 300:
            _out.append('... (more than 300 hits, narrow the search)'); break
    if not hits:
        _out.append('No hits for: ' + _q_search)
elif _q_name:
    parts = _q_name.split('.')
    obj = importlib.import_module(parts[0])
    for p in parts[1:]:
        obj = getattr(obj, p)
    _out.append(_kind(obj) + ' ' + _q_name)
    d = _doc(obj)
    if d: _out.append(d)
    if inspect.ismodule(obj) or inspect.isclass(obj):
        if inspect.isclass(obj):
            _out.append('Base classes: ' +', '.join(b.__name__ for b in obj.__mro__[1:] if b is not object))
        for mn, mv in _members(obj):
            d = _doc(mv).split('\n')[0]
            _out.append('  ' + _kind(mv) + ' ' + mn + ((' - ' + d) if d else ''))
else:
    for m in _vc_modules():
        classes = [n for n, v in _members(m) if inspect.isclass(v)]
        funcs = [n for n, v in _members(m) if not inspect.isclass(v) and callable(v)]
        _out.append(m.__name__)
        if funcs: _out.append('  Functions: ' + ', '.join(funcs))
        if classes: _out.append('  Classes: ' + ', '.join(classes))
print('\n'.join(_out))
";

        private static ToolResult PythonApi(string name, string search)
        {
            string script = PythonApiScript
                .Replace("{NAME}", PyLiteral(name))
                .Replace("{SEARCH}", PyLiteral(search));
            ToolResult r = RunPython(script);
            // known pitfalls of the members asked about (tested, see Recipes)
            string q = ((name ?? "") + " " + (search ?? "")).ToLowerInvariant();
            var hints = new List<string>();
            if (q.Contains("maxspeed") || q.Contains("maxacceleration") || q.Contains("softmaxlimit") || q.Contains("vcdof"))
                hints.Add("vcDof.MaxSpeed/MaxAcceleration/MaxDeceleration/SoftMin/MaxLimit exist only after dof.Controller is set " +
                          "(otherwise 'rVariable with name MaxSpeed not found'). MinLimit/MaxLimit are expression properties: set them as text through dof.Properties.");
            if (q.Contains("setmotiontime") || q.Contains("servocontroller") || q.Contains("setjointtarget"))
                hints.Add("vcServoController: call setMotionTime(t) AFTER setJointTarget(...) (setJointTarget recalculates the time), then 'await servo.move()'.");
            if (q.Contains("oncollision") || q.Contains("collisiondetector"))
                hints.Add("vcCollisionDetector.OnCollision is a vcEvent: 'det.OnCollision += handler' with def handler(detector, records); " +
                          "it fires only while VC's collision detection is on. vc_simulation_run detect_collisions=true with collision_ignore usually replaces it.");
            if (q.Contains("attachchild") || q.Contains("boundingbox"))
                hints.Add("After moving a feature with clone()+attachChild(), Geometry.BoundingBox is in feature coordinates; vc_camera focus=[\"Comp/Feature\"] reports the world box.");
            if (hints.Count > 0) r.Content.Add(new JObject { ["type"] = "text", ["text"] = "Hints: " + string.Join(" | ", hints) });
            return r;
        }

        private static string PyLiteral(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "None";
            return "'" + s.Trim().Replace("\\", "\\\\").Replace("'", "\\'").Replace("\n", " ").Replace("\r", " ") + "'";
        }

        // ---------------------------------------------------------------- Components

        private static ISimComponent FindComponent(string name)
        {
            ISimComponent c = World.FindComponent(name);
            if (c == null)
            {
                c = World.Components.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            }
            if (c == null) throw new ArgumentException("Component not found: " + name);
            return c;
        }

        private static double R(double v)
        {
            return Math.Round(v, 4);
        }

        private static JObject Transform(Matrix m)
        {
            Vector3 p = m.GetP();
            Vector3 wpr = m.GetWPR();
            return new JObject
            {
                ["x"] = R(p.X), ["y"] = R(p.Y), ["z"] = R(p.Z),
                ["rx"] = R(wpr.X), ["ry"] = R(wpr.Y), ["rz"] = R(wpr.Z)
            };
        }

        private static ToolResult ListComponents(string filter)
        {
            var arr = new JArray();
            foreach (ISimComponent c in World.Components)
            {
                if (!string.IsNullOrEmpty(filter) && c.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                JObject o = Transform(c.TransformationInWorld);
                o.AddFirst(new JProperty("name", c.Name));
                try
                {
                    ISimNode parentNode = c.RootNode.Parent;
                    ISimComponent parent = parentNode != null ? parentNode.Component : null;
                    if (parent != null && parent != c && !string.Equals(parent.Name, c.Name, StringComparison.Ordinal))
                        o["parent"] = parent.Name;
                }
                catch (Exception)
                {
                }
                arr.Add(o);
            }
            return ToolResult.FromJson(new JObject { ["count"] = arr.Count, ["components"] = arr });
        }

        private static JToken ValueToJson(object value)
        {
            if (value == null) return JValue.CreateNull();
            if (value is bool || value is string) return new JValue(value);
            if (value is int || value is long || value is short || value is byte || value is uint) return new JValue(Convert.ToInt64(value));
            if (value is double || value is float || value is decimal) return new JValue(Convert.ToDouble(value));
            INamed named = value as INamed;
            if (named != null) return new JValue(named.Name);
            return new JValue(Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        private static JArray DescribeProperties(IPropertyContainer container)
        {
            var arr = new JArray();
            foreach (IProperty p in container.Properties)
            {
                var o = new JObject { ["name"] = p.Name };
                try
                {
                    o["type"] = p.PropertyType != null ? p.PropertyType.Name : null;
                    o["value"] = ValueToJson(p.Value);
                    if (p.IsReadOnly) o["read_only"] = true;
                    if (p.Unit != null) o["unit"] = p.Unit.ToString();
                }
                catch (Exception ex)
                {
                    o["error"] = ex.Message;
                }
                arr.Add(o);
            }
            return arr;
        }

        private static JObject DescribeNode(ISimNode node, int depth)
        {
            var o = new JObject { ["name"] = node.Name };
            if (node.Behaviors.Count > 0) o["behaviors"] = new JArray(node.Behaviors.Select(b => b.Name + " (" + b.Type + ")"));
            if (node.Children.Count > 0 && depth < 8)
                o["children"] = new JArray(node.Children.Select(ch => DescribeNode(ch, depth + 1)));
            return o;
        }

        private static JObject DescribeComponent(ISimComponent c)
        {
            var behaviors = new JArray();
            foreach (IBehavior b in c.Behaviors)
            {
                var o = new JObject { ["name"] = b.Name, ["type"] = b.Type.ToString() };
                ISignal signal = b as ISignal;
                if (signal != null)
                {
                    try { o["value"] = ValueToJson(signal.Value); } catch (Exception) { }
                }
                behaviors.Add(o);
            }
            JObject size = null;
            try
            {
                // bounding box in the component's own axes: lets a client compare part, gripper and robot sizes
                IBoundBox bb = c.RootNode.BoundBox;
                if (bb != null)
                {
                    Vector3 h = bb.HalfDiagonal;
                    size = new JObject { ["x"] = R(2 * h.X), ["y"] = R(2 * h.Y), ["z"] = R(2 * h.Z) };
                }
            }
            catch (Exception)
            {
            }
            return new JObject
            {
                ["name"] = c.Name,
                ["vcid"] = c.VCID,
                ["size_mm"] = size,
                ["transform"] = Transform(c.TransformationInWorld),
                ["properties"] = DescribeProperties(c),
                ["behaviors"] = behaviors,
                ["nodes"] = DescribeNode(c.RootNode, 0)
            };
        }

        private static object ConvertValue(JToken value, Type target, IProperty property)
        {
            if (target == null || target == typeof(object)) return value.ToObject<object>();
            if (target == typeof(string)) return value.Type == JTokenType.String ? (string)value : value.ToString();
            if (target == typeof(bool))
            {
                if (value.Type == JTokenType.Boolean) return (bool)value;
                string s = value.ToString().Trim().ToLowerInvariant();
                return s == "true" || s == "1";
            }
            if (target == typeof(double) || target == typeof(float) || target == typeof(int) || target == typeof(long) ||
                target == typeof(uint) || target == typeof(short) || target == typeof(decimal))
            {
                double d = value.Type == JTokenType.String
                    ? double.Parse((string)value, CultureInfo.InvariantCulture)
                    : value.ToObject<double>();
                return Convert.ChangeType(d, target, CultureInfo.InvariantCulture);
            }
            if (target.IsEnum) return Enum.Parse(target, value.ToString(), true);
            if (target == typeof(Vector3)) return Vector3.Parse(value.ToString());
            if (target == typeof(Matrix)) return Matrix.Parse(value.ToString());
            throw new NotSupportedException("Property '" + property.Name + "' has the type " + target.Name +
                ". This type cannot be set here; please use vc_run_python.");
        }

        private static ToolResult SetProperty(JObject a)
        {
            ISimComponent c = FindComponent(Str(a, "component", true));
            string propName = Str(a, "property", true);
            string behaviorName = Str(a, "behavior");
            JToken value = a["value"];
            if (value == null) throw new ArgumentException("Parameter 'value' is missing.");

            IPropertyContainer container = c;
            string owner = c.Name;
            if (!string.IsNullOrEmpty(behaviorName))
            {
                IBehavior b = c.FindBehavior(behaviorName);
                if (b == null) throw new ArgumentException("Behavior not found: " + behaviorName);
                container = b;
                owner += "." + b.Name;

                ISignal signal = b as ISignal;
                if (signal != null && string.Equals(propName, "Value", StringComparison.OrdinalIgnoreCase))
                {
                    object current = signal.Value;
                    object newValue = ConvertValue(value, current != null ? current.GetType() : typeof(object), null);
                    UndoHelper.Run(scope =>
                    {
                        UndoHelper.SetSignal(scope, signal, newValue);
                        return true;
                    });
                    return ToolResult.FromText(owner + ".Value = " + ValueToJson(signal.Value));
                }
            }

            IProperty p = container.GetProperty(propName);
            if (p == null) throw new ArgumentException("Property not found: " + owner + "." + propName);
            IButtonProperty button = p as IButtonProperty;
            if (button != null)
            {
                // buttons in the property panel (e.g. 'Generate Mesh', 'Helpers::OptimizePosition'): any value presses them
                button.Click();
                return ToolResult.FromText(owner + "." + p.Name + " pressed (button).");
            }
            IDistributionProperty dist = p as IDistributionProperty;
            if (dist != null)
            {
                // times of machines and processes: a number is a constant value, a text a distribution such as "normal(30, 3)"
                double d;
                bool number = value.Type == JTokenType.Integer || value.Type == JTokenType.Float ||
                              (value.Type == JTokenType.String && double.TryParse((string)value, NumberStyles.Float, CultureInfo.InvariantCulture, out d));
                if (number)
                {
                    double v = value.Type == JTokenType.String ? double.Parse((string)value, CultureInfo.InvariantCulture) : value.ToObject<double>();
                    string text = v.ToString(CultureInfo.InvariantCulture);
                    UndoHelper.Run(scope =>
                    {
                        UndoHelper.SetProperty(scope, p, text);   // the value of a distribution property is its formula text
                        return true;
                    });
                }
                else
                {
                    string before = dist.Distribution;
                    string wanted = value.ToString().Trim();
                    Exception error = null;
                    try { dist.Distribution = wanted; } catch (Exception ex) { error = ex; }
                    // VC keeps the old formula without an error when the new one is invalid
                    if (error != null || (dist.Distribution == before && !string.Equals(before, wanted, StringComparison.OrdinalIgnoreCase)
                                          && !(before ?? "").Replace(".000000", "").Replace(" ", "").Equals(wanted.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException("Distribution '" + wanted + "' was refused" + (error != null ? " (" + error.Message + ")" : "") +
                                                    ". Examples: \"normal(30, 3)\", \"uniform(20, 40)\", \"exponential(10)\", or a number for a constant time.");
                }
                App.SetLayoutModified();
                return ToolResult.FromText(owner + "." + p.Name + " = " + ValueToJson(p.Value) +
                                           (string.IsNullOrEmpty(dist.Distribution) ? " (constant)" : " (distribution " + dist.Distribution + ")"));
            }
            object converted = ConvertValue(value, p.PropertyType, p);
            List<string> allowed = AllowedValues(p);
            string wantedText = converted as string;
            if (wantedText != null && allowed.Count > 0 && !allowed.Contains(wantedText))
            {
                // the value meant, spelled differently ("roll conveyor" for "Roll Conveyor")
                string norm = NormValue(wantedText);
                List<string> hits = allowed.Where(x => NormValue(x) == norm).ToList();
                if (hits.Count == 1) converted = wantedText = hits[0];
                // refuse before setting: VC sometimes keeps the old value, sometimes takes a value outside the list
                else
                    throw new ArgumentException("'" + wantedText + "' is not an allowed value of " + owner + "." + p.Name + " (unchanged: '" +
                                                Convert.ToString(p.Value, CultureInfo.InvariantCulture) + "'). Allowed values: " +
                                                string.Join(", ", allowed.Take(40)) + (allowed.Count > 40 ? " ..." : ""));
            }
            UndoHelper.Run(scope =>
            {
                UndoHelper.SetProperty(scope, p, converted);
                return true;
            });
            // VC keeps the old value of a step property without an error when the new one is not one of its values
            if (wantedText != null && allowed.Count > 0 && !string.Equals(Convert.ToString(p.Value, CultureInfo.InvariantCulture), wantedText, StringComparison.Ordinal))
                throw new ArgumentException("'" + wantedText + "' is not an allowed value of " + owner + "." + p.Name + " (VC kept '" +
                                            Convert.ToString(p.Value, CultureInfo.InvariantCulture) + "'). Allowed values: " +
                                            string.Join(", ", allowed.Take(40)) + (allowed.Count > 40 ? " ..." : ""));
            return ToolResult.FromText(owner + "." + p.Name + " = " + ValueToJson(p.Value));
        }

        /// <summary>Step values of a property (found by reflection: the step property types differ between VC versions).</summary>
        private static List<string> AllowedValues(IProperty p)
        {
            var list = new List<string>();
            try
            {
                System.Collections.IEnumerable direct = p.AllowedValues as System.Collections.IEnumerable;
                if (direct != null)
                    foreach (object v in direct)
                        if (v != null) list.Add(Convert.ToString(v, CultureInfo.InvariantCulture));
                if (list.Count > 0) return list;
            }
            catch (Exception)
            {
            }
            foreach (string name in new[] { "AllowedValues", "StepValues" })
            {
                try
                {
                    System.Reflection.PropertyInfo pi = p.GetType().GetProperty(name);
                    System.Collections.IEnumerable values = pi != null ? pi.GetValue(p, null) as System.Collections.IEnumerable : null;
                    if (values == null || values is string) continue;
                    foreach (object v in values)
                        if (v != null) list.Add(Convert.ToString(v, CultureInfo.InvariantCulture));
                    if (list.Count > 0) return list;
                }
                catch (Exception)
                {
                }
            }
            return list;
        }

        private static string NormValue(string s)
        {
            return new string((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        }

        private static ToolResult SetTransform(JObject a)
        {
            ISimComponent c = FindComponent(Str(a, "component", true));
            Matrix m = c.TransformationInWorld;
            Vector3 p = m.GetP();
            Vector3 wpr = m.GetWPR();

            p = new Vector3(Num(a, "x") ?? p.X, Num(a, "y") ?? p.Y, Num(a, "z") ?? p.Z);
            wpr = new Vector3(Num(a, "rx") ?? wpr.X, Num(a, "ry") ?? wpr.Y, Num(a, "rz") ?? wpr.Z);

            m.SetWPR(wpr);
            m.SetP(p);
            UndoHelper.Run(scope =>
            {
                UndoHelper.SetTransform(scope, c, m);
                return true;
            });
            App.SetLayoutModified();

            JObject o = Transform(c.TransformationInWorld);
            o.AddFirst(new JProperty("name", c.Name));
            return ToolResult.FromJson(o);
        }

        private static Uri ToUri(string path)
        {
            if (path.Contains("://")) return new Uri(path);
            string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
            return new Uri(full);
        }

        private static ToolResult AddComponent(JObject a)
        {
            string path = Str(a, "path", true);
            Uri uri = ToUri(path);
            if (uri.IsFile && !File.Exists(uri.LocalPath)) throw new FileNotFoundException("File not found: " + uri.LocalPath);

            var position = new Vector3(Num(a, "x") ?? 0, Num(a, "y") ?? 0, Num(a, "z") ?? 0);
            string newName = Str(a, "name");
            string nameRefused = null, keptName = null;
            ISimComponent renamed = null;
            // One undo entry: undo removes the loaded components, redo restores them (with the new name)
            ISimComponent[] loaded = UndoHelper.Run(scope =>
            {
                ISimComponent[] result = App.LoadLayout(uri, position);
                if (result != null && result.Length > 0)
                {
                    if (!string.IsNullOrEmpty(newName))
                    {
                        // a model may bring attached components (e.g. a wrapper with its film): the name goes to the one on top
                        List<ISimComponent> roots = result.Where(c => !result.Any(o => o != c && IsAttachedTo(c, o))).ToList();
                        // VC refuses some names ("must be unique within all components and layouts") even in an empty
                        // layout, e.g. a name used inside the model: keep its own name and say so, instead of an error
                        // that leaves the loaded component in the layout
                        if (roots.Count == 1)
                        {
                            try { roots[0].Name = newName; }
                            catch (Exception ex) { nameRefused = ex.Message; keptName = roots[0].Name; renamed = roots[0]; }
                        }
                    }
                    UndoHelper.AddCreated(scope, World, result);
                }
                return result;
            });
            if (loaded == null || loaded.Length == 0)
                return ToolResult.FromText("No component was loaded. See vc_get_messages.", true);

            if (renamed != null)
            {
                // seen with a wrapper model that brings attached components: refused inside the load, accepted afterwards
                try { renamed.Name = newName; nameRefused = null; }
                catch (Exception ex)
                {
                    // VC's Python API accepts the same name at once (C# checks it against the model's own layout)
                    try
                    {
                        PythonRunner.Call("rename_component", new JObject { ["component"] = renamed.Name, ["name"] = newName });
                        nameRefused = renamed.Name == newName ? null : ex.Message;
                    }
                    catch (Exception ex2) { nameRefused = ex.Message + " / " + ex2.Message; }
                }
            }

            var arr = new JArray();
            foreach (ISimComponent c in loaded)
            {
                JObject o = Transform(c.TransformationInWorld);
                o.AddFirst(new JProperty("name", c.Name));
                arr.Add(o);
            }
            var res = new JObject { ["loaded"] = arr };
            if (nameRefused != null)
                res["warning"] = "VC refused the name '" + newName + "' (" + nameRefused + "); the component keeps the name '" +
                                 keptName + "'. Use that name, or delete it and load it again with another name.";
            return ToolResult.FromJson(res);
        }

        // ---------------------------------------------------------------- Layout

        private static ToolResult LoadLayout(JObject a)
        {
            Uri uri = ToUri(Str(a, "path", true));
            if (uri.IsFile && !File.Exists(uri.LocalPath)) throw new FileNotFoundException("File not found: " + uri.LocalPath);
            ISimComponent[] loaded;
            if (Bool(a, "merge"))
            {
                // Merging is undoable like adding components; replacing the layout is not
                loaded = UndoHelper.Run(scope =>
                {
                    ISimComponent[] result = App.LoadLayout(uri);
                    if (result != null) UndoHelper.AddCreated(scope, World, result);
                    return result;
                });
            }
            else
            {
                App.CloseLayout();
                LayoutWatch.Replaced();
                loaded = App.LoadLayout(uri);
            }
            return ToolResult.FromText("Loaded: " + DisplayPath(uri) + " (" + (loaded != null ? loaded.Length : 0) + " components, total " +
                                       World.Components.Count + " in the layout).");
        }

        private static ToolResult SaveLayout(JObject a)
        {
            string path = Str(a, "path");
            Uri uri;
            if (string.IsNullOrEmpty(path))
            {
                uri = World.SourceUri;
                if (uri == null) throw new ArgumentException("The layout has never been saved; please specify 'path'.");
            }
            else
            {
                if (!path.EndsWith(".vcmx", StringComparison.OrdinalIgnoreCase) && !path.Contains("://")) path += ".vcmx";
                uri = ToUri(path);
                if (uri.IsFile) Directory.CreateDirectory(Path.GetDirectoryName(uri.LocalPath));
            }
            App.SaveLayout(uri);
            return ToolResult.FromText("Saved: " + DisplayPath(uri) +
                                       (string.IsNullOrEmpty(path) ? " (no path given: saved to the file of the open layout)" : ""));
        }

        public static Uri CurrentLayoutUri()
        {
            return World.SourceUri;
        }

        public static string DisplayLayoutPath(Uri uri)
        {
            return DisplayPath(uri);
        }

        /// <summary>Readable file path of a URI: decoded, and '+' for spaces (as in VC's own layout URIs) turned back.</summary>
        private static string DisplayPath(Uri uri)
        {
            string p = Uri.UnescapeDataString(uri.IsFile ? uri.LocalPath : uri.ToString());
            if (uri.IsFile && p.Contains("+") && !File.Exists(p) && File.Exists(p.Replace('+', ' '))) p = p.Replace('+', ' ');
            return p;
        }

        // ---------------------------------------------------------------- Messages, screenshot, commands

        private static ToolResult GetMessages(JObject a)
        {
            int count = (int)(Num(a, "count") ?? 30);
            MessageLevel min = MessageLevel.Info;
            string level = Str(a, "min_level");
            if (!string.IsNullOrEmpty(level)) min = (MessageLevel)Enum.Parse(typeof(MessageLevel), level, true);

            IMessageService service = IoC.Get<IMessageService>();
            string contains = Str(a, "contains");
            List<VisualComponents.Create3D.Message> messages = service.Messages.Where(m => m.Level >= min &&
                (string.IsNullOrEmpty(contains) || (m.Text ?? "").IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            int hidden = 0;
            if (!Bool(a, "include_noise"))
            {
                List<System.Text.RegularExpressions.Regex> noise = KnownIssues.MessageNoise;
                int all = messages.Count;
                messages = messages.Where(m => !noise.Any(x => x.IsMatch(m.Text ?? ""))).ToList();
                // only the noise among the messages that would have been listed counts
                hidden = all - messages.Count;
            }
            var lines = messages.Skip(Math.Max(0, messages.Count - count))
                .Select(m => m.ClockTime.ToString("HH:mm:ss") + " [" + m.Level + "] " + m.Text).ToList();
            if (hidden > 0) lines.Add("(" + hidden + " known noise message(s) hidden, e.g. robot controller communication start-up; include_noise=true shows them)");
            string text = string.Join("\n", lines);
            return ToolResult.FromText(text.Length == 0 ? "(no messages)" : text);
        }

        private static ToolResult DeleteComponents(JObject a)
        {
            var targets = new List<ISimComponent>();
            if (Bool(a, "all"))
            {
                var keep = new HashSet<string>(((a["keep"] as JArray) ?? new JArray()).Select(t => FindComponent(t.ToString()).Name));
                // top-level components only: attached ones are deleted with their parent
                targets = World.Components.Where(c => !keep.Contains(c.Name) &&
                                                      (c.RootNode == null || c.RootNode.Parent == null || c.RootNode.Parent.IsWorldRootNode ||
                                                       c.RootNode.Parent.Component == null)).ToList();
            }
            else
            {
                string one = Str(a, "name");
                if (!string.IsNullOrEmpty(one)) targets.Add(FindComponent(one));
                JArray names = a["names"] as JArray;
                if (names != null) targets.AddRange(names.Select(t => FindComponent(t.ToString())));
                if (targets.Count == 0) throw new ArgumentException("Give name, names or all=true.");
            }
            int before = World.Components.Count();
            var deleted = new List<string>();
            UndoHelper.Run(scope =>
            {
                foreach (ISimComponent c in targets.Distinct())
                {
                    // may already be gone with a parent deleted before
                    if (!World.Components.Contains(c)) continue;
                    deleted.Add(c.Name);
                    UndoHelper.DeleteComponent(scope, World, c);
                }
                return true;
            });
            int removed = before - World.Components.Count();
            if (deleted.Count == 1 && removed <= 1) return ToolResult.FromText("Component '" + deleted[0] + "' deleted.");
            return ToolResult.FromJson(new JObject
            {
                ["deleted"] = removed,
                ["names"] = new JArray(deleted.Take(100)),
                ["remaining"] = World.Components.Count(),
                ["note"] = Bool(a, "all") ? "Views, camera animator and annotations stay in the layout; one vc_undo restores everything." : "One vc_undo restores them."
            });
        }

        private static ToolResult Screenshot(JObject a)
        {
            uint width = (uint)Math.Max(64, Math.Min(4096, (int)(Num(a, "width") ?? 1280)));
            uint height = (uint)Math.Max(64, Math.Min(4096, (int)(Num(a, "height") ?? 720)));
            IApplication app = App;
            if (Bool(a, "fill") && app.ActiveWindow != null && app.ActiveWindow.Camera != null)
            {
                List<ISimComponent> visible = World.Components.Where(IsVisibleComponent).ToList();
                ICamera cam = app.ActiveWindow.Camera;
                if (visible.Count == 0) cam.FillWorld();
                else if (!FitCamera(cam, visible, 1.1)) cam.ChangeFocus(visible.Cast<IVisualObject>().ToList());
                cam.Update();
            }

            byte[] png = app.SurfaceToBuffer(ImageFormat.PNG, width, height);
            if (png == null || png.Length == 0) return ToolResult.FromText("The 3D view could not be rendered.", true);
            byte[] image = MakeOpaque(png);
            ToolResult shot = ToolResult.FromImage(image, "image/png");
            string savePath = Str(a, "save_path");
            if (!string.IsNullOrEmpty(savePath))
            {
                string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(savePath));
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                File.WriteAllBytes(full, image);
                shot.Content.Add(new JObject { ["type"] = "text", ["text"] = "Saved: " + full });
            }
            return shot;
        }

        /// <summary>VC delivers the image with alpha = 0 (fully transparent). Here it is re-encoded as opaque.</summary>
        private static byte[] MakeOpaque(byte[] png)
        {
            try
            {
                using (var input = new MemoryStream(png))
                {
                    var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(input,
                        System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                        System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                    var opaque = new System.Windows.Media.Imaging.FormatConvertedBitmap(
                        decoder.Frames[0], System.Windows.Media.PixelFormats.Bgr24, null, 0);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(opaque));
                    using (var output = new MemoryStream())
                    {
                        encoder.Save(output);
                        return output.ToArray();
                    }
                }
            }
            catch (Exception)
            {
                return png;
            }
        }

        private static ToolResult ListCommands(string filter)
        {
            ICommandRegistry registry = IoC.Get<ICommandRegistry>();
            var lines = new List<string>();
            foreach (IActionItem item in registry.Actions.OrderBy(i => i.Id))
            {
                string content = item.Content ?? "";
                if (!string.IsNullOrEmpty(filter) &&
                    (item.Id ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    content.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                lines.Add(item.Id + (content.Length > 0 ? "  -  " + content : ""));
            }
            return ToolResult.FromText(lines.Count == 0 ? "(no commands found)" : string.Join("\n", lines));
        }
    }
}
