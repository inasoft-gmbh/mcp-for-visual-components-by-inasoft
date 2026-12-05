// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Caliburn.Micro;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// Long simulation runs in the background (vc_simulation_run background=true): the call returns at once with a
    /// run id, the run continues in VC, vc_simulation_status reports progress and the result. A timer checks the stop
    /// conditions (target time, a message matching a pattern, a Python expression) and restores the speed afterwards.
    /// </summary>
    public static partial class VcTools
    {
        private sealed class BackgroundRun
        {
            public string Id;
            public double StartTime, Target, PreviousSpeed;
            public int MessageCount;
            public Regex StopMessage;
            public string StopWhen;
            public string State = "running";       // running | finished | stopped
            public string StopReason;
            public Stopwatch Watch = new Stopwatch();
            public Timer Timer;
            public JObject Result;
            public int Busy;
            public double LastWhenCheck = double.NegativeInfinity;
            public RunExtras Extras;
            public JObject Args;
            public CollisionCheck Collisions;
            public JointLimitWatch Joints;
            public bool Acceptance;
            public readonly SimRunMonitor Monitor = new SimRunMonitor();
            public readonly List<string> SetupNotes = new List<string>();
        }

        private static BackgroundRun backgroundRun;
        private static readonly object BackgroundSync = new object();

        // ---------------------------------------------------------------- Extras of a run (blocking and background)

        /// <summary>What a run switched on and must switch off again: script watch, camera animator, recordings.</summary>
        private sealed class RunExtras
        {
            public bool Watch, Video, Pdf;
            public JArray AnimationPrevious;
        }

        /// <summary>UI thread, before the simulation starts.</summary>
        private static RunExtras StartRunExtras(JObject a)
        {
            var x = new RunExtras();
            try
            {
                JArray watch = a["watch"] as JArray;
                if (watch != null && watch.Count > 0)
                {
                    PythonRunner.Call("script_watch", new JObject { ["action"] = "start", ["watch"] = watch, ["max_samples"] = a["watch_max_samples"] });
                    x.Watch = true;
                }
                JToken anim = a["camera_animation"];
                if (anim != null && anim.Type == JTokenType.Boolean)
                {
                    JToken r = PythonRunner.Call("view_animation_enabled", new JObject { ["enabled"] = (bool)anim });
                    if (((int?)r["animators"] ?? 0) > 0) x.AnimationPrevious = r["previous"] as JArray;
                }
                string video = Str(a, "record_video");
                if (!string.IsNullOrEmpty(video))
                {
                    PythonRunner.Call("record", new JObject
                    {
                        ["kind"] = "video", ["action"] = "start", ["path"] = video,
                        ["width"] = a["video_width"], ["height"] = a["video_height"], ["fps"] = a["video_fps"]
                    });
                    x.Video = true;
                }
                string pdf = Str(a, "record_pdf");
                if (!string.IsNullOrEmpty(pdf))
                {
                    PythonRunner.Call("record", new JObject { ["kind"] = "pdf", ["action"] = "start", ["path"] = pdf });
                    x.Pdf = true;
                }
            }
            catch (Exception)
            {
                StopRunExtras(x, null);
                throw;
            }
            return x;
        }

        /// <summary>UI thread, after the run (r = result, or null when only cleaning up). Safe to call twice.</summary>
        private static void StopRunExtras(RunExtras x, JObject r)
        {
            if (x == null) return;
            if (x.Video)
            {
                x.Video = false;
                try
                {
                    JToken v = PythonRunner.Call("record", new JObject { ["kind"] = "video", ["action"] = "stop" });
                    if (r != null)
                    {
                        r["video"] = v["file"];
                        if (v["note"] != null) r["video_note"] = v["note"];
                    }
                }
                catch (Exception ex) { if (r != null) r["video_error"] = ex.Message; }
            }
            if (x.Pdf)
            {
                x.Pdf = false;
                try
                {
                    JToken v = PythonRunner.Call("record", new JObject { ["kind"] = "pdf", ["action"] = "stop" });
                    if (r != null) r["pdf"] = v["file"];
                }
                catch (Exception ex) { if (r != null) r["pdf_error"] = ex.Message; }
            }
            if (x.Watch)
            {
                x.Watch = false;
                try
                {
                    JToken w = PythonRunner.Call("script_watch", new JObject { ["action"] = "stop" });
                    if (r != null) r["watch"] = w["watch"];
                }
                catch (Exception ex) { if (r != null) r["watch_error"] = ex.Message; }
            }
            if (x.AnimationPrevious != null)
            {
                try { PythonRunner.Call("view_animation_restore", new JObject { ["previous"] = x.AnimationPrevious }); } catch (Exception) { }
                x.AnimationPrevious = null;
            }
        }

        /// <summary>New Output messages of a run (Info and above) without known noise; notes say how many were hidden.</summary>
        private static JArray RunMessages(JObject a, int fromIndex, List<string> notes)
        {
            var rx = new List<Regex>();
            // messages that appear in every run and say nothing about the layout (known_pitfalls.json, message_noise)
            if (!Bool(a, "all_messages") && !Bool(a, "include_noise"))
            {
                rx.AddRange(KnownIssues.MessageNoise);
                JArray hide = a["hide_messages"] as JArray;
                if (hide != null)
                    foreach (JToken h in hide)
                    {
                        try { rx.Add(new Regex(h.ToString(), RegexOptions.IgnoreCase)); }
                        catch (ArgumentException) { throw new ArgumentException("hide_messages: invalid regular expression '" + h + "'."); }
                    }
            }
            var all = IoC.Get<IMessageService>().Messages.Skip(fromIndex).Where(m => m.Level >= MessageLevel.Info).ToList();
            var shown = all.Where(m => !rx.Any(x => x.IsMatch(m.Text ?? ""))).ToList();
            if (all.Count > shown.Count && notes != null)
                notes.Add((all.Count - shown.Count) + " known irrelevant message(s) hidden (e.g. robot controller communication start-up); " +
                          "include_noise=true shows them.");
            return new JArray(shown.Skip(Math.Max(0, shown.Count - 40)).Select(m => "[" + m.Level + "] " + m.Text));
        }

        /// <summary>Real seconds a blocking vc_simulation_run waits at most; MCP clients such as Claude Desktop give up
        /// after about 140 s, and a call that times out on the client side must not leave a changed state behind.</summary>
        private const int MaxBlockingWait = 110;

        private static ToolResult StartBackgroundRun(JObject a, int timeout)
        {
            bool stopOnCollision = Bool(a, "stop_on_collision");
            bool detectCollisions = stopOnCollision || Bool(a, "detect_collisions");
            bool recording = !string.IsNullOrEmpty(Str(a, "record_video")) || !string.IsNullOrEmpty(Str(a, "record_pdf"));
            lock (BackgroundSync)
            {
                if (backgroundRun != null && backgroundRun.State == "running")
                    throw new ArgumentException("A background run is active (" + backgroundRun.Id + "). Check it with vc_simulation_status " +
                                                "or stop it with vc_simulation_status action=stop.");
            }
            double? duration = Num(a, "duration_s");
            double? until = Num(a, "until_s");
            if (!duration.HasValue && !until.HasValue) throw new ArgumentException("Please specify duration_s or until_s.");
            string pattern = Str(a, "stop_on_message");
            var run = new BackgroundRun
            {
                Id = "run-" + DateTime.Now.ToString("HHmmss"),
                StopMessage = string.IsNullOrEmpty(pattern) ? null : new Regex(pattern, RegexOptions.IgnoreCase),
                StopWhen = Str(a, "stop_when"),
                Args = a,
                Acceptance = detectCollisions
            };
            double speed = Math.Max(0.01, Math.Min(1000, Num(a, "speed_factor") ?? (recording ? 1 : detectCollisions ? 5 : 20)));
            double? warmup = Num(a, "warmup_s");
            string lost = null;
            VcDispatcher.Invoke(() =>
            {
                ISimulationService sim = IoC.Get<ISimulationService>();
                if (Bool(a, "reset")) { ResetSimulationIfNeeded(); lost = TakeLostChangesWarning(); }
                ISimulation simulation = App.Simulation;
                run.StartTime = simulation.Elapsed;
                run.Target = until ?? (run.StartTime + duration.Value);
                if (run.Target <= run.StartTime)
                    throw new ArgumentException("The simulation time is already " + R(run.StartTime) + " s; until_s must be greater (or use reset=true).");
                run.MessageCount = IoC.Get<IMessageService>().Messages.Count;
                run.PreviousSpeed = sim.SpeedFactor;
                if (sim.IsSimulationRunning) sim.PauseSimulation();
                sim.SpeedFactor = speed;
                if (warmup.HasValue) simulation.WarmupTime = Math.Max(0, warmup.Value);
                run.Extras = StartRunExtras(a);
                try
                {
                    // collision check as in a blocking run; the report comes with the result (vc_simulation_status)
                    if (detectCollisions)
                        run.Collisions = CollisionCheck.Setup(a, World, simulation, run.Monitor, run.SetupNotes, stopOnCollision);
                    run.Joints = JointLimitWatch.Start(simulation, run.Monitor, detectCollisions);
                    StatusBarStart("MCP: background run to t=" + Seconds(run.Target) + " s");
                    StartSimulation(run.Target);
                }
                catch (Exception)
                {
                    StopRunExtras(run.Extras, null);
                    run.Collisions?.Dispose();
                    run.Joints?.Stop();
                    sim.SpeedFactor = run.PreviousSpeed;
                    throw;
                }
                return true;
            }, timeout);
            run.Watch.Start();
            lock (BackgroundSync) backgroundRun = run;
            run.Timer = new Timer(_ => PollBackgroundRun(run), null, 500, 500);
            var started = new JObject
            {
                ["run_id"] = run.Id,
                ["state"] = "running",
                ["from_s"] = R(run.StartTime),
                ["to_s"] = R(run.Target),
                ["speed_factor"] = speed,
                ["note"] = "The run continues in Visual Components. Ask vc_simulation_status for progress and the result " +
                           "(not more often than every 10-30 s real time); action=stop ends it early. Do not change the layout meanwhile."
            };
            if (lost != null) started["warning"] = lost;
            return ToolResult.FromJson(started);
        }

        private static void PollBackgroundRun(BackgroundRun run)
        {
            if (Interlocked.Exchange(ref run.Busy, 1) == 1) return;
            try
            {
                if (run.State != "running") return;
                string reason = null;
                VcDispatcher.Invoke(() =>
                {
                    ISimulationService sim = IoC.Get<ISimulationService>();
                    double t = App.Simulation.Elapsed;
                    run.Collisions?.Test(t);
                    if (t >= run.Target - 0.05) reason = "Target time reached";
                    else if (run.Collisions != null && run.Collisions.StopOnCollision && run.Monitor.HasCollision)
                        reason = "Stopped at the first collision (stop_on_collision): " + run.Monitor.FirstCollision();
                    else if (!sim.IsSimulationRunning && run.Watch.Elapsed.TotalSeconds > 1.5)
                        reason = StopCause(App.Simulation, run.Monitor, run.MessageCount);
                    if (reason == null && run.StopMessage != null)
                    {
                        var msgs = IoC.Get<IMessageService>().Messages;
                        for (int i = run.MessageCount; i < msgs.Count; i++)
                            if (run.StopMessage.IsMatch(msgs[i].Text ?? "")) { reason = "Message matched stop_on_message: " + msgs[i].Text; break; }
                    }
                    if (reason == null && !string.IsNullOrEmpty(run.StopWhen) && run.Watch.Elapsed.TotalSeconds - run.LastWhenCheck >= 1.0)
                    {
                        run.LastWhenCheck = run.Watch.Elapsed.TotalSeconds;
                        JObject r = PythonRunner.Run("result = bool(" + run.StopWhen + ")", true);
                        if (!((bool?)r["ok"] ?? false)) reason = "stop_when failed: " + ((string)r["error"] ?? "").Trim().Split('\n').Last();
                        else if ((bool?)r["result"] ?? false) reason = "stop_when became true: " + run.StopWhen;
                    }
                    StatusBarProgress((t - run.StartTime) / Math.Max(1e-6, run.Target - run.StartTime));
                    if (reason != null) FinishBackgroundRun(run, reason, "finished");
                    return true;
                }, 30);
            }
            catch (Exception ex)
            {
                try { VcDispatcher.Invoke(() => { FinishBackgroundRun(run, "Error while checking the run: " + ex.Message, "stopped"); return true; }, 30); }
                catch (Exception) { }
            }
            finally
            {
                Interlocked.Exchange(ref run.Busy, 0);
            }
        }

        /// <summary>UI thread. Pauses, restores the speed and collects the result.</summary>
        private static void FinishBackgroundRun(BackgroundRun run, string reason, string state)
        {
            if (run.State != "running") return;
            run.State = state;
            run.StopReason = reason;
            try { run.Timer?.Dispose(); } catch (Exception) { }
            run.Watch.Stop();
            ISimulationService sim = IoC.Get<ISimulationService>();
            if (sim.IsSimulationRunning) sim.PauseSimulation();
            sim.SpeedFactor = run.PreviousSpeed;
            ISimulation simulation = App.Simulation;
            simulation.RunTime = simulation.Elapsed + 86400;
            StatusBarDone();
            double end = simulation.Elapsed;
            var r = new JObject
            {
                ["stopped_because"] = reason,
                ["simulation_time_s"] = R(end),
                ["simulated_s"] = R(end - run.StartTime),
                ["real_time_s"] = Math.Round(run.Watch.Elapsed.TotalSeconds, 1),
                ["real_time_per_sim_second"] = end > run.StartTime ? Math.Round(run.Watch.Elapsed.TotalSeconds / (end - run.StartTime), 2) : 0
            };
            StopRunExtras(run.Extras, r);
            var notes = new List<string>(run.SetupNotes);
            if (run.Collisions != null)
            {
                run.Collisions.Test(end);
                run.Collisions.Report(r, notes);
                run.Collisions.Dispose();
            }
            run.Joints?.Stop();
            ReportJointLimits(r, run.Monitor, run.Joints, run.Acceptance, notes);
            r["new_messages"] = RunMessages(run.Args ?? new JObject(), run.MessageCount, notes);
            if (notes.Count > 0) r["notes"] = new JArray(notes);
            try { r["statistics"] = PythonRunner.Call("statistics", new JObject())["statistics"]; }
            catch (Exception ex) { r["statistics_error"] = ex.Message; }
            run.Result = r;
        }

        private static ToolResult SimulationStatusTool(JObject a, int timeout)
        {
            BackgroundRun run;
            lock (BackgroundSync) run = backgroundRun;
            string action = (Str(a, "action") ?? "status").ToLowerInvariant();
            if (run == null)
                return ToolResult.FromJson(VcDispatcher.Invoke(() => { var s = SimulationStatus(IoC.Get<ISimulationService>()); s["background_run"] = null; return s; }, timeout));
            if (action == "stop" && run.State == "running")
                VcDispatcher.Invoke(() => { FinishBackgroundRun(run, "Stopped with vc_simulation_status action=stop", "stopped"); return true; }, timeout);
            else if (action != "status" && action != "stop")
                throw new ArgumentException("Unknown action. Allowed: status, stop.");
            double waitS = Math.Min(Num(a, "wait_s") ?? 0, MaxBlockingWait);
            double waited = 0;
            if (action == "status" && waitS > 0 && run.State == "running")
            {
                // block until the run ends or a new collision occurs (fewer status calls)
                var w = Stopwatch.StartNew();
                bool hadCollision = run.Monitor.HasCollision;
                int collisions = run.Monitor.CollisionEvents;
                try
                {
                    while (run.State == "running" && w.Elapsed.TotalSeconds < waitS &&
                           (hadCollision ? run.Monitor.CollisionEvents == collisions : !run.Monitor.HasCollision))
                        VcDispatcher.Sleep(250);
                }
                catch (OperationCanceledException)
                {
                }
                waited = Math.Round(w.Elapsed.TotalSeconds, 1);
            }
            var o = new JObject { ["run_id"] = run.Id, ["state"] = run.State, ["from_s"] = R(run.StartTime), ["to_s"] = R(run.Target) };
            if (waitS > 0) o["waited_s"] = waited;
            if (run.State == "running")
            {
                VcDispatcher.Invoke(() =>
                {
                    double t = App.Simulation.Elapsed;
                    o["simulation_time_s"] = R(t);
                    o["progress"] = Math.Round((t - run.StartTime) / Math.Max(1e-6, run.Target - run.StartTime), 3);
                    o["real_time_s"] = Math.Round(run.Watch.Elapsed.TotalSeconds, 1);
                    if (t > run.StartTime + 0.01)
                    {
                        double perSim = run.Watch.Elapsed.TotalSeconds / (t - run.StartTime);
                        o["real_time_per_sim_second"] = Math.Round(perSim, 2);
                        o["estimated_remaining_real_s"] = Math.Round(perSim * (run.Target - t));
                    }
                    var msgs = IoC.Get<IMessageService>().Messages.Skip(run.MessageCount).Where(m => m.Level >= MessageLevel.Warning).ToList();
                    o["warnings_so_far"] = new JArray(msgs.Skip(Math.Max(0, msgs.Count - 10)).Select(m => "[" + m.Level + "] " + m.Text));
                    if (run.Collisions != null) o["collisions_so_far"] = run.Monitor.CollisionList();
                    return true;
                }, timeout);
            }
            else o["result"] = run.Result;
            return ToolResult.FromJson(o);
        }
    }
}
