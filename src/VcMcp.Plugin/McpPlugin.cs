// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.ComponentModel.Composition;
using System.Linq;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using Caliburn.Micro;
using VisualComponents.Create3D;
using VisualComponents.UX.Shared;

namespace VcMcp
{
    /// <summary>
    /// Entry point: loaded by Visual Components via MEF at startup.
    /// Starts the MCP server and sets up the "MCP" ribbon tab.
    /// </summary>
    [Export(typeof(IPlugin))]
    public class McpPlugin : IPlugin
    {
        // Ribbon: tab and groups
        private const string TabSite = "VcTabMcp";
        private const string GroupStatus = TabSite + "/VcMcpGroupStatus";
        private const string GroupServer = TabSite + "/VcMcpGroupServer";
        private const string GroupWindow = TabSite + "/VcMcpGroupWindow";

        // Icons: SVG files in the Icons\Mcp folder of Visual Components (the build copies them there)
        private const string IconOpen = "Mcp/mcpOpen";
        private const string IconClosed = "Mcp/mcpClosed";
        private const string IconClient = "Mcp/mcpClient";
        private const string IconNoClient = "Mcp/mcpNoClient";

        /// <summary>If the configured port is in use (e.g. a second VC instance), this many subsequent ports are tried.</summary>
        private const int PortFallbacks = 9;

        public static McpPlugin Instance { get; private set; }

        public McpSettings Settings { get; private set; }
        public HttpServer Server { get; private set; }
        public McpHandler Handler { get; private set; }

        private IMessageService messages;
        private Window fallbackWindow;

        // Ribbon items whose appearance follows the state
        private McpCommand stateItem;
        private McpCommand clientItem;
        private McpCommand startItem;
        private McpCommand stopItem;
        private McpCommand settingsItem;
        private McpCommand connectItem;
        private McpCommand logItem;
        private McpCommand infoItem;
        private DispatcherTimer ribbonTimer;
        private string shownState;
        private ILocalizationService localization;

        public void Initialize()
        {
            Instance = this;
            VcDispatcher.Dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            messages = IoC.Get<IMessageService>();
            Settings = McpSettings.Load();

            // Language change at runtime: the texts of the ribbon buttons and of the panel follow
            try
            {
                localization = IoC.Get<ILocalizationService>();
                if (localization != null) localization.LanguageChanged += OnLanguageChanged;
            }
            catch (Exception)
            {
                localization = null;
            }

            Handler = new McpHandler(() => Settings, VcTools.Create());
            Server = new HttpServer(Handler.Handle);

            try
            {
                RegisterRibbon();
            }
            catch (Exception ex)
            {
                messages.AddError(Loc.F("MsgRibbonFailed", ex.Message));
            }

            if (Settings.AutoStart) StartServer();

            // The ribbon shows state and client: keep it up to date periodically
            UpdateRibbon();
            ribbonTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            ribbonTimer.Tick += (s, e) => UpdateRibbon();
            ribbonTimer.Start();
        }

        public void Exit()
        {
            if (ribbonTimer != null) ribbonTimer.Stop();
            if (localization != null) localization.LanguageChanged -= OnLanguageChanged;
            if (Server != null) Server.Stop();
        }

        // ------------------------------------------------------------------ Language

        private void OnLanguageChanged(object sender, LanguageChangedEventArgs e)
        {
            Dispatcher d = VcDispatcher.Dispatcher;
            if (d != null && !d.CheckAccess())
            {
                d.BeginInvoke(new System.Action(ApplyLanguage));
                return;
            }
            ApplyLanguage();
        }

