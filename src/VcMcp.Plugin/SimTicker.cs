// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// Calls an action every 'interval' seconds of SIMULATION time, from VC's scheduler (ISimulation.ScheduleCallback).
    /// SimulationRender is not raised in every session (no rendered frames during a fast run), so samplers that rely only
    /// on it get two samples (start and end). Before the action, ISimulation.Update() makes joint values and world
    /// matrices current (they are otherwise updated only when VC renders). Stop() ends it; a callback still scheduled
    /// then does nothing.
    /// </summary>
    internal sealed class SimTicker
    {
        private readonly ISimulation simulation;
        private readonly double interval;
        private readonly Action<double> tick;
        private bool active;

        public int Ticks { get; private set; }

        private SimTicker(ISimulation simulation, double interval, Action<double> tick)
        {
            this.simulation = simulation;
            this.interval = Math.Max(0.001, interval);
            this.tick = tick;
        }

        /// <summary>UI thread, before the run starts. Returns null if VC refuses the callback.</summary>
        public static SimTicker Start(ISimulation simulation, double interval, Action<double> tick)
        {
            var t = new SimTicker(simulation, interval, tick) { active = true };
            return t.Schedule() ? t : null;
        }

        public void Stop()
        {
            active = false;
        }

        private bool Schedule()
        {
            if (!active) return false;
            try
            {
                simulation.ScheduleCallback(interval, SimEventSchedulingOrder.InSchedulingOrder, OnTick);
                return true;
            }
            catch (Exception)
            {
                active = false;
                return false;
            }
        }

        private void OnTick(double time)
        {
            if (!active) return;
            Ticks++;
            try { simulation.Update(); } catch (Exception) { }
            try { tick(time); } catch (Exception) { }
            Schedule();
        }
    }
}
