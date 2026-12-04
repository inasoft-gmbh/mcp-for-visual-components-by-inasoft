// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Caliburn.Micro;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;
using VisualComponents.UX.Shared;

namespace VcMcp
{
    /// <summary>
    /// Via paths: inserts collision-free intermediate motions in front of a goal statement.
    /// Default: the plugin's own joint-space planner (plan_via_path in vcmcp_lib.py; uses only collision detectors and
    /// VC's motion interpolator). mode=vc/api: VC's API action item (ViaSolverApiActionItem), which checks the licence
    /// itself; mode=command: VC's "Solve via path" button command, whose message boxes are closed automatically.
    /// vc_path_check checks whole programs with the same sampling.
    /// </summary>
    public static partial class VcTools
    {
        private static void AddViaSolverTools(List<McpTool> tools)
        {
            tools.Add(new McpTool
            {
                Name = "vc_via_solver",
                Description =
                    "Plans a collision-free path to a robot motion statement and inserts intermediate joint motions (Via1, Via2 ...) " +
                    "between the previous motion and the goal. Default (mode=planner): the plugin's own planner searches the robot's " +
                    "joint space (RRT-Connect, every connection checked in small joint steps against the active collision detectors, " +
                    "optional clearance), smooths the path and verifies the result with VC's motion interpolator; it works for joint " +
                    "and linear goals (a linear goal keeps its straight approach). mode=vc uses VC's own via solver instead (its API for " +
                    "linear goals, the 'Solve via path' command for joint motions). Prerequisite: an active collision detector covering " +
                    "the robot (with its tool) and the obstacles (vc_collision_detector). Check whole programs with vc_path_check.",
                InputSchema = Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("index", "integer", "Index of the goal motion statement in the routine (not 0)"),
                    Prop("all", "boolean", "planner: solve every colliding motion of the program instead of one index (follows called " +
                        "routines and blocks; a subroutine's first motion starts from the caller's pose)"),
                    Prop("replace_vias", "boolean", "planner with all=true: first remove the via points of an earlier planning " +
                        "(joint motions named Via1, Via2 ...), e.g. after the gripper was added to the collision detector"),
                    Prop("routine", "string", "Routine (default Main)"),
                    Prop("path", "array", "Path into nested blocks, as for vc_robot_edit_program"),
                    Prop("mode", "string", "planner (default) | vc (VC's via solver) | api | command (explicit VC variants)", false,
                        "planner", "vc", "api", "command"),
                    Prop("clearance_mm", "number", "planner: minimum distance to obstacles in mm (default 0 = no contact)"),
                    Prop("max_time_s", "number", "planner: time limit for the search (default 20)"),
                    Prop("step_deg", "number", "planner: joint step for collision checks in degrees (default 1; smaller = finer, slower)"),
                    Prop("detectors", "array", "planner: names of the collision detectors to use (default: all active)"),
                    Prop("seed", "integer", "planner: random seed (same seed = same result)")),
                Handler = a =>
                {
                    string mode = (Str(a, "mode") ?? "planner").ToLowerInvariant();
                    bool all = Bool(a, "all") || a["index"] == null;
                    if (mode == "command" || mode == "api" || mode == "vc")
                    {
                        if (a["index"] == null) throw new ArgumentException("VC's via solver needs 'index' (one goal statement); all=true works with the planner.");
                        return mode == "command" ? ViaSolver(a) : ViaSolverApi(a);
                    }
                    return ToolResult.FromJson(PythonRunner.Call(all ? "plan_via_path_all" : "plan_via_path", a));
                }
            });

            tools.Add(LibTool("vc_path_check", "path_check", true,
                "Checks a robot program for collisions without running the simulation: moves the robot through the program exactly " +
                "as VC interpolates the motions (joint and linear) in small joint steps and tests the active collision detectors. " +
                "Follows called routines and every branch of If/While/Switch blocks. Reports per motion the first collision (time, " +
                "fraction, joint values, colliding parts) or motions VC cannot interpolate (unreachable), and warns if a gripper or " +
                "part attached to the robot is not covered by any detector. Blending zones are not considered; vc_simulation_run " +
                "with detect_collisions covers the real run.",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("routine", "string", "Routine (default Main)"),
                    Prop("path", "array", "Path into nested blocks, as for vc_robot_edit_program"),
                    Prop("from_index", "integer", "Only top-level statements of the routine from this index (its pose is the start)"),
                    Prop("to_index", "integer", "Only top-level statements up to this index"),
                    Prop("clearance_mm", "number", "Report also near misses closer than this distance in mm"),
                    Prop("step_deg", "number", "Joint step in degrees (default 1)"),
                    Prop("detectors", "array", "Names of the collision detectors (default: all active)"))));

