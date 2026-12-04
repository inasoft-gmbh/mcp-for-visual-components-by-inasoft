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
    /// Undo support for the MCP tools, with the mechanism of Visual Components itself.
    /// The API does not record anything automatically: every tool builds its <see cref="Change"/> objects
    /// itself, inside one <see cref="UndoScope"/> per tool call (disposing the scope = one entry in the undo list).
    /// The undo service is not thread-safe; the tool handlers run on the UI thread.
    /// </summary>
    internal static class UndoHelper
    {
        /// <summary>Runs the action in a new undo scope. Everything recorded in it becomes one undo entry.</summary>
        public static T Run<T>(Func<UndoScope, T> action)
        {
            using (UndoScope scope = UndoScope.CreateNew())
            {
                return action(scope);
            }
        }

        /// <summary>
        /// Records a value change. Uses <see cref="PropertyChange"/> (reflection on the target, as the property editor
        /// of Visual Components does); if the target type does not allow that (e.g. ambiguous property), a
        /// <see cref="MethodChange{TTarget}"/> with the given setter is used instead.
        /// </summary>
        public static void AddValueChange<T>(UndoScope scope, T target, string propertyName, object oldValue, object newValue,
                                             Action<T, object> setter) where T : class
        {
            if (Equals(oldValue, newValue)) return;
            Change change;
            // Argument order verified by reflection: PropertyChange(target, propertyName, newValue, oldValue) and
            // MethodChange<T>(target, redoMethod, undoMethod). Swapping them makes undo and redo do the opposite.
            try
            {
                change = new PropertyChange(target, propertyName, newValue, oldValue);
            }
            catch (Exception)
            {
                change = new MethodChange<T>(target, t => setter(t, newValue), t => setter(t, oldValue));
            }
            scope.AddChange(change);
        }

        /// <summary>Sets the value of a property (component or behavior) and records the change.</summary>
        public static void SetProperty(UndoScope scope, IProperty property, object value)
        {
            object old = property.Value;
            property.Value = value;
            AddValueChange(scope, property, "Value", old, property.Value, (p, v) => p.Value = v);
        }

        /// <summary>Sets the value of a signal and records the change.</summary>
        public static void SetSignal(UndoScope scope, ISignal signal, object value)
        {
            object old = signal.Value;
            signal.Value = value;
            AddValueChange(scope, signal, "Value", old, signal.Value, (s, v) => s.Value = v);
        }

        /// <summary>Positions a component in world coordinates and records the change (like moving it in the 3D view).</summary>
        public static void SetTransform(UndoScope scope, ISimComponent component, Matrix transform)
        {
            Matrix old = component.TransformationInWorld;
            component.TransformationInWorld = transform;
            AddTransformChange(scope, component, old, component.TransformationInWorld);
        }

        public static void AddTransformChange(UndoScope scope, ISimComponent component, Matrix oldValue, Matrix newValue)
        {
            if (SameMatrix(oldValue, newValue)) return;
            AddValueChange(scope, component, "TransformationInWorld", oldValue, newValue, (c, v) => c.TransformationInWorld = (Matrix)v);
        }

        /// <summary>
        /// Deletes a component so that it can be restored, as the Delete command of Visual Components does:
        /// memento from <see cref="IUndoHelper.CreateComponentMemento"/>, <see cref="ComponentDeleteChange"/>, then delete.
        /// </summary>
        public static void DeleteComponent(UndoScope scope, ISimWorld world, ISimComponent component)
        {
            IComponentMemento memento = IoC.Get<IUndoHelper>().CreateComponentMemento();
            memento.SaveState(component);
            scope.AddChange(new ComponentDeleteChange(world, memento));
            world.DeleteComponent(component);
        }

        /// <summary>Records that the components were created (loaded, cloned, imported): undo deletes them, redo restores them.</summary>
        public static void AddCreated(UndoScope scope, ISimWorld world, IEnumerable<ISimComponent> created)
        {
            List<ISimComponent> list = created.Where(c => c != null).ToList();
            var set = new HashSet<ISimComponent>(list);
            foreach (ISimComponent c in list)
            {
                // Components attached to another created component are deleted and restored together with it
                ISimComponent owner = null;
                try
                {
                    ISimNode parent = c.RootNode.Parent;
                    owner = parent != null ? parent.Component : null;
                }
                catch (Exception)
                {
                }
                if (owner != null && !owner.Equals(c) && set.Contains(owner)) continue;
                scope.AddChange(new ComponentCreateChange(world, c));
            }
        }

        /// <summary>Records a change of the parent node (attach / detach) together with the world position.</summary>
        public static void AddHierarchyChange(UndoScope scope, ISimComponent component, ISimNode oldParent, Matrix oldWorld,
                                              ISimNode newParent, Matrix newWorld)
        {
            // MethodChange<T>(target, redoMethod, undoMethod)
            scope.AddChange(new MethodChange<ISimComponent>(component,
                c => Reparent(c, newParent, newWorld),
                c => Reparent(c, oldParent, oldWorld)));
        }

        private static void Reparent(ISimComponent component, ISimNode parent, Matrix world)
        {
            if (parent != null && !SameNode(component.RootNode.Parent, parent)) component.RootNode.AttachTo(parent);
            component.TransformationInWorld = world;
        }

        /// <summary>Nodes are wrappers of native objects: compare them by IWrapper equality / native pointer, not by reference.</summary>
        public static bool SameNode(ISimNode a, ISimNode b)
        {
            if (a == null || b == null) return a == null && b == null;
            return a.Equals(b) || a.Pointer == b.Pointer;
        }

        public static bool SameMatrix(Matrix a, Matrix b)
        {
            Vector3 pa = a.GetP(), pb = b.GetP(), ra = a.GetWPR(), rb = b.GetWPR();
            const double eps = 1e-6;
            return Math.Abs(pa.X - pb.X) < eps && Math.Abs(pa.Y - pb.Y) < eps && Math.Abs(pa.Z - pb.Z) < eps &&
                   Math.Abs(ra.X - rb.X) < eps && Math.Abs(ra.Y - rb.Y) < eps && Math.Abs(ra.Z - rb.Z) < eps;
        }

        /// <summary>
        /// Makes a tool that changes the layout through Python undoable by recording, in C#, the effects that the
        /// Python function is known to have: new components, changed position or parent of the named components and,
        /// if requested, changed interface connections. The snapshot is taken before the call and compared afterwards.
        /// If <paramref name="prepare"/> throws (e.g. a component name does not exist), the tool runs without
        /// recording and reports its own error.
        /// </summary>
        public static Func<JObject, ToolResult> AroundSnapshot(Func<JObject, ToolResult> inner, Func<JObject, LayoutSnapshot> prepare)
        {
            return a =>
            {
                using (UndoScope scope = UndoScope.CreateNew())
                {
                    LayoutSnapshot snapshot = null;
                    try
                    {
                        snapshot = prepare(a);
                    }
                    catch (Exception)
                    {
                    }
                    try
                    {
                        return inner(a);
                    }
                    finally
                    {
                        if (snapshot != null)
                        {
                            try
                            {
                                snapshot.Commit(scope);
                            }
                            catch (Exception ex)
                            {
                                try { IoC.Get<IMessageService>().AddWarning("MCP: the change could not be recorded for undo: " + ex.Message); }
                                catch (Exception) { }
                            }
                        }
                    }
                }
            };
        }
    }

    /// <summary>
    /// Undo for tools that change robot programs through Python: the programs of the affected robots are taken as data
    /// before and after the call (program_snapshot in vcmcp_lib.py); if they differ, one undo entry restores the old
    /// program and redo the new one (program_restore).
    /// </summary>
    internal static class ProgramUndo
    {
        public static Func<JObject, ToolResult> Around(Func<JObject, ToolResult> inner, Func<JObject, IEnumerable<string>> robots)
        {
            return a =>
            {
                List<string> names = null;
                JObject before = null;
                try
                {
                    names = (robots(a) ?? Enumerable.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();
                    if (names.Count > 0) before = PythonRunner.Call("program_snapshot", new JObject { ["components"] = new JArray(names) }) as JObject;
                }
                catch (Exception)
                {
                    before = null;      // e.g. not a robot: the tool reports its own error
                }

                ToolResult result = inner(a);
                if (before == null || before.Count == 0 || result.IsError) return result;
                try
                {
                    var after = PythonRunner.Call("program_snapshot", new JObject { ["components"] = new JArray(names) }) as JObject;
                    if (after == null) return result;
                    ISimWorld world = IoC.Get<IApplication>().WorldManager.ActiveWorld;
                    using (UndoScope scope = UndoScope.CreateNew())
                    {
                        foreach (JProperty p in before.Properties())
                        {
                            JObject oldData = p.Value as JObject, newData = after[p.Name] as JObject;
                            if (oldData == null || newData == null || JToken.DeepEquals(oldData, newData)) continue;
                            ISimComponent robot = world.FindComponent(p.Name);
                            if (robot == null) continue;
                            string name = p.Name;
                            // MethodChange<T>(target, redoMethod, undoMethod)
                            scope.AddChange(new MethodChange<ISimComponent>(robot, c => Restore(name, newData), c => Restore(name, oldData)));
                        }
                    }
                }
                catch (Exception ex)
                {
                    try { IoC.Get<IMessageService>().AddWarning("MCP: the program change could not be recorded for undo: " + ex.Message); }
                    catch (Exception) { }
                }
                return result;
            };
        }

        private static void Restore(string robot, JObject program)
        {
            PythonRunner.Call("program_restore", new JObject { ["programs"] = new JObject { [robot] = program } });
        }
    }

    /// <summary>
    /// State of the layout before a tool call that runs Python. <see cref="Commit"/> compares it with the state
    /// afterwards and records the differences as undo changes.
    /// </summary>
    internal sealed class LayoutSnapshot
    {
        private class Placement
        {
            public ISimComponent Component;
            public ISimNode Parent;
            public Matrix World;
        }

        private readonly ISimWorld world;
        private readonly HashSet<ISimComponent> before;
        private readonly List<Placement> placements = new List<Placement>();
        private readonly SimInterfaceConnectionChange connections;

        /// <param name="world">The active world.</param>
        /// <param name="trackCreated">true: components that appear during the call are recorded as created.</param>
        /// <param name="components">Components whose position and parent node are compared.</param>
        /// <param name="trackInterfaces">true: the interface connections of <paramref name="components"/> are recorded
        /// (<see cref="SimInterfaceConnectionChange"/> stores the connections at construction and swaps them on undo/redo).</param>
        public LayoutSnapshot(ISimWorld world, bool trackCreated, IEnumerable<ISimComponent> components, bool trackInterfaces)
        {
            this.world = world;
            if (trackCreated) before = new HashSet<ISimComponent>(world.Components);
            List<ISimComponent> list = (components ?? Enumerable.Empty<ISimComponent>()).Where(c => c != null).Distinct().ToList();
            foreach (ISimComponent c in list)
            {
                placements.Add(new Placement { Component = c, Parent = c.RootNode.Parent, World = c.TransformationInWorld });
            }
            if (trackInterfaces && list.Count > 0) connections = new SimInterfaceConnectionChange(list);
        }

        public void Commit(UndoScope scope)
        {
            if (before != null)
                UndoHelper.AddCreated(scope, world, world.Components.Where(c => !before.Contains(c)).ToList());

            foreach (Placement p in placements)
            {
                ISimNode parent = p.Component.RootNode.Parent;
                Matrix now = p.Component.TransformationInWorld;
                if (!UndoHelper.SameNode(parent, p.Parent))
                    UndoHelper.AddHierarchyChange(scope, p.Component, p.Parent, p.World, parent, now);
                else
                    UndoHelper.AddTransformChange(scope, p.Component, p.World, now);
            }

            // Last, so that undo (which runs the changes in reverse order) disconnects before restoring positions
            if (connections != null) scope.AddChange(connections);
        }
    }

    /// <summary>
    /// Counterpart of <see cref="ComponentDeleteChange"/> for components created by a tool:
    /// undo saves the component in a memento and deletes it, redo restores it from the memento.
    /// </summary>
    internal sealed class ComponentCreateChange : Change
    {
        private readonly ISimWorld world;
        private readonly IComponentMemento memento;
        private ISimComponent component;

        public ComponentCreateChange(ISimWorld world, ISimComponent component)
        {
            if (world == null) throw new ArgumentNullException("world");
            if (component == null) throw new ArgumentNullException("component");
            this.world = world;
            this.component = component;
            memento = IoC.Get<IUndoHelper>().CreateComponentMemento();
        }

        protected override void DoUndo()
        {
            memento.SaveState(component);
            world.DeleteComponent(component);
        }

        protected override void DoRedo()
        {
            ISimComponent restored = memento.RestoreState();
            if (restored != null) component = restored;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) memento.Dispose();
        }
    }
}
