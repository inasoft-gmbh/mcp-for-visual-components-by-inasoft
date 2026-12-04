// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using VisualComponents.Connectivity.Core;
using VisualComponents.Connectivity.Shared;

namespace VcMcp
{
    /// <summary>
    /// Connectivity without hand-written XML: browse the variables of a server and of the simulation, create servers,
    /// variable groups and variable pairs, lock values. Like <see cref="VcConnectivity"/>, the Connectivity types are
    /// only resolved on the first call, so the plugin loads without the add-on.
    /// </summary>
    internal static class VcConnectivityEdit
    {
        private const int MaxNodes = 400;

        public static ToolResult Run(JObject a, string action)
        {
            IConnectivityCore core = VcConnectivity.Core();
            if (core == null) return VcConnectivity.NotEnabledResult();
            switch (action)
            {
                case "plugins":
                    return ToolResult.FromJson(new JObject
                    {
                        ["plugins"] = new JArray(core.ConnectionPlugins.Select(p => new JObject
                        {
                            ["name"] = PluginName(p),
                            ["servers"] = new JArray(p.Servers.Select(s => s.DisplayName)),
                            ["connection_settings"] = SettingsTemplate(p)
                        }))
                    });
                case "browse_server":
                    return ToolResult.FromJson(BrowseServer(FindServer(core, Str(a, "server")), Str(a, "path"), Int(a, "depth", 2)));
                case "browse_simulation":
                    return ToolResult.FromJson(BrowseSimulation(core, Str(a, "component"), Int(a, "depth", 3)));
                case "add_server":
                    return ToolResult.FromJson(AddServer(core, a));
                case "remove_server":
                {
                    IServerHandler s = FindServer(core, Str(a, "server"));
                    s.Plugin.RemoveServer(s);
                    return ToolResult.FromJson(VcConnectivity.StatusOf(core));
                }
                case "add_group":
                {
                    IServerHandler s = FindServer(core, Str(a, "server"));
                    string dir = (Str(a, "direction") ?? "simulation_to_server").ToLowerInvariant();
                    var direction = dir.StartsWith("server") ? VariableGroupDataDirection.ServerToSimulation : VariableGroupDataDirection.SimulationToServer;
                    IVariableGroupHandler g = s.AddVariableGroup(direction);
                    double? ms = Num(a, "update_ms");
                    if (ms.HasValue) g.CyclicUpdateRate = TimeSpan.FromMilliseconds(ms.Value);
                    string name = Str(a, "group");
                    if (!string.IsNullOrEmpty(name)) TrySetName(g, name);
                    return ToolResult.FromJson(new JObject { ["created_group"] = g.DisplayName, ["status"] = VcConnectivity.StatusOf(core) });
                }
                case "remove_group":
                {
                    IVariableGroupHandler g = FindGroup(core, a);
                    g.ServerHandler.RemoveGroup(g);
                    return ToolResult.FromJson(VcConnectivity.StatusOf(core));
                }
                case "add_pair":
                    return ToolResult.FromJson(AddPair(core, a));
                case "remove_pair":
                {
                    IVariableGroupHandler g = FindGroup(core, a);
                    IVariableGroupItem item = FindItem(g, Req(a, "variable"));
                    g.RemoveItem(item);
                    return ToolResult.FromJson(VcConnectivity.StatusOf(core));
                }
                case "lock":
                case "unlock":
                {
                    IVariableGroupHandler g = FindGroup(core, a);
                    IVariableGroupItem item = FindItem(g, Req(a, "variable"));
                    // A locked value is set through LockedValue; null releases the lock (IsValueLocked is read-only)
                    if (action == "lock")
                    {
                        JToken v = a["value"];
                        if (v == null || v.Type == JTokenType.Null) throw new ArgumentException("Parameter 'value' is missing (the value to keep).");
                        item.LockedValue = v.ToObject<object>();
                    }
                    else item.LockedValue = null;
                    return ToolResult.FromJson(new JObject
                    {
                        ["variable"] = item.DisplayName, ["locked"] = item.IsValueLocked,
                        ["locked_value"] = item.LockedValue != null ? JToken.FromObject(item.LockedValue) : null
                    });
                }
            }
            throw new ArgumentException("Unknown action " + action);
        }