        /// <summary>
        /// Re-assigns all texts the plugin owns. Not possible: the captions of the ribbon tab and of the ribbon groups;
        /// Visual Components reads them once at registration (UXSiteSetup.UXSiteCaption, IRibbonTab.Header).
        /// </summary>
        private void ApplyLanguage()
        {
            try
            {
                Loc.Refresh();

                SetLook(startItem, Loc.T("Start"), null, Loc.T("Start"), Loc.T("CmdStartTip"));
                SetLook(stopItem, Loc.T("Stop"), null, Loc.T("Stop"), Loc.T("CmdStopTip"));
                SetLook(settingsItem, Loc.T("CmdSettings"), null, Loc.T("CmdSettings"), Loc.T("CmdSettingsTip"));
                SetLook(connectItem, Loc.T("CmdConnect"), null, Loc.T("CmdConnect"), Loc.T("CmdConnectTip"));
                SetLook(logItem, Loc.T("CmdLog"), null, Loc.T("CmdLog"), Loc.T("CmdLogTip"));
                SetLook(infoItem, Loc.T("CmdInfo"), null, Loc.T("CmdInfo"), Loc.T("CmdInfoTip"));

                // The status buttons: force UpdateRibbon to set them again although the state is unchanged
                shownState = null;
                UpdateRibbon();

                McpPanelViewModel model = FindPanel();
                if (model != null) model.RefreshTexts();
                if (fallbackWindow != null)
                {
                    fallbackWindow.Title = Loc.T("Title");
                    var view = fallbackWindow.Content as McpPanelView;
                    if (view != null) view.RefreshTexts();
                }
            }
            catch (Exception ex)
            {
                if (messages != null) messages.AddWarning("MCP: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ Ribbon

        private void RegisterRibbon()
        {
            IUXConfiguration ux = IoC.Get<IUXConfiguration>();
            ux.RegisterSite(new UXSiteSetup { UXSiteIdPath = TabSite, UXSiteCaption = Loc.T("RibbonTab"), UXSiteType = UXSiteType.Tab });
            RegisterGroup(ux, GroupStatus, "GroupStatus");
            RegisterGroup(ux, GroupServer, "GroupServer");
            RegisterGroup(ux, GroupWindow, "GroupWindow");

            // The last argument is the position in the group (UXSiteSetup.EntryIndex). Without it every entry has
            // index 0 and Visual Components inserts each new entry at the front, i.e. in reverse order.

            // Status: indicators with a colored icon; a click leads to the details
            stateItem = AddCommand(GroupStatus, "GroupStatus", "VcMcpState", Loc.T("StateClosed"), IconClosed,
                                   () => ShowPanel(McpPage.Settings), 0);
            clientItem = AddCommand(GroupStatus, "GroupStatus", "VcMcpClient", Loc.T("ClientNoneShort"), IconNoClient,
                                    () => ShowPanel(McpPage.Log), 1);

            startItem = AddCommand(GroupServer, "GroupServer", "VcMcpStart", Loc.T("Start"), "Mcp/mcpStart",
                                   () => { StartServer(); UpdateRibbon(); }, 0);
            startItem.ToolTipContent = Loc.T("CmdStartTip");
            startItem.CanRun = () => !Server.IsRunning;
            stopItem = AddCommand(GroupServer, "GroupServer", "VcMcpStop", Loc.T("Stop"), "Mcp/mcpStop",
                                  () => { StopServer(); UpdateRibbon(); }, 1);
            stopItem.ToolTipContent = Loc.T("CmdStopTip");
            stopItem.CanRun = () => Server.IsRunning;

            // Windows: one button per tab of the panel
            settingsItem = AddCommand(GroupWindow, "GroupWindow", "VcMcpSettings", Loc.T("CmdSettings"), "Mcp/mcpSettings",
                                      () => ShowPanel(McpPage.Settings), 0);
            settingsItem.ToolTipContent = Loc.T("CmdSettingsTip");
            connectItem = AddCommand(GroupWindow, "GroupWindow", "VcMcpConnect", Loc.T("CmdConnect"), "Mcp/mcpClaudeCode",
                                     () => ShowPanel(McpPage.Connect), 1);
            connectItem.ToolTipContent = Loc.T("CmdConnectTip");
            logItem = AddCommand(GroupWindow, "GroupWindow", "VcMcpLog", Loc.T("CmdLog"), "Mcp/mcpLog",
                                 () => ShowPanel(McpPage.Log), 2);
            logItem.ToolTipContent = Loc.T("CmdLogTip");
            infoItem = AddCommand(GroupWindow, "GroupWindow", "VcMcpInfo", Loc.T("CmdInfo"), "Mcp/mcpInfo",
                                  () => ShowPanel(McpPage.Info), 3);
            infoItem.ToolTipContent = Loc.T("CmdInfoTip");
        }

        private static void RegisterGroup(IUXConfiguration ux, string site, string captionKey)
        {
            ux.RegisterSite(new UXSiteSetup { UXSiteIdPath = site, UXSiteCaption = Loc.T(captionKey), UXSiteType = UXSiteType.RibbonGroup });
        }

        /// <summary>
        /// Creates a large ribbon button. The icon is the name of an SVG file under Icons\ of VC.
        /// <paramref name="index"/> is the position in the group: Visual Components inserts the entry at this index
        /// if it is smaller than the number of entries so far, otherwise appends it (UXConfiguration.RegisterSiteEntry).
        /// </summary>
        private static McpCommand AddCommand(string groupSite, string groupCaptionKey, string id, string caption, string icon,
                                             System.Action action, int index)
        {
            // getIconPathFromFile = true: icon from file; isColoredIcon = true: keep the file's colors (status colors)
            var item = new McpCommand(id, caption, icon, action)
            {
                Content = caption,
                ToolSize = ToolSizingMode.ImageAndTextLarge,
                ToolTipHeader = caption,
                ToolTipVisibility = Visibility.Visible
            };
            var site = new UXSiteSetup
            {
                UXSiteIdPath = groupSite,
                UXSiteCaption = Loc.T(groupCaptionKey),
                UXSiteType = UXSiteType.RibbonGroup,
                EntryId = id,
                EntryCaption = caption,
                EntryIndex = index
            };
            IoC.Get<ICommandRegistry>().RegisterActionItem(item, site);
            return item;
        }

        /// <summary>Updates the status indicators in the ribbon: interface open/closed and connected client.</summary>
        private void UpdateRibbon()
        {
            if (stateItem == null || clientItem == null) return;
            try
            {
                bool running = Server.IsRunning;
                McpClient client = running ? Handler.GetActiveClient() : null;

                // Only touch it on a change, not every second
                string state = running + "|" + (client == null ? "" : client.DisplayName + "|" + client.Version + "|" + client.LastSeen.Ticks);
                if (state == shownState) return;
                shownState = state;

                SetLook(stateItem, Loc.T(running ? "StateOpen" : "StateClosed"), running ? IconOpen : IconClosed,
                        Loc.T("StateHeader"),
                        running ? Loc.F("StateOpenTip", Settings.GetClientUrl()) : Loc.T("StateClosedTip"));

                if (client == null)
                    SetLook(clientItem, Loc.T("ClientNoneShort"), IconNoClient, Loc.T("ClientHeader"),
                            Loc.F("ClientNoneTip", (int)McpHandler.ClientIdleTimeout.TotalMinutes));
                else
                    SetLook(clientItem, client.DisplayName, IconClient, Loc.T("ClientHeader"),
                            Loc.F("ClientTip", client.DisplayName + (string.IsNullOrEmpty(client.Version) ? "" : " " + client.Version),
                                  client.LastSeen.ToString("HH:mm:ss")));

                startItem.EvaluateCanExecute();
                stopItem.EvaluateCanExecute();
            }
            catch (Exception)
            {
                // The display must never disturb Visual Components
            }
        }

        /// <summary>Sets caption, icon (null = unchanged) and tooltip of a ribbon button and notifies the ribbon.</summary>
        private static void SetLook(McpCommand item, string caption, string icon, string tipHeader, string tip)
        {
            if (item == null) return;
            item.ToolTipHeader = tipHeader;
            item.ToolTipContent = tip;
            if (item.Content != caption)
            {
                item.Content = caption;
                item.NotifyOfPropertyChange("Content");
            }
            if (icon != null && item.IconName != icon)
            {
                item.IconName = icon;
                // VC's setters do not raise the change notification themselves
                item.NotifyOfPropertyChange("IconName");
                item.NotifyOfPropertyChange("Icon");
                item.NotifyOfPropertyChange("ImageSource");
            }
            item.NotifyOfPropertyChange("ToolTipHeader");
            item.NotifyOfPropertyChange("ToolTipContent");
        }

        // ------------------------------------------------------------------ Panel

        /// <summary>Shows the "MCP Server" panel on the right-hand side, on the given tab.</summary>
        public void ShowPanel(McpPage page)
        {
            try
            {
                IDockAwareWindowManager manager = IoC.Get<IDockAwareWindowManager>();
                McpPanelViewModel model = FindPanel(manager);
                if (model != null)
                {
                    manager.SetScreenVisibility(model, true, true);
                    model.View.ShowPage(page);
                    return;
                }
            }
            catch (Exception ex)
            {
                messages.AddWarning("MCP: " + ex.Message);
            }
            ShowFallbackWindow(page);
        }

        /// <summary>The docked panel, or null if Visual Components has not created it.</summary>
        private static McpPanelViewModel FindPanel(IDockAwareWindowManager manager = null)
        {
            try
            {
                if (manager == null) manager = IoC.Get<IDockAwareWindowManager>();
                return manager.DockPanels.FirstOrDefault(p => p.PanelId == McpPanelViewModel.Id) as McpPanelViewModel;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Fallback if the docked panel is not available: the same content in a separate window.</summary>
        private void ShowFallbackWindow(McpPage page)
        {
            if (fallbackWindow == null || !fallbackWindow.IsLoaded)
            {
                fallbackWindow = new Window
                {
                    Title = Loc.T("Title"),
                    Content = new McpPanelView(),
                    Width = 360,
                    Height = 640,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                if (Application.Current != null && Application.Current.MainWindow != null)
                    fallbackWindow.Owner = Application.Current.MainWindow;
                fallbackWindow.Show();
            }
            fallbackWindow.Activate();
            ((McpPanelView)fallbackWindow.Content).ShowPage(page);
        }

        /// <summary>Hides the panel (or closes the fallback window) that shows the given view.</summary>
        public void HidePanel(McpPanelView view)
        {
            try
            {
                if (fallbackWindow != null && ReferenceEquals(fallbackWindow.Content, view))
                {
                    fallbackWindow.Close();
                    return;
                }
                IDockAwareWindowManager manager = IoC.Get<IDockAwareWindowManager>();
                IDockableScreen screen = manager.DockPanels.FirstOrDefault(p => p.PanelId == McpPanelViewModel.Id);
                if (screen != null) manager.SetScreenVisibility(screen, false);
            }
            catch (Exception ex)
            {
                messages.AddWarning("MCP: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ Server

        /// <summary>Starts the server with the current settings. Returns null on success, otherwise the error message.</summary>
        public string StartServer()
        {
            try
            {
                if (Settings.TokenActive && string.IsNullOrEmpty(Settings.Token))
                {
                    Settings.Token = McpSettings.NewToken();
                    Settings.Save();
                }

                int port = Settings.Port;
                while (true)
                {
                    try
                    {
                        Server.Start(Settings.BindAddress, port);
                        break;
                    }
                    catch (SocketException ex)
                    {
                        if (ex.SocketErrorCode != SocketError.AddressAlreadyInUse || port >= Settings.Port + PortFallbacks || port >= 65535) throw;
                        port++;
                    }
                }
                Settings.ActivePort = port;

                string info = Loc.F("MsgStarted", Settings.GetClientUrl()) +
                              Loc.T(Settings.TokenActive ? "MsgWithToken" : "MsgNoToken") +
                              (Settings.ReadOnly ? Loc.T("MsgReadOnly") : "");
                if (port != Settings.Port)
                    messages.AddWarning(info + Loc.F("MsgPortBusy", Settings.Port, port));
                else
                    messages.AddInfo(info);
                return null;
            }
            catch (Exception ex)
            {
                Settings.ActivePort = 0;
                string text = Loc.F("MsgStartFailed", Settings.BindAddress, Settings.Port, ex.Message);
                messages.AddError(text);
                return text;
            }
        }

        public void StopServer()
        {
            if (Server.IsRunning)
            {
                Server.Stop();
                Settings.ActivePort = 0;
                Handler.ClearClients();
                messages.AddInfo(Loc.T("MsgStopped"));
            }
        }

        /// <summary>Applies new settings, saves them and restarts the server if required.</summary>
        public string ApplySettings(McpSettings newSettings, bool run)
        {
            if (Server.IsRunning) Server.Stop();
            newSettings.ActivePort = 0;
            Settings = newSettings;
            Settings.Save();
            return run ? StartServer() : null;
        }

        /// <summary>Cancels a running tool call (wait loops and Python scripts).</summary>
        public bool CancelRunningCall()
        {
            VcDispatcher.CancelRequested = true;
            return PythonRunner.Interrupt();
        }
    }

    /// <summary>
    /// Declares the "MCP" ribbon tab. Visual Components only shows a tab that is exported as IRibbonTab;
    /// registering the site alone (see McpPlugin.RegisterRibbon) is not enough.
    /// </summary>
    [Export(typeof(IRibbonTab))]
    [PartCreationPolicy(CreationPolicy.Shared)]
    public class McpRibbonTab : IRibbonTab
    {
        public const string TabId = "VcTabMcp";

        public string Name { get { return "Mcp"; } }
        public string Header { get { return Loc.T("RibbonTab"); } }
        public string Id { get { return TabId; } }
        public string ContextualTabGroupKey { get { return ""; } }
    }

    /// <summary>Ribbon button of the plugin: large button with an icon from an SVG file.</summary>
    public class McpCommand : ActionItem
    {
        public McpCommand(string id, string caption, string icon, System.Action action)
            : base(id, caption, icon, action, "BigButtonTool", true, true)
        {
        }

        /// <summary>Determines whether the button is enabled. Call EvaluateCanExecute() after a change.</summary>
        public Func<bool> CanRun
        {
            set { canExecuteAction = value; }
        }
    }
}