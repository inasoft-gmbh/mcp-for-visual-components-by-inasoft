// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace VcMcp
{
    /// <summary>
    /// vc_batch: several tool calls in one round trip (each call over Claude Desktop / mcp-remote / cloud costs seconds).
    /// The same rules as for single calls apply: tool groups, read-only mode and the automatic simulation reset.
    /// </summary>
    public static partial class VcTools
    {
        private static void AddBatchTools(List<McpTool> tools)
        {
            tools.Add(new McpTool
            {
                Name = "vc_batch",
                Description =
                    "Runs several tool calls in one round trip, in the given order, e.g. load components, connect them, set the flow " +
                    "and run the simulation. Each entry is {tool, arguments}. Stops at the first error unless stop_on_error=false. " +
                    "Returns the result of every call (JSON results as objects; images are not returned, use vc_screenshot alone). " +
                    "Saves much time when the client is far away (Claude Desktop, cloud). At most 50 calls; no nested vc_batch.",
                InputSchema = Schema(
                    Prop("calls", "array", "[{tool: 'vc_add_component', arguments: {...}}, {tool: 'vc_connect', arguments: {...}}, ...]", true),
                    Prop("stop_on_error", "boolean", "Stop at the first failing call (default true)")),
                Background = Batch
            });
        }

        private static ToolResult Batch(JObject a, int timeout)
        {
            JArray calls = a["calls"] as JArray;
            if (calls == null || calls.Count == 0) throw new ArgumentException("Parameter 'calls' is missing.");
            if (calls.Count > 50) throw new ArgumentException("At most 50 calls per batch.");
            bool stopOnError = a["stop_on_error"] == null || Bool(a, "stop_on_error");
            McpSettings settings = McpPlugin.Instance != null ? McpPlugin.Instance.Settings : new McpSettings();
            ToolProgress progress = ToolProgress.Current;

            var results = new JArray();
            int failed = 0, index = 0;
            foreach (JObject call in calls.OfType<JObject>())
            {
                string name = (string)call["tool"];
                JObject args = call["arguments"] as JObject ?? new JObject();
                var entry = new JObject { ["index"] = index, ["tool"] = name };
                progress.Report(index, calls.Count, "Call " + (index + 1) + " of " + calls.Count + ": " + name);
                index++;
                try
                {
                    McpTool tool = registeredTools?.FirstOrDefault(t => t.Name == name);
                    if (tool == null) throw new ArgumentException("Unknown tool: " + name);
                    if (name == "vc_batch") throw new ArgumentException("vc_batch cannot be nested.");
                    if (!ToolGroups.IsEnabled(settings, name))
                        throw new InvalidOperationException("The tool group '" + ToolGroups.GroupOf(name) + "' is switched off in the MCP panel.");
                    if (settings.ReadOnly && !tool.ReadOnly)
                        throw new InvalidOperationException("The MCP server is in read-only mode; '" + name + "' modifies Visual Components.");

                    double? resetFrom = VcDispatcher.Invoke(() => ResetBeforeLayoutChange(tool, args), timeout);
                    ToolResult r = tool.Background != null
                        ? tool.Background(args, timeout)
                        : VcDispatcher.Invoke(() => tool.Handler(args), timeout);
                    SessionChanges.Record(tool, args, r);
                    var texts = r.Content.OfType<JObject>().Where(c => (string)c["type"] == "text").Select(c => (string)c["text"]).ToList();
                    int images = r.Content.OfType<JObject>().Count(c => (string)c["type"] == "image");
                    JToken value = null;
                    if (texts.Count > 0)
                    {
                        string first = texts[0].TrimStart();
                        if (first.StartsWith("{") || first.StartsWith("["))
                        {
                            try { value = JToken.Parse(texts[0]); } catch (Exception) { value = null; }
                        }
                    }
                    entry["ok"] = !r.IsError;
                    entry["result"] = value ?? new JValue(string.Join("\n", texts));
                    if (value != null && texts.Count > 1) entry["notes"] = new JArray(texts.Skip(1));
                    if (images > 0) entry["images_omitted"] = images;
                    if (resetFrom.HasValue) entry["simulation_reset_from_s"] = Math.Round(resetFrom.Value, 2);
                    if (r.IsError) failed++;
                }
                catch (Exception ex)
                {
                    entry["ok"] = false;
                    entry["error"] = ex.Message;
                    failed++;
                }
                results.Add(entry);
                if (failed > 0 && stopOnError) break;
            }
            var res = new JObject { ["calls"] = calls.Count, ["done"] = results.Count, ["failed"] = failed, ["results"] = results };
            if (results.Count < calls.Count) res["note"] = "Stopped after the first error (stop_on_error).";
            ToolResult result = ToolResult.FromJson(res);
            result.IsError = failed > 0 && stopOnError;
            return result;
        }
    }
}