        // ---------------------------------------------------------------- Lookup

        private static string PluginName(IPluginHandler p)
        {
            try { return p.Plugin != null ? p.Plugin.Name : p.GetType().Name; } catch (Exception) { return p.GetType().Name; }
        }

        internal static IServerHandler FindServer(IConnectivityCore core, string name)
        {
            List<IServerHandler> all = core.ConnectionPlugins.SelectMany(p => p.Servers).ToList();
            if (all.Count == 0) throw new ArgumentException("There is no server in the Connectivity configuration; create one with action=add_server.");
            if (string.IsNullOrEmpty(name))
            {
                if (all.Count == 1) return all[0];
                throw new ArgumentException("Several servers exist; specify 'server'. Available: " + string.Join(", ", all.Select(s => s.DisplayName)));
            }
            // servers that never connected have no display name: they can be addressed as #1, #2 ... (order of action=status)
            int index;
            if (name.StartsWith("#") && int.TryParse(name.Substring(1), out index) && index >= 1 && index <= all.Count) return all[index - 1];
            IServerHandler h = all.FirstOrDefault(s => string.Equals(s.DisplayName, name, StringComparison.OrdinalIgnoreCase));
            if (h == null) throw new ArgumentException("Server not found: " + name + ". Available: " + string.Join(", ", all.Select((s, i) => ServerLabel(s, i))));
            return h;
        }

        internal static string ServerLabel(IServerHandler s, int index)
        {
            return string.IsNullOrEmpty(s.DisplayName) ? "#" + (index + 1) : s.DisplayName;
        }

        private static IVariableGroupHandler FindGroup(IConnectivityCore core, JObject a)
        {
            IServerHandler s = FindServer(core, Str(a, "server"));
            List<IVariableGroupHandler> groups = s.VariableGroups.ToList();
            string name = Str(a, "group");
            if (string.IsNullOrEmpty(name))
            {
                if (groups.Count == 1) return groups[0];
                throw new ArgumentException("Specify 'group'. Available: " + string.Join(", ", groups.Select(g => g.DisplayName)));
            }
            IVariableGroupHandler hit = groups.FirstOrDefault(g => string.Equals(g.DisplayName, name, StringComparison.OrdinalIgnoreCase));
            if (hit == null) throw new ArgumentException("Variable group not found: " + name + ". Available: " + string.Join(", ", groups.Select(g => g.DisplayName)));
            return hit;
        }

