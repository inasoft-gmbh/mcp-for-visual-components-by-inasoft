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
using VisualComponents.UX.Shared;

namespace VcMcp
{
    /// <summary>
    /// Physics behaviours (Modeling tab > Physics: entity, joint, cable, path, container). They are created with VC's own
    /// commands, including their licence check: the tool makes the node active in the Modeling context and runs the
    /// command, exactly as a click on the ribbon button would do. The commands are not interactive.
    /// </summary>
    public static partial class VcTools
    {
        private const string ModelingContextId = "Author";

        private static readonly Dictionary<string, string> PhysicsCommands = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["entity"] = "CreatePhysicsEntityBehaviorCommand",
            ["joint"] = "CreatePhysicsJointD6BehaviorCommand",
            ["cable"] = "CreatePhysicsRopeBehaviorCommand",
            ["path"] = "CreatePhysicsConveyorBehaviorCommand",
            ["container"] = "CreatePhysicsContainerBehaviorCommand"
        };

        private static void AddPhysicsTools(List<McpTool> tools)
        {
            tools.Add(new McpTool
            {
                Name = "vc_physics",
                Description =
                    "Physics behaviours of components (Modeling > Physics). list shows the physics behaviours (with their properties " +
                    "when a component is given); " +
                    "add creates one on a node of a component: entity (rigid body with mass that falls and collides), joint (D6 joint " +
                    "between two entities), cable, path (physics conveyor) or container; set changes properties of a behaviour " +
                    "(for references give the name of a node or behaviour of the same component); remove deletes it. " +
                    "Physics only acts while the simulation runs with physics enabled.",
                InputSchema = Schema(
                    Prop("action", "string", "list | add | set | remove", true, "list", "add", "set", "remove"),
                    Prop("component", "string", "Component name (list: optional filter)"),
                    Prop("type", "string", "add: entity, joint, cable, path or container", false, "entity", "joint", "cable", "path", "container"),
                    Prop("node", "string", "add: name of the node (link) that gets the behaviour (default: root node of the component)"),
                    Prop("name", "string", "add: name of the new behaviour"),
                    Prop("behavior", "string", "set/remove: name of the behaviour"),
                    Prop("properties", "object", "add/set: property values, e.g. {\"Mass\": 2.5}")),
                Handler = Physics
            });
        }

        private static bool IsPhysics(IBehavior b)
        {
            int t = (int)b.Type;
            return t >= (int)BehaviorType.PhysicsEntity && t <= (int)BehaviorType.PhysicsContainer;
        }

        private static ToolResult Physics(JObject a)
        {
            string action = (Str(a, "action") ?? "list").ToLowerInvariant();
            switch (action)
            {
                case "list":
                {
                    string filter = Str(a, "component");
                    IEnumerable<ISimComponent> comps = string.IsNullOrEmpty(filter)
                        ? (IEnumerable<ISimComponent>)World.Components
                        : new[] { FindComponent(filter) };
                    var arr = new JArray();
                    foreach (ISimComponent c in comps)
                        foreach (IBehavior b in AllBehaviors(c.RootNode).Where(IsPhysics))
                            arr.Add(PhysicsInfo(c, b, !string.IsNullOrEmpty(filter)));
                    return ToolResult.FromJson(new JObject { ["count"] = arr.Count, ["behaviors"] = arr });
                }
                case "add":
                {
                    ISimComponent c = FindComponent(Str(a, "component", true));
                    string type = Str(a, "type", true);
                    if (!PhysicsCommands.TryGetValue(type, out string commandId))
                        throw new ArgumentException("Unknown type. Allowed: " + string.Join(", ", PhysicsCommands.Keys));
                    ISimNode node = string.IsNullOrEmpty(Str(a, "node")) ? c.RootNode : FindNodeIn(c, Str(a, "node"));
                    IBehavior created = RunCreateBehaviorCommand(c, node, commandId);
                    string name = Str(a, "name");
                    if (!string.IsNullOrEmpty(name)) created.Name = name;
                    if (a["properties"] is JObject props) SetBehaviorProperties(c, created, props);
                    return ToolResult.FromJson(new JObject { ["created"] = PhysicsInfo(c, created, true) });
                }
                case "set":
                {
                    ISimComponent c = FindComponent(Str(a, "component", true));
                    IBehavior b = FindPhysicsBehavior(c, Str(a, "behavior", true));
                    if (!(a["properties"] is JObject props)) throw new ArgumentException("Parameter 'properties' is missing.");
                    SetBehaviorProperties(c, b, props);
                    return ToolResult.FromJson(new JObject { ["changed"] = PhysicsInfo(c, b, true) });
                }
                case "remove":
                {
                    ISimComponent c = FindComponent(Str(a, "component", true));
                    IBehavior b = FindPhysicsBehavior(c, Str(a, "behavior", true));
                    string name = b.Name;
                    b.Node.RemoveBehavior(b);
                    App.SetLayoutModified();
                    return ToolResult.FromJson(new JObject { ["removed"] = name, ["component"] = c.Name });
                }
                default:
                    throw new ArgumentException("Unknown action. Allowed: list, add, set, remove");
            }
        }

