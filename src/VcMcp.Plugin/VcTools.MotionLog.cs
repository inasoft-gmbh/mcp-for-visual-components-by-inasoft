// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// vc_robot_motion_log: records the joint values of robots during a run and reports min/max per axis, exceeded
    /// limits (VC's own values, coupled limits included) and the motion type of each segment (straight line in space =
    /// LIN, otherwise PTP). Samples are taken when VC renders a frame, at least sample_s of simulation time apart.
    /// </summary>
    public static partial class VcTools
    {
        private static void AddMotionLogTools(List<McpTool> tools)
        {
            tools.Add(new McpTool
            {
                Name = "vc_robot_motion_log",
                Description =
                    "Runs the simulation (like vc_simulation_run, blocking, max 110 s real time) and records the joint values of robots " +
                    "with a fixed minimum spacing in simulation time. Reports per robot: min/max of every axis, exceeded joint limits as " +
                    "VC evaluates them (also coupled limits of palletizers, e.g. J3 depends on J2) with first time and worst value, and the " +
                    "motion segments between stops with their type (LIN = straight line of the flange, PTP = other), length, J1 change " +
                    "and how close the flange came to the J1 axis (a path through the robot). Use it after an acceptance run to look at " +
                    "what the robot really does; metrics alone do not show a robot that folds through itself.",
                InputSchema = Schema(
                    Prop("robots", "array", "Robot components to record (default: all robots)"),
                    Prop("duration_s", "number", "Run this many seconds of simulation time"),
                    Prop("until_s", "number", "Alternatively: run until this simulation time"),
                    Prop("reset", "boolean", "Reset first and start at 0"),
                    Prop("sample_s", "number", "Minimum spacing of the samples in simulation seconds (default 0.05)"),
                    Prop("speed_factor", "number", "Speed of the run (default 2; samples come with the rendered frames, so a lower speed gives finer samples)"),
                    Prop("include_samples", "boolean", "Also return the samples (thinned to at most 400 per robot)")),
                Background = MotionLogTool
            });
        }

        private static ToolResult MotionLogTool(JObject a, int timeout)
        {
            JArray names = a["robots"] as JArray;
            double sample = Math.Max(0.001, Num(a, "sample_s") ?? 0.05);
            MotionLog log = VcDispatcher.Invoke(() => MotionLog.Create(World, names, sample, Bool(a, "include_samples")), timeout);
            var run = new JObject();
            foreach (string k in new[] { "duration_s", "until_s", "reset" })
                if (a[k] != null) run[k] = a[k].DeepClone();
            run["speed_factor"] = Num(a, "speed_factor") ?? 2;
            return SimulationRunCore(run, timeout, log);
        }

        private sealed class MotionLog : IRunObserver
        {
            private const int MaxSamples = 50000;

            private sealed class RobotLog
            {
                public string Name;
                public List<IJoint> Joints;
                public ISimNode Flange;
                public double AxisX, AxisY;
                public readonly List<double> T = new List<double>();
                public readonly List<double[]> Q = new List<double[]>();
                public readonly List<double[]> P = new List<double[]>();
                public double[] Min, Max;
                public readonly Dictionary<string, JObject> Violations = new Dictionary<string, JObject>();
                public double MaxGap;
            }

            private readonly List<RobotLog> robots = new List<RobotLog>();
            private double sampleS, last = double.NegativeInfinity;
            private bool includeSamples;
            private ISimulation simulation;
            private EventHandler<EventArgs> handler;
            private SimTicker ticker;

            /// <summary>UI thread.</summary>
            public static MotionLog Create(ISimWorld world, JArray names, double sampleS, bool includeSamples)
            {
                var log = new MotionLog { sampleS = sampleS, includeSamples = includeSamples };
                var wanted = names != null && names.Count > 0
                    ? new HashSet<string>(names.Select(x => (string)x), StringComparer.OrdinalIgnoreCase) : null;
                foreach (ISimComponent c in world.Components)
                {
                    if (wanted != null && !wanted.Contains(c.Name)) continue;
                    IRobotController rc = null;
                    try { IRobot robot = c.GetRobot(); rc = robot != null ? robot.RobotController : null; } catch (Exception) { }
                    if (rc == null || rc.Joints == null || rc.Joints.Count == 0)
                    {
                        if (wanted != null) throw new ArgumentException("'" + c.Name + "' is not a robot.");
                        continue;
                    }
                    var rl = new RobotLog { Name = c.Name, Joints = rc.Joints.ToList(), Flange = rc.FlangeNode };
                    try { Matrix m = c.RootNode.TransformationInWorld; rl.AxisX = m.Px; rl.AxisY = m.Py; } catch (Exception) { }
                    rl.Min = Enumerable.Repeat(double.PositiveInfinity, rl.Joints.Count).ToArray();
                    rl.Max = Enumerable.Repeat(double.NegativeInfinity, rl.Joints.Count).ToArray();
                    log.robots.Add(rl);
                }
                if (wanted != null && log.robots.Count < wanted.Count)
                    throw new ArgumentException("Robot(s) not found: " + string.Join(", ", wanted.Where(n => !log.robots.Any(r => string.Equals(r.Name, n, StringComparison.OrdinalIgnoreCase)))));
                if (log.robots.Count == 0) throw new ArgumentException("No robot in the layout.");
                return log;
            }

            /// <summary>UI thread, before the run starts.</summary>
            public void Start(ISimulation sim)
            {
                simulation = sim;
                handler = (s, e) => Sample(false);
                simulation.SimulationRender += handler;
                // frames are not rendered in every session: also sample by simulation time
                ticker = SimTicker.Start(sim, sampleS, t => Sample(false));
                Sample(true);
            }

            /// <summary>UI thread. Safe to call twice.</summary>
            public void Stop()
            {
                if (simulation == null) return;
                ticker?.Stop();
                try { simulation.SimulationRender -= handler; } catch (Exception) { }
                simulation = null;
            }

            private void Sample(bool force)
            {
                if (simulation == null) return;
                double t;
                try { t = simulation.Elapsed; } catch (Exception) { return; }
                if (!force && t - last < sampleS - 1e-9) return;
                foreach (RobotLog r in robots)
                {
                    try
                    {
                        if (r.T.Count > 0) r.MaxGap = Math.Max(r.MaxGap, t - r.T[r.T.Count - 1]);
                        var q = new double[r.Joints.Count];
                        for (int i = 0; i < q.Length; i++)
                        {
                            IJoint j = r.Joints[i];
                            double v = j.Value;
                            q[i] = v;
                            r.Min[i] = Math.Min(r.Min[i], v);
                            r.Max[i] = Math.Max(r.Max[i], v);
                            // VC evaluates the limit expressions (coupled limits) for the current joint values
                            double lo = j.MinValue, hi = j.MaxValue;
                            if (v < lo - 1e-6 || v > hi + 1e-6)
                            {
                                double limit = v < lo ? lo : hi;
                                JObject o;
                                if (!r.Violations.TryGetValue(j.Name, out o))
                                    r.Violations[j.Name] = o = new JObject { ["joint"] = j.Name, ["first_at_s"] = R(t), ["samples"] = 0, ["worst_value"] = R(v), ["limit"] = R(limit) };
                                o["samples"] = (int)o["samples"] + 1;
                                if (Math.Abs(v - limit) > Math.Abs((double)o["worst_value"] - (double)o["limit"]))
                                {
                                    o["worst_value"] = R(v);
                                    o["limit"] = R(limit);
                                    o["worst_at_s"] = R(t);
                                }
                                if (!string.IsNullOrEmpty(j.MinValueExpression) || !string.IsNullOrEmpty(j.MaxValueExpression))
                                    o["limits"] = (string.IsNullOrEmpty(j.MinValueExpression) ? R(lo).ToString(CultureInfo.InvariantCulture) : j.MinValueExpression) + " .. " +
                                               (string.IsNullOrEmpty(j.MaxValueExpression) ? R(hi).ToString(CultureInfo.InvariantCulture) : j.MaxValueExpression);
                            }
                        }
                        if (r.T.Count >= MaxSamples) continue;
                        Matrix f = r.Flange != null ? r.Flange.TransformationInWorld : Matrix.Identity;
                        r.T.Add(t);
                        r.Q.Add(q);
                        r.P.Add(new[] { f.Px, f.Py, f.Pz });
                    }
                    catch (Exception)
                    {
                    }
                }
                last = t;
            }

            /// <summary>UI thread, after the run.</summary>
            public void Report(JObject result)
            {
                Sample(true);
                var list = new JArray();
                foreach (RobotLog r in robots)
                {
                    var o = new JObject
                    {
                        ["robot"] = r.Name,
                        ["samples"] = r.T.Count,
                        ["sample_s"] = sampleS,
                        ["max_gap_s"] = R(r.MaxGap)
                    };
                    var axes = new JArray();
                    for (int i = 0; i < r.Joints.Count; i++)
                    {
                        IJoint j = r.Joints[i];
                        var ax = new JObject { ["joint"] = j.Name };
                        if (!double.IsInfinity(r.Min[i])) { ax["min"] = R(r.Min[i]); ax["max"] = R(r.Max[i]); }
                        ax["limit_min"] = string.IsNullOrEmpty(j.MinValueExpression) ? (JToken)R(j.MinValue) : j.MinValueExpression;
                        ax["limit_max"] = string.IsNullOrEmpty(j.MaxValueExpression) ? (JToken)R(j.MaxValue) : j.MaxValueExpression;
                        axes.Add(ax);
                    }
                    o["axes"] = axes;
                    o["limit_violations"] = new JArray(r.Violations.Values);
                    o["segments"] = Segments(r);
                    if (includeSamples)
                    {
                        int step = Math.Max(1, (int)Math.Ceiling(r.T.Count / 400.0));
                        var s = new JArray();
                        for (int k = 0; k < r.T.Count; k += step)
                            s.Add(new JObject { ["t"] = R(r.T[k]), ["joints"] = new JArray(r.Q[k].Select(x => R(x))), ["flange"] = new JArray(r.P[k].Select(x => R(x))) });
                        o["samples_list"] = s;
                    }
                    if (r.MaxGap > 5 * sampleS)
                        o["note"] = "Samples come with the rendered frames: the largest gap was " + R(r.MaxGap) + " s. Use a lower speed_factor for finer samples.";
                    list.Add(o);
                }
                result["motion_log"] = list;
                if (robots.Any(r => r.Violations.Count > 0))
                {
                    var errors = result["errors"] as JArray ?? new JArray();
                    foreach (RobotLog r in robots)
                        foreach (JObject v in r.Violations.Values)
                            errors.Add("Joint limit exceeded: " + r.Name + " " + (string)v["joint"] + " " + (string)v["worst_value"] + " beyond " +
                                       (string)v["limit"] + " (first at t=" + (string)v["first_at_s"] + " s)");
                    result["errors"] = errors;
                }
            }

            /// <summary>Motion between stops: a sample moves when the flange moved more than 0.5 mm or a joint more than 0.05 deg.</summary>
            private static JArray Segments(RobotLog r)
            {
                var segs = new JArray();
                int n = r.T.Count, k = 1;
                while (k < n && segs.Count < 100)
                {
                    if (!Moved(r, k)) { k++; continue; }
                    int start = k - 1;
                    while (k < n && Moved(r, k)) k++;
                    int end = k - 1;
                    double length = 0;
                    for (int i = start + 1; i <= end; i++) length += Dist(r.P[i], r.P[i - 1]);
                    double chord = Dist(r.P[end], r.P[start]);
                    if (length < 5) continue;                // reorientation or a small correction
                    double dev = 0, closest = double.PositiveInfinity;
                    for (int i = start; i <= end; i++)
                    {
                        dev = Math.Max(dev, LineDistance(r.P[i], r.P[start], r.P[end]));
                        closest = Math.Min(closest, Math.Sqrt(Sq(r.P[i][0] - r.AxisX) + Sq(r.P[i][1] - r.AxisY)));
                    }
                    bool lin = chord > 5 && dev <= Math.Max(1.0, 0.003 * chord);
                    segs.Add(new JObject
                    {
                        ["from_s"] = R(r.T[start]),
                        ["to_s"] = R(r.T[end]),
                        ["type"] = lin ? "LIN" : "PTP",
                        ["length_mm"] = R(length),
                        ["straight_distance_mm"] = R(chord),
                        ["max_deviation_from_line_mm"] = R(dev),
                        ["j1_change_deg"] = R(r.Q[end][0] - r.Q[start][0]),
                        ["closest_to_j1_axis_mm"] = R(closest)
                    });
                }
                return segs;
            }

            private static bool Moved(RobotLog r, int k)
            {
                if (Dist(r.P[k], r.P[k - 1]) > 0.5) return true;
                double[] a = r.Q[k], b = r.Q[k - 1];
                for (int i = 0; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) > 0.05) return true;
                return false;
            }

            private static double Sq(double x) { return x * x; }

            private static double Dist(double[] a, double[] b)
            {
                return Math.Sqrt(Sq(a[0] - b[0]) + Sq(a[1] - b[1]) + Sq(a[2] - b[2]));
            }

            private static double LineDistance(double[] p, double[] a, double[] b)
            {
                double[] ab = { b[0] - a[0], b[1] - a[1], b[2] - a[2] };
                double L2 = Sq(ab[0]) + Sq(ab[1]) + Sq(ab[2]);
                if (L2 < 1e-9) return Dist(p, a);
                double t = Math.Max(0, Math.Min(1, ((p[0] - a[0]) * ab[0] + (p[1] - a[1]) * ab[1] + (p[2] - a[2]) * ab[2]) / L2));
                return Dist(p, new[] { a[0] + t * ab[0], a[1] + t * ab[1], a[2] + t * ab[2] });
            }
        }
    }
}
