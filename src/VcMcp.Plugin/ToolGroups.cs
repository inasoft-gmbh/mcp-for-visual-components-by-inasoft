// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Linq;

namespace VcMcp
{
    /// <summary>
    /// Groups of tools that can be switched off in the panel (Settings), so that a client gets fewer tool descriptions
    /// and spends less context on them. The core tools (layout, components, simulation, camera, Python) are always on.
    /// </summary>
    internal static class ToolGroups
    {
        public const string Core = "core";

        /// <summary>Switchable groups in display order.</summary>
        public static readonly string[] Switchable = { "robots", "process", "modeling", "documentation", "analysis", "connectivity" };

        private static readonly Dictionary<string, string> Explicit = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["vc_via_solver"] = "robots", ["vc_path_check"] = "robots", ["vc_cycle_time"] = "robots",
            ["vc_collision_detector"] = "robots", ["vc_motion_program"] = "robots", ["vc_motion_program_transfer"] = "robots",
            ["vc_robot_placement"] = "robots", ["vc_check_reach"] = "robots",
            ["vc_create_product_type"] = "process", ["vc_transport_link"] = "process", ["vc_navigation"] = "process",
            ["vc_assembly"] = "process", ["vc_flow_diagnose"] = "process", ["vc_process_cleanup"] = "process", ["vc_product_filter"] = "process", ["vc_pm_resources"] = "process", ["vc_palletize"] = "process", ["vc_human_pose"] = "process", ["vc_human"] = "process",
            ["vc_sublayout"] = "modeling", ["vc_save_component"] = "modeling", ["vc_import_cad"] = "modeling",
            ["vc_materials"] = "modeling", ["vc_component_script"] = "modeling", ["vc_geometry"] = "modeling",
            ["vc_physics"] = "modeling", ["vc_feature"] = "modeling", ["vc_colliders"] = "modeling", ["vc_property"] = "modeling", ["vc_props"] = "core", ["vc_relpose"] = "core",
            ["vc_link"] = "modeling", ["vc_mesh"] = "modeling", ["vc_parametrize"] = "modeling", ["vc_physics_settings"] = "modeling",
            ["vc_physics_stats"] = "modeling", ["vc_recorder"] = "modeling", ["vc_scatter"] = "modeling", ["vc_primitives"] = "modeling",
            ["vc_bom"] = "documentation", ["vc_views"] = "documentation", ["vc_layers"] = "documentation",
            ["vc_annotations"] = "documentation", ["vc_drawing"] = "documentation", ["vc_export_animation"] = "documentation",
            ["vc_statistics_dashboard"] = "analysis", ["vc_parameter_study"] = "analysis",
            ["vc_connectivity"] = "connectivity"
        };

        public static string GroupOf(string tool)
        {
            string g;
            if (Explicit.TryGetValue(tool, out g)) return g;
            if (tool.StartsWith("vc_robot_", StringComparison.OrdinalIgnoreCase)) return "robots";
            if (tool.StartsWith("vc_process_", StringComparison.OrdinalIgnoreCase) ||
                tool.StartsWith("vc_product_", StringComparison.OrdinalIgnoreCase)) return "process";
            return Core;
        }

        public static bool IsEnabled(McpSettings settings, string tool)
        {
            string g = GroupOf(tool);
            return g == Core || settings.DisabledToolGroups == null ||
                   !settings.DisabledToolGroups.Any(x => string.Equals(x, g, StringComparison.OrdinalIgnoreCase));
        }
    }
}