        private static IVariableGroupItem FindItem(IVariableGroupHandler g, string name)
        {
            IVariableGroupItem item = g.GroupItems.FirstOrDefault(i => string.Equals(i.DisplayName, name, StringComparison.OrdinalIgnoreCase)) ??
                                      g.GroupItems.FirstOrDefault(i => i.DisplayName.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
            if (item == null) throw new ArgumentException("Variable pair not found: " + name + ". Available: " + string.Join(", ", g.GroupItems.Select(i => i.DisplayName)));
            return item;
        }

        // ---------------------------------------------------------------- Browsing

        private static JObject BrowseServer(IServerHandler server, string path, int depth)
        {
            if (!server.Connected)
                throw new ArgumentException("Server '" + server.DisplayName + "' is not connected; connect it first (action=connect).");
            List<ITreeNode> roots = server.GetStructure(false) ?? new List<ITreeNode>();
            IEnumerable<ITreeNode> start = roots;
            string shown = "";
            if (!string.IsNullOrEmpty(path))
            {
                ITreeNode node = Walk(roots, path);
                start = node.ChildNodes ?? Enumerable.Empty<ITreeNode>();
                shown = path;
            }
            int count = 0;
            JArray tree = Nodes(start, Math.Max(1, depth), ref count);
            return new JObject { ["server"] = server.DisplayName, ["path"] = shown, ["nodes"] = tree, ["truncated"] = count >= MaxNodes };
        }

        /// <summary>Finds a node by its display names, separated by '/'.</summary>
        private static ITreeNode Walk(IEnumerable<ITreeNode> roots, string path)
        {
            ITreeNode node = null;
            IEnumerable<ITreeNode> level = roots;
            foreach (string part in path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                node = (level ?? Enumerable.Empty<ITreeNode>()).FirstOrDefault(n => string.Equals(n.DisplayName, part, StringComparison.OrdinalIgnoreCase));
                if (node == null)
                    throw new ArgumentException("'" + part + "' not found in '" + path + "'. Available here: " +
                                                string.Join(", ", (level ?? Enumerable.Empty<ITreeNode>()).Take(50).Select(n => n.DisplayName)));
                level = node.ChildNodes;
            }
            return node;
        }

        private static JArray Nodes(IEnumerable<ITreeNode> nodes, int depth, ref int count)
        {
            var arr = new JArray();
            foreach (ITreeNode n in nodes ?? Enumerable.Empty<ITreeNode>())
            {
                if (count++ >= MaxNodes) break;
                var o = new JObject { ["name"] = n.DisplayName };
                if (n.ValueItem != null)
                {
                    o["value_type"] = n.ValueItem.ServerValueType ?? (n.ValueItem.ValueType != null ? n.ValueItem.ValueType.Name : null);
                    o["access"] = n.ValueItem.Access.ToString();
                }
                if (n.HasChildren)
                {
                    if (depth > 1) o["children"] = Nodes(n.ChildNodes, depth - 1, ref count);
                    else o["has_children"] = true;
                }
                arr.Add(o);
            }
            return arr;
        }

        private static JObject BrowseSimulation(IConnectivityCore core, string component, int depth)
        {
            IEnumerable<SimulationTreeNode> roots = core.GetSimulationStructure() ?? Enumerable.Empty<SimulationTreeNode>();
            if (!string.IsNullOrEmpty(component))
                roots = roots.Where(r => string.Equals(r.SimulationName, component, StringComparison.OrdinalIgnoreCase));
            int count = 0;
            return new JObject { ["nodes"] = SimNodes(roots, Math.Max(1, depth), ref count), ["truncated"] = count >= MaxNodes,
                                 ["note"] = "Use the 'variable' path (component::behavior::property) of a node with add_pair." };
        }

        private static JArray SimNodes(IEnumerable<SimulationTreeNode> nodes, int depth, ref int count)
        {
            var arr = new JArray();
            foreach (SimulationTreeNode n in nodes)
            {
                if (count++ >= MaxNodes) break;
                var o = new JObject { ["name"] = n.SimulationName, ["type"] = n.NodeType.ToString() };
                if (!string.IsNullOrEmpty(n.DataType)) o["data_type"] = n.DataType;
                if (n.VariableInfo != null) o["variable"] = VariablePath(n.VariableInfo);
                if (n.ChildNodes != null && n.ChildNodes.Count > 0)
                {
                    if (depth > 1) o["children"] = SimNodes(n.ChildNodes, depth - 1, ref count);
                    else o["has_children"] = true;
                }
                arr.Add(o);
            }
            return arr;
        }

        private static string VariablePath(SimulationVariableInfo v)
        {
            return string.Join("::", new[] { v.ParentComponentName, v.BehaviourName, v.PropertyName }.Where(x => !string.IsNullOrEmpty(x)));
        }

        /// <summary>Finds the simulation variable for "component::behavior::property" or "component::property".</summary>
        private static SimulationVariableInfo FindSimVariable(IConnectivityCore core, string path)
        {
            var found = new List<SimulationVariableInfo>();
            Collect(core.GetSimulationStructure() ?? Enumerable.Empty<SimulationTreeNode>(), found);
            SimulationVariableInfo hit = found.FirstOrDefault(v => string.Equals(VariablePath(v), path, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
            string[] parts = path.Split(new[] { "::" }, StringSplitOptions.None);
            if (parts.Length == 2)
                hit = found.FirstOrDefault(v => string.Equals(v.ParentComponentName, parts[0], StringComparison.OrdinalIgnoreCase) &&
                                                string.Equals(v.PropertyName, parts[1], StringComparison.OrdinalIgnoreCase));
            if (hit == null)
                throw new ArgumentException("Simulation variable not found: " + path + ". Browse with action=browse_simulation, component=<name>.");
            return hit;
        }

        private static void Collect(IEnumerable<SimulationTreeNode> nodes, List<SimulationVariableInfo> into)
        {
            foreach (SimulationTreeNode n in nodes)
            {
                if (n.VariableInfo != null) into.Add(n.VariableInfo);
                if (n.ChildNodes != null) Collect(n.ChildNodes, into);
            }
        }

        // ---------------------------------------------------------------- Creating

        /// <summary>
        /// Settings that the tool does not accept: credentials and key files. The user enters them in VC's own
        /// Edit Connection panel, so they are never passed through the MCP interface.
        /// </summary>
        private static bool IsSecret(string name)
        {
            string n = name.ToLowerInvariant();
            return n.Contains("password") || n.Contains("privatekey") || n.Contains("username") || n.Contains("serialization") || n.Contains("secret");
        }

        /// <summary>The connection settings class of a plugin (implements IServerConnectionSettings, parameterless constructor).</summary>
        private static Type SettingsType(IPluginHandler p)
        {
            Assembly asm = p.Plugin != null ? p.Plugin.GetType().Assembly : null;
            if (asm == null) return null;
            Type[] types;
            try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
            return types.FirstOrDefault(t => typeof(IServerConnectionSettings).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null);
        }

        private static IEnumerable<PropertyInfo> SettingProperties(Type t)
        {
            return t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(x => x.CanWrite && x.GetIndexParameters().Length == 0 && !IsSecret(x.Name) &&
                                (x.PropertyType == typeof(string) || x.PropertyType.IsPrimitive || x.PropertyType.IsEnum || x.PropertyType == typeof(TimeSpan)));
        }

        /// <summary>Writable, non-secret connection settings of a plugin with their defaults, as a template for add_server.</summary>
        private static JObject SettingsTemplate(IPluginHandler p)
        {
            Type t = SettingsType(p);
            if (t == null) return null;
            object defaults = Activator.CreateInstance(t);
            var o = new JObject();
            foreach (PropertyInfo pi in SettingProperties(t))
            {
                object v = null;
                try { v = pi.GetValue(defaults); } catch (Exception) { }
                Type pt = pi.PropertyType;
                o[pi.Name] = v == null ? null : pt.IsEnum || pt == typeof(TimeSpan) ? (JToken)v.ToString() : JToken.FromObject(v);
                if (pt.IsEnum) o[pi.Name + " (allowed)"] = string.Join(", ", Enum.GetNames(pt));
            }
            return o;
        }

        /// <summary>Creates connection settings for a plugin from JSON (secrets are rejected).</summary>
        private static IServerConnectionSettings CreateSettings(IPluginHandler p, JObject values, JObject applied, JObject failed)
        {
            Type t = SettingsType(p);
            if (t == null) throw new ArgumentException("The plugin " + PluginName(p) + " has no connection settings that can be created here.");
            object cs = Activator.CreateInstance(t);
            foreach (JProperty jp in values.Properties())
            {
                if (IsSecret(jp.Name))
                {
                    failed[jp.Name] = "Credentials are not accepted through this interface; enter them in VC (Connectivity > Edit Connection).";
                    continue;
                }
                PropertyInfo pi = t.GetProperty(jp.Name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (pi == null || !pi.CanWrite) { failed[jp.Name] = "no such writable setting"; continue; }
                try
                {
                    Type pt = pi.PropertyType;
                    object v = pt.IsEnum ? Enum.Parse(pt, jp.Value.ToString(), true)
                             : pt == typeof(TimeSpan) ? TimeSpan.Parse(jp.Value.ToString())
                             : jp.Value.ToObject(pt);
                    pi.SetValue(cs, v);
                    applied[pi.Name] = jp.Value;
                }
                catch (Exception ex) { failed[jp.Name] = ex.Message; }
            }
            return (IServerConnectionSettings)cs;
        }

        private static JObject AddServer(IConnectivityCore core, JObject a)
        {
            string pluginName = Req(a, "plugin");
            List<IPluginHandler> plugins = core.ConnectionPlugins.ToList();
            IPluginHandler plugin = plugins.FirstOrDefault(p => string.Equals(PluginName(p), pluginName, StringComparison.OrdinalIgnoreCase)) ??
                                    plugins.FirstOrDefault(p => PluginName(p).IndexOf(pluginName, StringComparison.OrdinalIgnoreCase) >= 0);
            if (plugin == null) throw new ArgumentException("Plugin not found: " + pluginName + ". Available: " + string.Join(", ", plugins.Select(PluginName)));
            var applied = new JObject();
            var failed = new JObject();
            IServerConnectionSettings cs = CreateSettings(plugin, a["settings"] as JObject ?? new JObject(), applied, failed);
            IServerHandler s = plugin.AddServer();
            bool? swsim = a["start_with_simulation"] != null ? (bool?)a["start_with_simulation"].ToObject<bool>() : null;
            if (swsim.HasValue) s.StartWithSimulation = swsim.Value;
            // VC stores the settings of a server when it connects with them
            bool connected = false;
            string error = null;
            int before = VcConnectivity.MessageCount();
            if (cs.ContainsAllRequiredInfo)
            {
                try { connected = s.Connect(cs); } catch (Exception ex) { error = ex.Message; }
            }
            var res = new JObject
            {
                ["created_server"] = ServerLabel(s, core.ConnectionPlugins.SelectMany(p => p.Servers).ToList().IndexOf(s)), ["connected"] = connected, ["applied_settings"] = applied, ["status"] = VcConnectivity.StatusOf(core)
            };
            if (failed.Count > 0) res["failed_settings"] = failed;
            if (!cs.ContainsAllRequiredInfo) res["note"] = "The settings are incomplete (see action=plugins); the server was created but not connected.";
            else if (!connected)
            {
                res["note"] = "The server was created, but the connection failed" + (error != null ? ": " + error : "") +
                              ". Check the address and that the server is running, then use action=connect.";
                var msgs = VcConnectivity.MessagesSince(before);
                if (msgs.Count > 0) res["messages"] = new JArray(msgs);
            }
            else res["note"] = "Browse the server variables with action=browse_server.";
            return res;
        }

        private static JObject AddPair(IConnectivityCore core, JObject a)
        {
            IVariableGroupHandler g = FindGroup(core, a);
            SimulationVariableInfo sim = FindSimVariable(core, Req(a, "variable"));
            string serverPath = Req(a, "server_item");
            IServerHandler s = g.ServerHandler;
            if (!s.Connected) throw new ArgumentException("Server '" + s.DisplayName + "' is not connected; connect it first so that its variables can be found.");
            ITreeNode node = Walk(s.GetStructure(false) ?? new List<ITreeNode>(), serverPath);
            if (node.ValueItem == null) throw new ArgumentException("'" + serverPath + "' is a folder, not a variable.");
            IVariableGroupItem item = g.AddItem(sim, node.ValueItem);
            return new JObject
            {
                ["pair"] = item != null ? item.DisplayName : null, ["simulation"] = VariablePath(sim), ["server_item"] = serverPath,
                ["group"] = g.DisplayName, ["direction"] = g.DataFlowDirection.ToString()
            };
        }

        private static void TrySetName(IVariableGroupHandler g, string name)
        {
            try
            {
                object vg = g.VariableGroup;
                PropertyInfo pi = vg != null ? vg.GetType().GetProperty("Name") ?? vg.GetType().GetProperty("DisplayName") : null;
                if (pi != null && pi.CanWrite) pi.SetValue(vg, name);
            }
            catch (Exception)
            {
            }
        }

        // ---------------------------------------------------------------- Arguments

        private static string Str(JObject a, string n)
        {
            JToken t = a[n];
            return t == null || t.Type == JTokenType.Null ? null : t.ToString();
        }

        private static string Req(JObject a, string n)
        {
            string v = Str(a, n);
            if (string.IsNullOrEmpty(v)) throw new ArgumentException("Parameter '" + n + "' is missing.");
            return v;
        }

        private static int Int(JObject a, string n, int def)
        {
            JToken t = a[n];
            return t == null || t.Type == JTokenType.Null ? def : t.ToObject<int>();
        }

        private static double? Num(JObject a, string n)
        {
            JToken t = a[n];
            return t == null || t.Type == JTokenType.Null ? (double?)null : t.ToObject<double>();
        }
    }
}
