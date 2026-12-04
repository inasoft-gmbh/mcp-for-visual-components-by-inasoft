// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System.ComponentModel.Composition;
using VisualComponents.UX.Shared;

namespace VcMcp
{
    /// <summary>
    /// Docked "MCP Server" panel on the right-hand side, in the same tab group as "Properties".
    /// Visual Components finds it via the MEF export and manages docking, closing and the saved layout.
    /// </summary>
    [Export(typeof(IDockableScreen))]
    [PartCreationPolicy(CreationPolicy.Shared)]
    public class McpPanelViewModel : DockableScreen
    {
        public const string Id = "VcMcpPanel";

        private McpPanelView view;

        public McpPanelViewModel()
        {
            DisplayName = Loc.T("Title");
            PanelId = Id;
            PaneLocation = DesiredPaneLocation.DockedRight;
            // Same IDs as the Properties panel: the panel appears there as an additional tab
            TabGroupId = "Vc_R_TabGroup";
            SplitPaneId = "VcDockedRightSplitPane";
            DesiredPanePosition = 30;
            Width = 340;
            ContextFilter = "All";
            IsVisible = false;
        }

        /// <summary>The view of the panel (created on first access).</summary>
        public McpPanelView View
        {
            get { return view ?? (view = new McpPanelView()); }
        }

        /// <summary>After a language change: panel title (Caliburn raises the change notification) and the texts of the view.</summary>
        public void RefreshTexts()
        {
            DisplayName = Loc.T("Title");
            if (view != null) view.RefreshTexts();
        }

        /// <summary>
        /// Returns the view directly instead of letting Caliburn look it up via the naming convention (…ViewModel -> …View):
        /// this way the panel does not depend on whether the plugin assembly is known there.
        /// </summary>
        public override object GetView(object context = null)
        {
            return View;
        }
    }
}
