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
    /// Collision check of a simulation run (blocking vc_simulation_run and background runs): temporary collision detectors
    /// (each checked component against the others, attached components and carriers excluded), VC's collision events plus a
    /// fallback test, ignore rules and hidden geometry. Setup, Test and Dispose run on the UI thread.
    /// </summary>
    public static partial class VcTools
    {
        private sealed class CollisionCheck
        {
            private readonly SimRunMonitor monitor;
            private readonly List<string[]> ignore;
            private readonly bool stopOnCollision;
            private readonly List<ICollisionDetector> detectors = new List<ICollisionDetector>();
            private readonly List<EventHandler<CollisionDetectedEventArgs>> handlers = new List<EventHandler<CollisionDetectedEventArgs>>();
            private ISimWorld world;
            private ISimulation simulation;
            private bool switchedOn;
            private SimTicker ticker;

            /// <summary>Seconds of simulation time between two fallback checks (VC does not raise collision events in every session).</summary>
            private const double FallbackInterval = 0.05;

            private CollisionCheck(SimRunMonitor monitor, List<string[]> ignore, bool stopOnCollision)
            {
                this.monitor = monitor;
                this.ignore = ignore;
                this.stopOnCollision = stopOnCollision;
            }

            public int Detectors { get { return detectors.Count; } }
            public bool StopOnCollision { get { return stopOnCollision; } }

            public static CollisionCheck Setup(JObject a, ISimWorld world, ISimulation simulation, SimRunMonitor monitor, List<string> notes, bool stopOnCollision)
            {
                var cc = new CollisionCheck(monitor, ParseCollisionIgnore(a["collision_ignore"] as JArray), stopOnCollision)
                {
                    world = world,
                    simulation = simulation
                };
                try
                {
                    cc.Create(a, notes);
                }
                catch (Exception)
                {
                    cc.Dispose();
                    throw;
                }
                return cc;
            }

            private void Create(JObject a, List<string> notes)
            {
                // Own, temporary detectors (layout items that are not saved): each checked component against all the others
                List<ISimComponent> all = world.Components.ToList();
                List<ISimComponent> subjects;
                JArray names = a["collision_components"] as JArray;
                if (names != null && names.Count > 0)
                    subjects = names.Select(n => FindComponent(n.ToString())).ToList();
                else
                    subjects = all.Where(c => c.Behaviors.Any(b => b.Type == BehaviorType.RobotController)).ToList();
                if (subjects.Count == 0)
                    notes.Add("Collision check: no robots in the layout; please specify collision_components.");
                JArray againstNames = a["collision_against"] as JArray;
                HashSet<ISimComponent> against = againstNames != null && againstNames.Count > 0
                    ? new HashSet<ISimComponent>(againstNames.Select(n => FindComponent(n.ToString()))) : null;
                // each pair of checked components is tested once (by the first of the two)
                var checkedSubjects = new HashSet<ISimComponent>();
                foreach (ISimComponent subject in subjects)
                {
                    checkedSubjects.Add(subject);
                    // Attached components (grippers, gripped parts) belong to the checked component, not to the environment
                    List<ISimComponent> attached = all.Where(c => c != subject && IsAttachedTo(c, subject)).ToList();
                    // what the subject stands on (pedestal, track, controller it is plugged into) always touches it
                    List<ISimComponent> carriers = all.Where(c => c != subject && IsAttachedTo(subject, c)).ToList();
                    List<NodeListEntry> others = all.Where(c => c != subject && !attached.Contains(c) && !checkedSubjects.Contains(c) &&
                                                                !carriers.Contains(c) && (against == null || against.Contains(c)))
                        .Select(c => new NodeListEntry(c.RootNode, NodeEntryScope.Component, NodeEntryType.Include)).ToList();
                    if (others.Count == 0) continue;
                    ICollisionDetector det = world.CreateLayoutItem<ICollisionDetector>("VcMcp collision check " + subject.Name);
                    detectors.Add(det);
                    det.IsPersistent = false;
                    det.IsManaged = false;     // do not take over the global settings of the Collision Detectors panel
                    det.SetNodeListA(new[] { subject }.Concat(attached)
                        .Select(c => new NodeListEntry(c.RootNode, NodeEntryScope.Component, NodeEntryType.Include)).ToList());
                    det.SetNodeListB(others);
                    // with ignore rules VC must not stop by itself on an ignored contact; the run loop stops instead
                    det.StopOnCollision = stopOnCollision && ignore.Count == 0;
                    det.DetectFirstCollisionOnly = false;
                    det.IgnoreInvisible = true;
                    det.Highlight = false;
                    det.IsEnabled = true;
                    EventHandler<CollisionDetectedEventArgs> handler = (s, e) =>
                    {
                        if (inCollisionTest) return;   // raised by our own check on this thread: recorded there
                        double t = SafeElapsed(simulation);
                        try
                        {
                            // Without records VC does not say with what; the fallback check finds the partner
                            if (e.Collisions != null)
                                foreach (ICollisionRecord r in e.Collisions) RecordCollision(monitor, ignore, r, t, true);
                        }
                        catch (Exception)
                        {
                        }
                        // StopOnCollision already stops the simulation; this is a backup that does not block the simulation thread
                        if (stopOnCollision && monitor.HasCollision)
                        {
                            VcDispatcher.Post(() =>
                            {
                                ISimulationService s2 = IoC.Get<ISimulationService>();
                                if (s2.IsSimulationRunning) s2.PauseSimulation();
                            });
                        }
                    };
                    det.CollisionDetected += handler;
                    handlers.Add(handler);
                }
                // Detectors in the layout are only tested during the simulation if collision detection is switched on in VC
                if (detectors.Count > 0 && !App.IsCollisionDetectionActivated)
                {
                    App.IsCollisionDetectionActivated = true;
                    switchedOn = true;
                    notes.Add("VC's collision detection was off; it was switched on for this run (also for the detectors of the layout) and then off again.");
                }
                Test(simulation.Elapsed);
                if (detectors.Count > 0) ticker = SimTicker.Start(simulation, FallbackInterval, Test);
            }

            /// <summary>Fallback check (at the start, regularly during the run and at the end).</summary>
            public void Test(double time)
            {
                if (detectors.Count == 0) return;
                inCollisionTest = true;
                try
                {
                    foreach (ICollisionDetector det in detectors)
                    {
                        try
                        {
                            foreach (ICollisionRecord r in det.TestAllCollisions()) RecordCollision(monitor, ignore, r, time, false);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                finally
                {
                    inCollisionTest = false;
                    monitor.TestDone();
                }
            }

            public void Report(JObject r, List<string> notes)
            {
                r["collisions"] = monitor.CollisionList();
                if (monitor.HiddenHits > 0)
                    notes.Add(monitor.HiddenHits + " contact(s) of hidden geometry (hidden node, feature or geometry set) were not counted.");
                if (monitor.IgnoredHits > 0)
                    notes.Add(monitor.IgnoredHits + " contact(s) matched collision_ignore and were not counted.");
                if (monitor.HasCollision && monitor.CollisionEvents == 0)
                    notes.Add("The collisions were found only by the fallback check; VC raised no collision events during the run.");
            }

            /// <summary>Removes the temporary detectors and restores VC's collision detection switch. Safe to call twice.</summary>
            public void Dispose()
            {
                ticker?.Stop();
                ticker = null;
                for (int i = 0; i < detectors.Count; i++)
                {
                    ICollisionDetector det = detectors[i];
                    try { if (i < handlers.Count) det.CollisionDetected -= handlers[i]; } catch (Exception) { }
                    try
                    {
                        world.DeleteLayoutItem(det);
                    }
                    catch (Exception)
                    {
                        try { det.Destroy(); } catch (Exception) { }
                    }
                }
                detectors.Clear();
                handlers.Clear();
                if (switchedOn)
                {
                    try { App.IsCollisionDetectionActivated = false; } catch (Exception) { }
                    switchedOn = false;
                }
            }
        }
    }
}
