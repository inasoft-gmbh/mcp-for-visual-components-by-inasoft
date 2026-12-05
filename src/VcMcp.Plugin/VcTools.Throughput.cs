// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// vc_throughput: records when products leave (and enter) components during a run and reports the cycle time between
    /// them (mean, min, max, standard deviation) and parts per hour, optionally only after a warm-up. The counters of VC's
    /// statistics are read whenever a component changes its statistics state (exact simulation time) and every 0.1 s of
    /// simulation time (SimTicker). The same recorder gives vc_simulation_run with warmup_s the counts after the warm-up.
    /// </summary>
    public static partial class VcTools
    {
        /// <summary>Something that watches a blocking run: started before it, reported and stopped after it (UI thread).</summary>
        private interface IRunObserver
        {
            void Start(ISimulation sim);
            void Stop();
            void Report(JObject result);
        }

        private static void AddThroughputTools(List<McpTool> tools)
        {
            tools.Add(new McpTool
            {
                Name = "vc_throughput",
                Description =
                    "Throughput and cycle time: runs the simulation (like vc_simulation_run, blocking, max 110 s real time) and " +
                    "records the time stamps at which products leave (and enter) components. Reports per component: products out " +
                    "and in, time between products (mean, min, max, standard deviation) = cycle time, and parts per hour, " +
                    "counted after after_s (warm-up ignored). E.g. the time per pallet at the station that sends the loaded " +
                    "pallets on, or per part at a sink. Works for any flow (also Pick And Place Transport Controllers, which " +
                    "vc_cycle_time does not cover). For runs longer than the real-time limit raise speed_factor.",
                InputSchema = Schema(
                    Prop("components", "array", "Components to measure (default: all with products going through)"),
                    Prop("duration_s", "number", "Run this many seconds of simulation time"),
                    Prop("until_s", "number", "Alternatively: run until this simulation time"),
                    Prop("reset", "boolean", "Reset first and start at 0 (default true)"),
                    Prop("after_s", "number", "Count only products after this simulation time (warm-up), default 0"),
                    Prop("speed_factor", "number", "Speed of the run (default 50)"),
                    Prop("include_times", "boolean", "Also return the time stamps (at most 200 per component)")),
                Background = ThroughputTool
            });
        }

        private static ToolResult ThroughputTool(JObject a, int timeout)
        {
            JArray names = a["components"] as JArray;
            double after = Math.Max(0, Num(a, "after_s") ?? 0);
            var run = new JObject();
            foreach (string k in new[] { "duration_s", "until_s" })
                if (a[k] != null) run[k] = a[k].DeepClone();
            run["reset"] = a["reset"] == null || Bool(a, "reset");
            run["speed_factor"] = Num(a, "speed_factor") ?? 50;
            ThroughputLog log = VcDispatcher.Invoke(() => ThroughputLog.Create(World, names, after, false, Bool(a, "include_times")), timeout);
            return SimulationRunCore(run, timeout, log);
        }

        private sealed class ThroughputLog : IRunObserver
        {
            private const int MaxTimes = 100000;

            private sealed class Entry
            {
                public string Name;
                public IStatistics Stats;
                public EventHandler<StatisticsStateChangedEventArgs> Handler;
                public int Entered, Exited;
                public readonly List<double> In = new List<double>();
                public readonly List<double> Out = new List<double>();
            }

            private readonly List<Entry> entries = new List<Entry>();
            private readonly object sync = new object();
            private ISimulation simulation;
            private EventHandler<EventArgs> render;
            private SimTicker ticker;
            private double after, start, lastSample = double.NaN, maxGap;
            private bool warmupOnly, includeTimes, explicitNames;

            /// <summary>UI thread. warmupOnly: only the counts after 'after' for vc_simulation_run warmup_s.</summary>
            public static ThroughputLog Create(ISimWorld world, JArray names, double after, bool warmupOnly, bool includeTimes)
            {
                var log = new ThroughputLog { after = after, warmupOnly = warmupOnly, includeTimes = includeTimes };
                List<string> wanted = names != null && names.Count > 0 ? names.Select(t => (string)t).ToList() : null;
                log.explicitNames = wanted != null;
                foreach (ISimComponent c in world.Components)
                {
                    if (wanted != null && !wanted.Any(n => string.Equals(n, c.Name, StringComparison.OrdinalIgnoreCase))) continue;
                    IStatistics st = null;
                    try { st = c.Behaviors.OfType<IStatistics>().FirstOrDefault(); } catch (Exception) { }
                    if (st == null)
                    {
                        if (wanted != null) throw new ArgumentException(c.Name + " has no statistics behavior (no product counters).");
                        continue;
                    }
                    log.entries.Add(new Entry { Name = c.Name, Stats = st });
                }
                if (wanted != null && log.entries.Count < wanted.Count)
                    throw new ArgumentException("Component(s) not found: " + string.Join(", ", wanted.Where(n => !log.entries.Any(e => string.Equals(e.Name, n, StringComparison.OrdinalIgnoreCase)))));
                return log;
            }

            public void Start(ISimulation sim)
            {
                simulation = sim;
                try { start = sim.Elapsed; } catch (Exception) { }
                foreach (Entry e in entries)
                {
                    try
                    {
                        e.Entered = e.Stats.PartsEntered;
                        e.Exited = e.Stats.PartsExited;
                        // the state changes exactly when a process takes or passes on a product: exact time stamps
                        Entry entry = e;
                        e.Handler = (s, args) => Sample(entry, args.SimulationTime);
                        e.Stats.StateChanged += e.Handler;
                    }
                    catch (Exception)
                    {
                    }
                }
                render = (s, args) => SampleAll();
                simulation.SimulationRender += render;
                // frames are not rendered in every session: also sample by simulation time
                ticker = SimTicker.Start(sim, 0.1, t => SampleAll());
            }

            public void Stop()
            {
                if (simulation == null) return;
                SampleAll();
                ticker?.Stop();
                try { simulation.SimulationRender -= render; } catch (Exception) { }
                foreach (Entry e in entries)
                    if (e.Handler != null)
                        try { e.Stats.StateChanged -= e.Handler; } catch (Exception) { }
                simulation = null;
            }

            private void SampleAll()
            {
                if (simulation == null) return;
                double t;
                try { t = simulation.Elapsed; } catch (Exception) { return; }
                lock (sync)
                {
                    if (!double.IsNaN(lastSample)) maxGap = Math.Max(maxGap, t - lastSample);
                    lastSample = t;
                }
                foreach (Entry e in entries) Sample(e, t);
            }

            private void Sample(Entry e, double t)
            {
                try
                {
                    int entered = e.Stats.PartsEntered, exited = e.Stats.PartsExited;
                    lock (sync)
                    {
                        // a reset in between sets the counters back: start counting again from there
                        if (entered < e.Entered) e.Entered = entered;
                        if (exited < e.Exited) e.Exited = exited;
                        for (int k = e.Entered; k < entered && e.In.Count < MaxTimes; k++) e.In.Add(t);
                        for (int k = e.Exited; k < exited && e.Out.Count < MaxTimes; k++) e.Out.Add(t);
                        e.Entered = entered;
                        e.Exited = exited;
                    }
                }
                catch (Exception)
                {
                }
            }

            /// <summary>Time stamps of departures: products within 1 ms count as one (they left together).</summary>
            private static List<double> Departures(List<double> times)
            {
                var list = new List<double>();
                foreach (double t in times)
                    if (list.Count == 0 || t - list[list.Count - 1] > 1e-3) list.Add(t);
                return list;
            }

            public void Report(JObject result)
            {
                SampleAll();
                double end = start;
                try { end = simulation != null ? simulation.Elapsed : (double?)result["simulation_time_s"] ?? start; } catch (Exception) { }
                lock (sync)
                {
                    if (warmupOnly)
                    {
                        var counts = new JArray();
                        foreach (Entry e in entries)
                        {
                            int i = e.In.Count(x => x >= after), o = e.Out.Count(x => x >= after);
                            if (i == 0 && o == 0) continue;
                            counts.Add(new JObject { ["component"] = e.Name, ["entered"] = i, ["exited"] = o });
                        }
                        result["after_warmup"] = new JObject
                        {
                            ["from_s"] = R(after),
                            ["counts"] = counts,
                            ["note"] = "VC's counters PartsEntered/PartsExited in 'statistics' count from t=0; warm-up only affects the " +
                                       "percentages (busy, idle...). 'counts' are the products after the warm-up."
                        };
                        return;
                    }
                    var arr = new JArray();
                    double window = Math.Max(1e-9, end - Math.Max(start, after));
                    foreach (Entry e in entries)
                    {
                        List<double> outs = e.Out.Where(x => x >= after).ToList();
                        List<double> ins = e.In.Where(x => x >= after).ToList();
                        if (!explicitNames && outs.Count == 0 && ins.Count == 0) continue;
                        // a sink only takes products in: its cycle comes from the entries
                        List<double> basis = outs.Count >= ins.Count || outs.Count >= 2 ? outs : ins;
                        var o = new JObject
                        {
                            ["component"] = e.Name,
                            ["products_out"] = outs.Count,
                            ["products_in"] = ins.Count,
                            ["measured_on"] = ReferenceEquals(basis, outs) ? "out" : "in",
                            ["parts_per_hour"] = Math.Round(basis.Count / window * 3600.0, 1)
                        };
                        // products that leave together (a pallet with its parts attached, a batch) count as one departure
                        List<double> departures = Departures(basis);
                        if (departures.Count < basis.Count)
                        {
                            o["departures"] = departures.Count;
                            o["products_per_departure"] = R(basis.Count / (double)Math.Max(1, departures.Count));
                            o["departures_per_hour"] = Math.Round(departures.Count / window * 3600.0, 1);
                        }
                        if (departures.Count >= 2)
                        {
                            List<double> d = departures.Zip(departures.Skip(1), (x, y) => y - x).ToList();
                            double mean = d.Average();
                            double sd = Math.Sqrt(d.Sum(x => (x - mean) * (x - mean)) / d.Count);
                            o["cycle_time_s"] = new JObject
                            {
                                ["mean"] = R(mean), ["min"] = R(d.Min()), ["max"] = R(d.Max()), ["std_dev"] = R(sd), ["intervals"] = d.Count
                            };
                            o["first_s"] = R(departures[0]);
                            o["last_s"] = R(departures[departures.Count - 1]);
                            if (mean > 1e-9) o["parts_per_hour_from_cycle"] = Math.Round(3600.0 / mean, 1);
                        }
                        if (includeTimes) o["times_s"] = new JArray(basis.Take(200).Select(x => (JToken)R(x)));
                        arr.Add(o);
                    }
                    result["throughput"] = new JObject
                    {
                        ["after_s"] = R(after),
                        ["window_s"] = R(window),
                        ["components"] = arr,
                        ["max_sample_gap_s"] = R(maxGap),
                        ["note"] = "Time stamps come from the statistics state changes (exact) and samples every 0.1 s of simulation time " +
                                   "(up to max_sample_gap_s late). Products that leave at the same time (a pallet with its attached parts) are " +
                                   "one departure: cycle_time_s is the time between departures, products_per_departure says how many go together. " +
                                   "parts_per_hour = products in the window / window; parts_per_hour_from_cycle = 3600 / mean cycle time."
                    };
                }
            }
        }
    }
}
