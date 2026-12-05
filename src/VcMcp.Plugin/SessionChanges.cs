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
    /// Remembers which components were added, moved, connected or changed through MCP tools since the layout was
    /// created or loaded. vc_layout_check checks these by default: it is a self-check of what the client built, so
    /// existing parts of a loaded layout are not reported.
    /// </summary>
    internal static class SessionChanges
    {
        private static readonly object Sync = new object();
        private static readonly HashSet<string> Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Arguments that name a component a tool changes.</summary>
        private static readonly string[] ComponentArgs =
            { "component", "component_a", "component_b", "robot", "controller", "resource", "target", "parent", "child" };

        public static void Record(McpTool tool, JObject args, ToolResult result)
        {
            if (tool == null || tool.ReadOnly || result == null || result.IsError || tool.Name == "vc_batch" || tool.Name == "vc_script_eval") return;
            // vc_props only changes something with write
            if (tool.Name == "vc_props" && (args == null || args["write"] == null || !args["write"].HasValues)) return;
            // vc_human_pose restores the pose unless keep_pose
            if (tool.Name == "vc_human_pose" && (args == null || args["keep_pose"] == null || !(args["keep_pose"].Type == Newtonsoft.Json.Linq.JTokenType.Boolean && (bool)args["keep_pose"]))) return;
            // vc_human changes only with set/delete
            if (tool.Name == "vc_human" && args != null && new[] { "plan", "get", "poses" }.Contains((string)args["action"] ?? "", StringComparer.OrdinalIgnoreCase)) return;
            lock (Sync)
            {
                if (tool.Name == "vc_new_layout" || (tool.Name == "vc_load_layout" && !(args?.Value<bool?>("merge") ?? false)))
                {
                    Names.Clear();
                    return;
                }
                if (tool.Name == "vc_delete_component")
                {
                    if (args?.Value<bool?>("all") ?? false)
                    {
                        var keep = new HashSet<string>(((args["keep"] as JArray) ?? new JArray()).Select(t => t.ToString()));
                        Names.RemoveWhere(x => !keep.Contains(x));
                        return;
                    }
                    string n = args?.Value<string>("name");
                    if (n != null) Names.Remove(n);
                    JArray more = args?["names"] as JArray;
                    if (more != null) foreach (JToken t in more) Names.Remove(t.ToString());
                    return;
                }
                if (args != null)
                {
                    foreach (string key in ComponentArgs)
                    {
                        JToken v = args[key];
                        string s = v != null && v.Type == JTokenType.String ? ((string)v).Trim() : null;
                        // file paths and model keywords (resource=".../x.vcmx", model="human") are not component names
                        if (!string.IsNullOrEmpty(s) && s.IndexOfAny(new[] { '\\', '/' }) < 0 && !s.EndsWith(".vcmx", StringComparison.OrdinalIgnoreCase))
                            Names.Add(s);
                    }
                    // vc_add_component / vc_clone: "name" is the new name; the result below has the real one
                }
                foreach (JObject c in result.Content.OfType<JObject>().Where(c => (string)c["type"] == "text"))
                {
                    string text = ((string)c["text"] ?? "").TrimStart();
                    if (!text.StartsWith("{")) continue;
                    try
                    {
                        JObject o = JObject.Parse(text);
                        foreach (string list in new[] { "loaded", "clones", "created", "added" })
                        {
                            if (o[list] is JArray arr)
                                foreach (JToken t in arr)
                                {
                                    string n = t.Type == JTokenType.String ? (string)t : (t as JObject)?.Value<string>("name");
                                    if (!string.IsNullOrEmpty(n)) Names.Add(n);
                                }
                        }
                    }
                    catch (Exception)
                    {
                    }
                    break;
                }
            }
        }

        public static List<string> Current()
        {
            lock (Sync) return Names.ToList();
        }
    }
}
