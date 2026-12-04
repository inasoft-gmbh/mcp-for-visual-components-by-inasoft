// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.IO;
using System.Linq;
using System.Text;
using Caliburn.Micro;
using Newtonsoft.Json.Linq;
using VisualComponents.Connectivity.Core;

namespace VcMcp
{
    /// <summary>
    /// Access to the Connectivity add-on of Visual Components (OPC UA, MQTT, ...).
    /// Separate class so that the plugin also loads when the add-on is not present: the types from
    /// VisualComponents.Connectivity.Core are only resolved on the first call.
    /// </summary>
    internal static class VcConnectivity
    {
        private const string NotEnabled =
            "The Connectivity add-on is not enabled in Visual Components. Enable it under File > Options > Add-on > Connectivity, " +
            "then restart VC.";

        public static ToolResult Run(JObject a, string action, string server, string path, string xml)
        {
            try
            {
                string act = (action ?? "").ToLowerInvariant();
                switch (act)
                {
                    case "browse_server":
                    case "browse_simulation":
                    case "add_server":
                    case "remove_server":
                    case "add_group":
                    case "remove_group":
                    case "add_pair":
                    case "remove_pair":
                    case "lock":
                    case "unlock":
                    case "plugins":
                        return VcConnectivityEdit.Run(a, act);
                }
                return RunCore(act, server, path, xml);
            }
            catch (FileNotFoundException ex)
            {
                if (ex.Message.Contains("Connectivity")) return ToolResult.FromText(NotEnabled, true);
                throw;
            }
        }

        /// <summary>The Connectivity core, or null if the add-on is not enabled.</summary>
        internal static IConnectivityCore Core()
        {
            IConnectivityCore core = null;
            try
            {
                core = IoC.GetAll<IConnectivityCore>().FirstOrDefault();
            }
            catch (Exception)
            {
            }
            return core != null && core.IsAddOnEnabled ? core : null;
        }

        internal static ToolResult NotEnabledResult()
        {
            return ToolResult.FromText(NotEnabled, true);
        }

        internal static JObject StatusOf(IConnectivityCore core)
        {
            return Status(core);
        }

        private static ToolResult RunCore(string action, string server, string path, string xml)
        {
            IConnectivityCore core = Core();
            if (core == null) return ToolResult.FromText(NotEnabled, true);

            switch (action)
            {
                case "status":
                    return ToolResult.FromJson(Status(core));

                case "export":
                    string config = core.SerializeConfiguration();
                    if (!string.IsNullOrEmpty(path))
                    {
                        string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
                        Directory.CreateDirectory(Path.GetDirectoryName(full));
                        File.WriteAllText(full, config, new UTF8Encoding(false));
                        return ToolResult.FromText("Configuration saved: " + full);
                    }
                    return ToolResult.FromText(config);

                case "import":
                    if (string.IsNullOrEmpty(xml))
                    {
                        if (string.IsNullOrEmpty(path)) throw new ArgumentException("Specify 'xml' or 'path'.");
                        xml = File.ReadAllText(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path)));
                    }
                    int count = MessageCount();
                    if (!core.LoadConfiguration(xml, false))
                    {
                        var lines = MessagesSince(count);
                        return ToolResult.FromText("The configuration could not be loaded." +
                            (lines.Count > 0 ? " Messages:\n" + string.Join("\n", lines) : " See vc_get_messages."), true);
                    }
                    return ToolResult.FromJson(Status(core));

                case "clear":
                    core.ClearConfiguration();
                    return ToolResult.FromJson(Status(core));

