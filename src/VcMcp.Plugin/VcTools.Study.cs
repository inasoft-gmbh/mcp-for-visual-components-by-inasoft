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
    /// Parameter studies: runs the simulation once per variant of property values (e.g. conveyor speed, number of
    /// resources, buffer capacity) and compares statistics such as parts produced and utilization. Each run uses
    /// vc_simulation_run (same progress, cancellation and statistics); the original values are restored at the end.
    /// </summary>
    public static partial class VcTools
    {
        private class StudySetting
        {
            public string Component, Behavior, Property;
            public JToken Value;
            // alternatively a call of another tool (for values that are not plain properties, e.g. the feeder interval
            // of vc_product_creator_mode): Tool with ToolArgs, Argument receives Value
            public string Tool, Argument;
            public JObject ToolArgs;
            public bool IsTool { get { return !string.IsNullOrEmpty(Tool); } }
            public string Key
            {
                get
                {
                    if (IsTool) return Tool + (string.IsNullOrEmpty(Argument) ? "" : "." + Argument);
                    return Component + (string.IsNullOrEmpty(Behavior) ? "" : "::" + Behavior) + "." + Property;
                }
            }
        }

        private static StudySetting StudySettingFrom(JObject s, JToken value)
        {
            return new StudySetting
            {
                Component = (string)s["component"], Behavior = (string)s["behavior"], Property = (string)s["property"], Value = value,
                Tool = (string)s["tool"], Argument = (string)s["argument"], ToolArgs = s["arguments"] as JObject
            };
        }

        /// <summary>All tools, for tool calls inside a parameter study (set by Create).</summary>
        private static List<McpTool> registeredTools;

        private static void CallStudyTool(string name, JObject args)
        {
            McpTool tool = registeredTools?.FirstOrDefault(x => x.Name == name);
            if (tool == null || tool.Handler == null) throw new ArgumentException("Tool not found for the study: " + name);
            ToolResult r = tool.Handler(args ?? new JObject());
            if (r.IsError) throw new InvalidOperationException(name + ": " + (string)r.Content[0]["text"]);
        }

        private static void AddStudyTools(List<McpTool> tools)
        {
            tools.Add(new McpTool
            {
                Name = "vc_parameter_study",
                Description =
                    "Parameter study: runs the simulation once per variant of property values and compares the results in one table. " +
                    "Either 'parameters' (each with component, property, optional behavior and a list of values; combine=grid runs all " +
                    "combinations, combine=each varies one parameter at a time) or explicit 'variants' (each with name and settings). " +
                    "Every run starts from the reset layout and lasts duration_s; metrics are statistics values as 'Component.Value' " +
                    "(e.g. 'Sink.PartsEntered', 'Robot.Utilization'); without metrics, parts and utilization of all components with " +
                    "statistics are reported. 'objective' ranks the variants. Afterwards the original values are restored and the " +
                    "simulation is reset. At most 60 runs.",
                InputSchema = Schema(
                    Prop("duration_s", "number", "Simulation time per run in seconds", true),
                    Prop("parameters", "array", "[{component, property, behavior?, values:[...]}] or, for values set through another tool, " +
                        "[{tool: 'vc_product_creator_mode', arguments: {component: 'Feeder', mode: 'single'}, argument: 'interval', values: [5, 10]}]"),
                    Prop("combine", "string", "grid (default, all combinations) | each (one parameter at a time)", false, "grid", "each"),
                    Prop("variants", "array", "Instead of parameters: [{name, settings:[{component, property, behavior?, value} or {tool, arguments}]}]"),
                    Prop("restore", "array", "Tool calls [{tool, arguments}] run at the end to put back values that were set through tools"),
                    Prop("metrics", "array", "Statistics as 'Component.Value', e.g. ['Sink.PartsEntered', 'R1.Utilization']"),
                    Prop("objective", "object", "{metric: 'Sink.PartsEntered', goal: 'max' | 'min'} to rank the variants"),
                    Prop("warmup_s", "number", "Warm-up time per run (statistics start after it)"),
                    Prop("speed_factor", "number", "Simulation speed during the runs (default 1000 = as fast as possible)"),
                    Prop("max_wait_s", "number", "Maximum real waiting time per run (default 600)")),
                Background = ParameterStudy
            });
        }

        private static List<KeyValuePair<string, List<StudySetting>>> StudyVariants(JObject a)
        {
            var variants = new List<KeyValuePair<string, List<StudySetting>>>();
            if (a["variants"] is JArray explicitVariants && explicitVariants.Count > 0)
            {
                int n = 0;
                foreach (JObject v in explicitVariants.OfType<JObject>())
                {
                    n++;
                    var settings = (v["settings"] as JArray ?? new JArray()).OfType<JObject>().Select(s => StudySettingFrom(s, s["value"])).ToList();
                    variants.Add(new KeyValuePair<string, List<StudySetting>>((string)v["name"] ?? ("Variant " + n), settings));
                }
                return variants;
            }
            JArray parameters = a["parameters"] as JArray;
            if (parameters == null || parameters.Count == 0) throw new ArgumentException("Give 'parameters' or 'variants'.");
            var axes = parameters.OfType<JObject>().Select(p => new
            {
                Spec = p,
                Values = (p["values"] as JArray ?? new JArray()).ToList()
            }).ToList();
            foreach (var ax in axes)
            {
                bool tool = !string.IsNullOrEmpty((string)ax.Spec["tool"]);
                if (ax.Values.Count == 0 || (tool ? string.IsNullOrEmpty((string)ax.Spec["argument"])
                                                  : string.IsNullOrEmpty((string)ax.Spec["component"]) || string.IsNullOrEmpty((string)ax.Spec["property"])))
                    throw new ArgumentException("Every parameter needs values and either component + property or tool + argument.");
            }
            bool each = string.Equals(Str(a, "combine"), "each", StringComparison.OrdinalIgnoreCase);
            if (each)
            {
                foreach (var ax in axes)
                    foreach (JToken v in ax.Values)
                    {
                        StudySetting s = StudySettingFrom(ax.Spec, v);
                        variants.Add(new KeyValuePair<string, List<StudySetting>>(s.Key + "=" + v.ToString(Newtonsoft.Json.Formatting.None),
                            new List<StudySetting> { s }));
                    }
                return variants;
            }
            // grid: all combinations
            var combos = new List<List<StudySetting>> { new List<StudySetting>() };
            foreach (var ax in axes)
            {
                var next = new List<List<StudySetting>>();
                foreach (List<StudySetting> c in combos)
                    foreach (JToken v in ax.Values)
                    {
                        var l = new List<StudySetting>(c) { StudySettingFrom(ax.Spec, v) };
                        next.Add(l);
                    }
                combos = next;
                if (combos.Count > 60) throw new ArgumentException("The grid has more than 60 combinations; use fewer values or combine=each.");
            }
            foreach (List<StudySetting> c in combos)
                variants.Add(new KeyValuePair<string, List<StudySetting>>(
                    string.Join(", ", c.Select(s => s.Key + "=" + s.Value.ToString(Newtonsoft.Json.Formatting.None))), c));
            return variants;
        }

        private static IProperty StudyProperty(StudySetting s)
        {
            ISimComponent c = FindComponent(s.Component);
            IPropertyContainer container = c;
            if (!string.IsNullOrEmpty(s.Behavior))
            {
                IBehavior b = c.FindBehavior(s.Behavior);
                if (b == null) throw new ArgumentException("Behavior not found: " + s.Component + "::" + s.Behavior);
                container = b;
            }
            IProperty p = container.GetProperty(s.Property);
            if (p == null) throw new ArgumentException("Property not found: " + s.Key);
            return p;
        }

        private static JToken StudyMetric(JArray statistics, string metric)
        {
            int dot = metric.LastIndexOf('.');
            if (dot <= 0) return null;
            string comp = metric.Substring(0, dot), value = metric.Substring(dot + 1);
            JObject row = statistics?.OfType<JObject>().FirstOrDefault(r => string.Equals((string)r["component"], comp, StringComparison.OrdinalIgnoreCase));
            return row?[value];
        }

        private static ToolResult ParameterStudy(JObject a, int timeout)
        {
            double duration = Num(a, "duration_s") ?? throw new ArgumentException("Parameter 'duration_s' is missing.");
            List<KeyValuePair<string, List<StudySetting>>> variants = StudyVariants(a);
            if (variants.Count > 60) throw new ArgumentException("At most 60 runs; this study has " + variants.Count + ".");
            List<string> metrics = (a["metrics"] as JArray)?.Select(t => (string)t).Where(t => !string.IsNullOrEmpty(t)).ToList();
            ToolProgress progress = ToolProgress.Current;

            // check all properties first and remember the original values
            var originals = new Dictionary<string, object>();
            var props = new Dictionary<string, IProperty>();
            VcDispatcher.Invoke(() =>
            {
                foreach (StudySetting s in variants.SelectMany(v => v.Value))
                {
                    if (s.IsTool || props.ContainsKey(s.Key)) continue;
                    IProperty p = StudyProperty(s);
                    props[s.Key] = p;
                    originals[s.Key] = p.Value;
                }
                return true;
            }, timeout);

            var rows = new JArray();
            var notes = new List<string>();
            int index = 0;
            try
            {
                foreach (KeyValuePair<string, List<StudySetting>> variant in variants)
                {
                    index++;
                    progress.Report(index - 1, variants.Count, "Run " + index + " of " + variants.Count + ": " + variant.Key);
                    // reset, then put every parameter to its original value and apply this variant's values
                    VcDispatcher.Invoke(() =>
                    {
                        ResetSimulationIfNeeded();
                        foreach (var kv in originals) props[kv.Key].Value = kv.Value;
                        foreach (StudySetting s in variant.Value)
                        {
                            if (s.IsTool)
                            {
                                var args = (JObject)(s.ToolArgs ?? new JObject()).DeepClone();
                                if (!string.IsNullOrEmpty(s.Argument)) args[s.Argument] = s.Value;
                                CallStudyTool(s.Tool, args);
                                continue;
                            }
                            IProperty p = props[s.Key];
                            p.Value = ConvertValue(s.Value, p.PropertyType, p);
                        }
                        return true;
                    }, timeout);

                    var runArgs = new JObject
                    {
                        ["duration_s"] = duration,
                        ["reset"] = false,
                        ["speed_factor"] = Num(a, "speed_factor") ?? 1000,
                        ["max_wait_s"] = Num(a, "max_wait_s") ?? 600
                    };
                    if (a["warmup_s"] != null) runArgs["warmup_s"] = a["warmup_s"];
                    ToolResult run = SimulationRun(runArgs, timeout);
                    JObject res = JObject.Parse((string)run.Content[0]["text"]);
                    JArray stats = res["statistics"] as JArray ?? new JArray();

                    var row = new JObject
                    {
                        ["variant"] = variant.Key,
                        ["simulated_s"] = res["simulated_s"],
                        ["stopped_because"] = res["stopped_because"]
                    };
                    var values = new JObject();
                    if (metrics != null && metrics.Count > 0)
                    {
                        foreach (string m in metrics) values[m] = StudyMetric(stats, m) ?? JValue.CreateNull();
                    }
                    else
                    {
                        foreach (JObject st in stats.OfType<JObject>())
                        {
                            string comp = (string)st["component"];
                            foreach (string key in new[] { "PartsExited", "PartsEntered", "Utilization" })
                            {
                                JToken v = st[key];
                                if (v != null && v.Type != JTokenType.Null && Convert.ToDouble(v, CultureInfo.InvariantCulture) != 0)
                                    values[comp + "." + key] = v;
                            }
                        }
                    }
                    row["metrics"] = values;
                    JArray messages = res["new_messages"] as JArray;
                    if (messages != null && messages.Count > 0) row["messages"] = new JArray(messages.Take(5));
                    rows.Add(row);
                    if ((string)res["stopped_because"] == "Cancelled by the user or the client")
                    {
                        notes.Add("The study was cancelled after run " + index + ".");
                        break;
                    }
                }
            }
            finally
            {
                // restore the original values and reset the simulation
                try
                {
                    VcDispatcher.Invoke(() =>
                    {
                        ResetSimulationIfNeeded();
                        foreach (var kv in originals) props[kv.Key].Value = kv.Value;
                        foreach (JObject call in (a["restore"] as JArray ?? new JArray()).OfType<JObject>())
                            CallStudyTool((string)call["tool"], call["arguments"] as JObject);
                        return true;
                    }, timeout);
                }
                catch (Exception ex)
                {
                    notes.Add("The original values could not be restored: " + ex.Message);
                }
                if (variants.Any(v => v.Value.Any(s => s.IsTool)) && !(a["restore"] is JArray))
                    notes.Add("Values set through tools are not restored automatically; the layout keeps the last variant's values " +
                              "(give 'restore' with tool calls to put them back).");
            }

            var result = new JObject { ["runs"] = rows.Count, ["duration_s"] = duration, ["results"] = rows };
            JObject objective = a["objective"] as JObject;
            if (objective != null && !string.IsNullOrEmpty((string)objective["metric"]))
            {
                string metric = (string)objective["metric"];
                bool max = !string.Equals((string)objective["goal"], "min", StringComparison.OrdinalIgnoreCase);
                var scored = rows.OfType<JObject>()
                    .Select(r => new { Row = r, Value = r["metrics"]?[metric] })
                    .Where(x => x.Value != null && x.Value.Type != JTokenType.Null)
                    .Select(x => new { x.Row, V = Convert.ToDouble(x.Value, CultureInfo.InvariantCulture) })
                    .OrderBy(x => max ? -x.V : x.V).ToList();
                result["ranking"] = new JArray(scored.Select((x, i) => new JObject
                {
                    ["rank"] = i + 1, ["variant"] = x.Row["variant"], [metric] = x.V
                }));
                if (scored.Count == 0) notes.Add("The objective metric '" + metric + "' was not found in the statistics.");
            }
            result["original_values"] = new JObject(originals.Select(kv => new JProperty(kv.Key, ValueToJson(kv.Value))));
            if (notes.Count > 0) result["notes"] = new JArray(notes);
            return ToolResult.FromJson(result);
        }
    }
}