        /// <summary>Runs one of VC's "create behaviour" commands for a node and returns the new behaviour.</summary>
        private static IBehavior RunCreateBehaviorCommand(ISimComponent c, ISimNode node, string commandId)
        {
            IActionItem item = IoC.Get<ICommandRegistry>().FindItem(commandId);
            if (item == null) throw new ArgumentException("The command '" + commandId + "' is not available in this installation.");

            IApplicationContext context = IoC.Get<IApplicationContext>();
            string previous = CurrentContext();
            var before = new HashSet<IBehavior>(node.Behaviors);
            try
            {
                if (!string.Equals(previous, ModelingContextId, StringComparison.OrdinalIgnoreCase))
                    context.SetContext(ModelingContextId);
                IAuthorContext author = IoC.Get<IAuthorContext>();
                author.SetActiveNodes(new[] { node });
                item.EvaluateCanExecute();
                if (!item.CanExecute)
                    throw new InvalidOperationException("VC does not allow '" + commandId + "' for " + c.Name + "::" + node.Name +
                        " (licence or Modeling context).");
                item.Execute();
            }
            finally
            {
                if (!string.IsNullOrEmpty(previous) && !string.Equals(previous, ModelingContextId, StringComparison.OrdinalIgnoreCase))
                {
                    try { context.SetContext(previous); } catch (Exception) { }
                }
            }
            IBehavior created = node.Behaviors.FirstOrDefault(b => !before.Contains(b));
            if (created == null)
                throw new InvalidOperationException("VC did not create the behaviour (no licence for modeling, or the node is not editable).");
            return created;
        }

        private static IEnumerable<IBehavior> AllBehaviors(ISimNode node)
        {
            foreach (IBehavior b in node.Behaviors) yield return b;
            foreach (ISimNode child in node.Children)
                foreach (IBehavior b in AllBehaviors(child))
                    yield return b;
        }

        private static IEnumerable<ISimNode> AllNodes(ISimNode node)
        {
            yield return node;
            foreach (ISimNode child in node.Children)
                foreach (ISimNode n in AllNodes(child))
                    yield return n;
        }

        private static ISimNode FindNodeIn(ISimComponent c, string name)
        {
            ISimNode n = AllNodes(c.RootNode).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (n == null)
                throw new ArgumentException("Node not found in " + c.Name + ": " + name + ". Nodes: " +
                    string.Join(", ", AllNodes(c.RootNode).Select(x => x.Name)));
            return n;
        }

        private static IBehavior FindPhysicsBehavior(ISimComponent c, string name)
        {
            IBehavior b = AllBehaviors(c.RootNode).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (b == null) throw new ArgumentException("Behaviour not found in " + c.Name + ": " + name);
            return b;
        }

        private static JObject PhysicsInfo(ISimComponent c, IBehavior b, bool withProperties)
        {
            var o = new JObject
            {
                ["component"] = c.Name,
                ["node"] = b.Node != null ? b.Node.Name : null,
                ["name"] = b.Name,
                ["type"] = b.Type.ToString()
            };
            if (withProperties) o["properties"] = DescribeProperties(b);
            return o;
        }

        private static void SetBehaviorProperties(ISimComponent c, IBehavior b, JObject props)
        {
            foreach (JProperty jp in props.Properties())
            {
                IProperty p = b.GetProperty(jp.Name);
                if (p == null)
                    throw new ArgumentException("Property not found: " + b.Name + "." + jp.Name + ". Available: " +
                        string.Join(", ", b.Properties.Select(x => x.Name)));
                object value = ConvertReferenceOrValue(c, jp.Value, p);
                UndoHelper.Run(scope =>
                {
                    UndoHelper.SetProperty(scope, p, value);
                    return true;
                });
            }
            App.SetLayoutModified();
        }

        /// <summary>Like ConvertValue, but also resolves references to nodes and behaviours of the component by name.</summary>
        private static object ConvertReferenceOrValue(ISimComponent c, JToken value, IProperty p)
        {
            Type t = p.PropertyType;
            if (t != null && value.Type == JTokenType.String)
            {
                string name = (string)value;
                if (typeof(ISimNode).IsAssignableFrom(t)) return FindNodeIn(c, name);
                if (typeof(IBehavior).IsAssignableFrom(t))
                {
                    IBehavior b = AllBehaviors(c.RootNode).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (b == null) throw new ArgumentException("Behaviour not found in " + c.Name + ": " + name);
                    return b;
                }
            }
            return ConvertValue(value, t, p);
        }
    }
}