                case "connect":
                case "disconnect":
                    // same lookup as the other actions: display name, or #1, #2 ... for servers that never connected
                    IServerHandler handler = VcConnectivityEdit.FindServer(core, server);
                    if (action == "connect")
                    {
                        if (handler.ConnectionSettings == null)
                            return ToolResult.FromText("Server '" + handler.DisplayName + "' has no connection settings yet. Remove it (action=remove_server) " +
                                                       "and create it again with action=add_server and settings (see action=plugins).", true);
                        int before = MessageCount();
                        bool connected;
                        string exception = null;
                        try { connected = handler.Connect(handler.ConnectionSettings); }
                        catch (Exception ex) { connected = false; exception = ex.Message; }
                        if (!connected)
                        {
                            // the reason is in the Output panel: return the messages written during the attempt
                            var lines = MessagesSince(before);
                            if (exception != null) lines.Insert(0, "[Exception] " + exception);
                            return ToolResult.FromText("Connection to '" + (string.IsNullOrEmpty(handler.DisplayName) ? server : handler.DisplayName) + "' failed." +
                                (lines.Count > 0 ? " Messages during the attempt:\n" + string.Join("\n", lines)
                                                 : " VC wrote no message about it; check address, port and that the server runs."), true);
                        }
                    }
                    else
                    {
                        handler.Disconnect();
                    }
                    return ToolResult.FromJson(Status(core));

                default:
                    throw new ArgumentException("Unknown action. Allowed: status, export, import, connect, disconnect, clear.");
            }
        }

        internal static int MessageCount()
        {
            try { return IoC.Get<VisualComponents.Create3D.IMessageService>().Messages.Count(); }
            catch (Exception) { return 0; }
        }

        /// <summary>Output messages (Info and above, without known noise) written since the given count.</summary>
        internal static System.Collections.Generic.List<string> MessagesSince(int count)
        {
            try
            {
                // the Connectivity add-on writes its errors through the UI dispatcher after Connect has returned:
                // let the dispatcher work (at most 3 s) until an error arrives (other queued calls may run meanwhile;
                // Connect has finished at this point, so nothing is half done)
                var service = IoC.Get<VisualComponents.Create3D.IMessageService>();
                var until = DateTime.Now.AddSeconds(3);
                while (DateTime.Now < until &&
                       !service.Messages.Skip(count).Any(m => m.Level >= VisualComponents.Create3D.MessageLevel.Warning))
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        new System.Action(() => frame.Continue = false));
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    System.Threading.Thread.Sleep(50);
                }
                var noise = KnownIssues.MessageNoise;
                return service.Messages.Skip(count)
                    .Where(m => m.Level >= VisualComponents.Create3D.MessageLevel.Info && !noise.Any(x => x.IsMatch(m.Text ?? "")))
                    .Select(m => "[" + m.Level + "] " + (m.Text ?? "").Trim()).Distinct().Take(20).ToList();
            }
            catch (Exception)
            {
                return new System.Collections.Generic.List<string>();
            }
        }

        private static JObject Status(IConnectivityCore core)
        {
            var plugins = new JArray();
            int serverIndex = 0;
            foreach (IPluginHandler plugin in core.ConnectionPlugins)
            {
                var servers = new JArray();
                foreach (IServerHandler s in plugin.Servers)
                {
                    string label = VcConnectivityEdit.ServerLabel(s, serverIndex++);
                    var groups = new JArray();
                    foreach (IVariableGroupHandler g in s.VariableGroups)
                    {
                        groups.Add(new JObject
                        {
                            ["name"] = g.DisplayName,
                            ["direction"] = g.DataFlowDirection.ToString(),
                            ["enabled"] = g.Enabled,
                            ["active"] = g.Active,
                            ["update_ms"] = g.CyclicUpdateRate.TotalMilliseconds,
                            ["failed_synchronizations"] = g.FailedItemSynchronizations,
                            ["variables"] = new JArray(g.GroupItems.Select(i => i.DisplayName))
                        });
                    }
                    servers.Add(new JObject
                    {
                        ["name"] = label,
                        ["connected"] = s.Connected,
                        ["start_with_simulation"] = s.StartWithSimulation,
                        ["variable_groups"] = groups
                    });
                }
                string name = plugin.GetType().Name;
                try
                {
                    object p = plugin.GetType().GetProperty("Plugin").GetValue(plugin);
                    if (p != null) name = p.GetType().Name;
                }
                catch (Exception)
                {
                }
                plugins.Add(new JObject { ["plugin"] = name, ["servers"] = servers });
            }
            return new JObject { ["addon_enabled"] = core.IsAddOnEnabled, ["plugins"] = plugins };
        }
    }
}
