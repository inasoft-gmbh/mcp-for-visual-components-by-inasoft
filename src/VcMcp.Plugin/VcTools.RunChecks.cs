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
    /// Checks shared by the blocking and the background simulation run: joint limits (switched on for an acceptance
    /// run, reported as errors there) and the cause of a run that stopped by itself.
    /// </summary>
    public static partial class VcTools
    {
        /// <summary>
        /// Listens to VC's joint limit events during a run. With acceptance=true (detect_collisions) the value test is
        /// switched on for the run if VC's setting has it off: VC's joint limit tests are off by default, and a run
        /// without them reports a robot that folds through itself as "no collision". Restored by Stop().
        /// </summary>
        private sealed class JointLimitWatch
        {
            private ISimulation simulation;
            private JointLimitTests previous;
            private JointLimitTestSettings previousActions;
            private EventHandler<JointLimitExceededEventArgs> handler;
            public bool SwitchedOn { get; private set; }
            public bool TestsOn { get; private set; }

            /// <summary>UI thread.</summary>
            public static JointLimitWatch Start(ISimulation simulation, SimRunMonitor monitor, bool acceptance)
            {
                var w = new JointLimitWatch { simulation = simulation, previous = simulation.JointLimitTests, previousActions = simulation.JointLimitTestSettings };
                if (acceptance && (w.previous & JointLimitTests.Value) == 0)
                {
                    // VC keeps the tests only while an action is set (without one they read back as none)
                    if (w.previousActions == JointLimitTestSettings.None)
                        simulation.JointLimitTestSettings = JointLimitTestSettings.MessagePanelOutput;
                    simulation.JointLimitTests = w.previous | JointLimitTests.Value;
                    w.SwitchedOn = true;
                }
                w.TestsOn = simulation.JointLimitTests != JointLimitTests.None;
                // possibly raised on the simulation thread
                w.handler = (s, e) =>
                {
                    try
                    {
                        IJoint joint = e.Joint;
                        string component = null;
                        try { component = joint.Controller.Node.Component.Name; } catch (Exception) { }
                        monitor.AddJointLimit(component, joint != null ? joint.Name : "?", e.FailedTest.ToString(), e.Value, e.LimitValue,
                            SafeElapsed(simulation));
                    }
                    catch (Exception)
                    {
                    }
                };
                simulation.JointLimitExceeded += w.handler;
                return w;
            }

            /// <summary>UI thread. Safe to call twice.</summary>
            public void Stop()
            {
                if (simulation == null) return;
                try { simulation.JointLimitExceeded -= handler; } catch (Exception) { }
                if (SwitchedOn)
                {
                    try { simulation.JointLimitTests = previous; } catch (Exception) { }
                    try { simulation.JointLimitTestSettings = previousActions; } catch (Exception) { }
                }
                simulation = null;
            }
        }

        /// <summary>Joint limits into the result; in an acceptance run they are errors and decide acceptance_passed.</summary>
        private static void ReportJointLimits(JObject r, SimRunMonitor monitor, JointLimitWatch watch, bool acceptance, List<string> notes)
        {
            bool testsOn = watch != null && watch.TestsOn;
            JArray limits = monitor.JointLimitList();
            if (testsOn || limits.Count > 0)
                r["joint_limits_exceeded"] = limits;
            else
                notes.Add("Joint limit tests are off in VC, so exceeded joint limits are not reported (enable them with vc_simulation_settings " +
                          "joint_limit_tests, or use detect_collisions=true for an acceptance run: it switches the value test on).");
            if (!acceptance) return;
            if (watch != null && watch.SwitchedOn)
                notes.Add("Acceptance run: VC's joint limit value test was switched on for this run and switched off again afterwards.");
            var errors = new JArray();
            foreach (JObject o in limits)
                errors.Add("Joint limit exceeded: " + (string)o["component"] + " " + (string)o["joint"] + " (" + (string)o["test"] + ") " +
                           (string)o["value"] + " beyond " + (string)o["limit"] + ", first at t=" + (string)o["first_at_s"] + " s, " +
                           (string)o["count"] + " time(s). The motion is not possible on the real robot.");
            if (errors.Count > 0) r["errors"] = errors;
            r["acceptance_passed"] = errors.Count == 0 && !monitor.HasCollision;
        }

        /// <summary>
        /// Why a run stopped before its target time: joint limit stop, collision, an error message, a Halt statement,
        /// otherwise "paused without a recorded cause" (pause button or a script that paused the simulation).
        /// </summary>
        private static string StopCause(ISimulation simulation, SimRunMonitor monitor, int messageCount)
        {
            double t = SafeElapsed(simulation);
            string at = " (at t=" + Seconds(t) + " s)";
            try
            {
                if (monitor.HasJointLimits && (simulation.JointLimitTestSettings & JointLimitTestSettings.StopAtLimit) != 0)
                {
                    JObject first = monitor.JointLimitList().OfType<JObject>().FirstOrDefault();
                    return "The simulation stopped at a joint limit" + at + (first != null ? ": " + (string)first["component"] + " " + (string)first["joint"] : "") +
                           " (VC's joint limit action 'stop' is on).";
                }
            }
            catch (Exception)
            {
            }
            try
            {
                var msgs = IoC.Get<IMessageService>().Messages.Skip(messageCount).ToList();
                int error = msgs.FindLastIndex(m => m.Level >= MessageLevel.Error);
                if (error >= 0) return "The simulation stopped after an error" + at + ": " + Shorten(msgs[error].Text, 200);
                int halt = msgs.FindLastIndex(m => (m.Text ?? "").IndexOf("halt", StringComparison.OrdinalIgnoreCase) >= 0);
                if (halt >= 0) return "The simulation was halted by a program" + at + ": " + Shorten(msgs[halt].Text, 200);
            }
            catch (Exception)
            {
            }
            if (monitor.CollisionEvents > 0)
                return "The simulation stopped" + at + " after a collision event (a collision detector with 'stop on collision' or a script): " + monitor.FirstCollision();
            return "The simulation was paused in VC" + at + " without a recorded cause: no error message, no joint limit stop, no collision. " +
                   "Usually the pause button in VC, or a component script that pauses the simulation (e.g. getSimulation().halt()).";
        }

        private static string Shorten(string s, int max)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ");
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }
    }
}