            tools.Add(LibTool("vc_cycle_time", "cycle_time", true,
                "Cycle time of a robot program without simulation: the duration of every motion as VC's motion interpolator " +
                "computes it (speeds, accelerations, joint limits) plus delay statements; follows called routines and the first " +
                "branch of blocks. Returns the total, the time per routine and the largest contributors with their share. " +
                "Estimate: motions from standstill to standstill (blending would shorten the real run); waits for signals are " +
                "listed but not counted. Compare with vc_simulation_run for the real time.",
                Schema(
                    Prop("component", "string", "Name of the robot", true),
                    Prop("routine", "string", "Routine (default Main)"),
                    Prop("path", "array", "Path into nested blocks, as for vc_robot_edit_program"),
                    Prop("top", "integer", "Number of largest contributors (default 10)"),
                    Prop("all_statements", "boolean", "Also list every timed statement"))));
        }

        private const string ViaResultCommand = "VcMcpViaResult";

        /// <summary>
        /// Via solver through VC's own API action item (ViaSolverApiActionItem). The item checks the licence itself
        /// (the same licence features as the ribbon command) and writes its JSON result into a property of a Python
        /// command, which this plugin registers once.
        /// </summary>
        private static ToolResult ViaSolverApi(JObject a)
        {
            if (IoC.Get<ICommandRegistry>().FindItem("ViaSolverApiActionItem") == null)
                throw new ArgumentException("VC's via solver is not available in this installation.");
            IPythonCommand cmd = EnsureViaResultCommand();
            IProperty result = cmd.GetProperty("Result");
            if (result == null) throw new InvalidOperationException("The result command has no property 'Result'.");
            result.Value = "";

            int messageCount = IoC.Get<IMessageService>().Messages.Count;
            var args = (JObject)a.DeepClone();
            args["command"] = ViaResultCommand;
            JToken call = PythonRunner.Call("via_solve_api", args);
            if ((bool?)call["use_command"] == true)
            {
                // VC's API entry point checks the move to the goal as a linear motion. For a joint motion goal the
                // ribbon command is the correct solver, so use it instead.
                ToolResult viaCommand = ViaSolver(a);
                viaCommand.Content.Add(new JObject
                {
                    ["type"] = "text",
                    ["text"] = "Note: the goal is a joint motion. VC's via solver API checks linear motions only, so the " +
                               "'Solve via path' command was used (it inserts VC's via block)."
                });
                return viaCommand;
            }
            var messages = IoC.Get<IMessageService>().Messages.Skip(messageCount).Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

            string json = result.Value as string;
            if (string.IsNullOrWhiteSpace(json))
            {
                // some versions hand the result back through the action item's argument instead
                json = (call["returned"] as JArray)?.Select(t => (string)t).FirstOrDefault(t => t != null && t.TrimStart().StartsWith("{"));
            }
            var res = new JObject { ["vc_messages"] = new JArray(messages) };
            if (string.IsNullOrWhiteSpace(json))
            {
                res["solved"] = false;
                res["error"] = "VC's via solver returned no result. Usually the licence does not include the via solver " +
                               "(OLP feature) or no collision detector is active; see vc_messages.";
                return ToolResult.FromJson(res);
            }

            JObject output = JObject.Parse(json);
            JArray states = output["PathPositions"] as JArray ?? new JArray();
            string why = (string)output["WhyNotSolved"];
            res["why_not_solved"] = why;
            var start = ((JArray)call["input"]["StartJointValues"]).Select(t => (double)t).ToArray();
            var goal = ((JArray)call["input"]["GoalJointValues"]).Select(t => (double)t).ToArray();

            var via = new JArray();
            foreach (JObject s in states.OfType<JObject>())
            {
                double[] j = ((s["JointValues"] ?? s["RobotJointVals"]) as JArray)?.Select(t => (double)t).ToArray() ?? new double[0];
                if (j.Length == 0 || SameJoints(j, start) || SameJoints(j, goal)) continue;
                via.Add(new JObject { ["joints"] = new JArray(j), ["linear"] = (int?)s["MotionType"] == 1, ["motion_type"] = s["MotionType"] });
            }
            bool solved = states.Count > 0 && (string.IsNullOrEmpty(why) || why.IndexOf("Solved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                              why.IndexOf("NotNeeded", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                              why.IndexOf("WasOk", StringComparison.OrdinalIgnoreCase) >= 0);
            res["solved"] = solved;
            res["via_points"] = via.Count;
            if (solved && via.Count > 0)
            {
                var ins = (JObject)a.DeepClone();
                ins["states"] = via;
                res["inserted"] = PythonRunner.Call("via_insert_path", ins);
            }
            else if (solved)
            {
                res["note"] = "The direct path is already collision-free; nothing was inserted.";
            }
            res["statements_after"] = RobotStatements(a);
            return ToolResult.FromJson(res);
        }

        private static bool SameJoints(double[] x, double[] y)
        {
            if (x.Length < y.Length) return false;
            for (int i = 0; i < y.Length; i++)
                if (Math.Abs(x[i] - y[i]) > 1e-3) return false;
            return true;
        }

        /// <summary>Registers the small Python 3 command whose property 'Result' receives the via solver output.</summary>
        private static IPythonCommand EnsureViaResultCommand()
        {
            ICommandManager cm = App.CommandManager;
            IPythonCommand cmd = cm.FindPythonCommand(ViaResultCommand);
            if (cmd != null) return cmd;
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VcMcp", "commands");
            System.IO.Directory.CreateDirectory(dir);
            string file = System.IO.Path.Combine(dir, ViaResultCommand + ".py");
            System.IO.File.WriteAllText(file,
                "# Receives the result of VC's via solver API for the MCP plugin (property 'Result'). Not shown in the UI.\n" +
                "import vcCore as vc\n" +
                "cmd = vc.getCommand()\n" +
                "if cmd.Properties['Result'] is None:\n" +
                "    cmd.Properties.create(vc.vcPropertyType.STRING, 'Result')\n" +
                "def OnInit():\n" +
                "    cmd.Name = '" + ViaResultCommand + "'\n" +
                "def OnExecute():\n" +
                "    pass\n");
            cmd = cm.LoadPythonCommand(ViaResultCommand, file, ScriptLanguage.Python3);
            if (cmd == null) cmd = cm.FindPythonCommand(ViaResultCommand);
            if (cmd == null) throw new InvalidOperationException("Could not register the Python command " + ViaResultCommand + ".");
            return cmd;
        }

        private static ToolResult ViaSolver(JObject a)
        {
            IActionItem item = IoC.Get<ICommandRegistry>().FindItem("RunViaSolverActionItem");
            if (item == null)
                throw new ArgumentException("VC's via solver ('Solve via path') is not available in this installation or licence.");

            JToken sel = PythonRunner.Call("select_robot_statement", a);
            JToken before = RobotStatements(a);
            int messageCount = IoC.Get<IMessageService>().Messages.Count;

            var dialogs = new List<string>();
            DispatcherTimer watcher = StartDialogWatcher(dialogs);
            try
            {
                item.Execute();
            }
            finally
            {
                watcher.Stop();
            }

            JToken after = RobotStatements(a);
            var messages = IoC.Get<IMessageService>().Messages.Skip(messageCount).Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            int added = (after is JArray aa ? aa.Count : 0) - (before is JArray ba ? ba.Count : 0);
            bool solved = messages.Any(m => m.IndexOf("Solution found: True", StringComparison.OrdinalIgnoreCase) >= 0) ||
                          (added > 0 && !messages.Any(m => m.IndexOf("cannot be solved", StringComparison.OrdinalIgnoreCase) >= 0));
            return ToolResult.FromJson(new JObject
            {
                ["solved"] = solved,
                ["statements_added"] = added,
                ["goal"] = sel,
                ["vc_messages"] = new JArray(messages),
                ["dialogs_closed"] = new JArray(dialogs),
                ["statements_after"] = after
            });
        }

        private static JToken RobotStatements(JObject a)
        {
            JToken r = PythonRunner.Call("robot_info", new JObject { ["component"] = a["component"] });
            string routine = (string)a["routine"];
            foreach (JObject rt in (r["routines"] as JArray ?? new JArray()).OfType<JObject>())
            {
                string name = (string)rt["name"];
                if (string.IsNullOrEmpty(routine) ? name == "Main" : string.Equals(name, routine, StringComparison.OrdinalIgnoreCase))
                    return new JArray(((JArray)rt["statements"]).Select(s => (string)s["type"] + (s["positions"] != null ? " " + string.Join(",", s["positions"]) : "")));
            }
            return new JArray();
        }

        /// <summary>
        /// Closes message boxes that VC opens during a command (they would block the call) and keeps their text.
        /// The timer runs in the nested message loop of the modal dialog.
        /// </summary>
        private static DispatcherTimer StartDialogWatcher(List<string> texts)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += (s, e) =>
            {
                if (Application.Current == null) return;
                foreach (Window w in Application.Current.Windows.OfType<Window>().ToList())
                {
                    if (w == Application.Current.MainWindow || !w.IsVisible) continue;
                    if (w.GetType().Name.IndexOf("MessageBox", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    string text = string.Join(" ", TextsOf(w).Where(t => !string.IsNullOrWhiteSpace(t) && t != "OK").Distinct());
                    texts.Add(text);
                    try { w.DialogResult = true; } catch (Exception) { }
                    try { w.Close(); } catch (Exception) { }
                }
            };
            timer.Start();
            return timer;
        }

        private static IEnumerable<string> TextsOf(DependencyObject root)
        {
            if (root == null) yield break;
            if (root is TextBlock tb) yield return tb.Text;
            else if (root is TextBox tx) yield return tx.Text;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
                foreach (string t in TextsOf(VisualTreeHelper.GetChild(root, i)))
                    yield return t;
        }
    }
}
