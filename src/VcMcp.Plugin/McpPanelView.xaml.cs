// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VcMcp
{
    /// <summary>Tabs of the "MCP Server" panel (the ribbon group "Windows" has one button per tab).</summary>
    public enum McpPage
    {
        Settings,
        Connect,
        Log,
        Info
    }

    /// <summary>
    /// Content of the "MCP Server" panel: state, settings, connection details and log.
    /// </summary>
    public partial class McpPanelView : UserControl
    {
        private McpPlugin plugin;
        private readonly DispatcherTimer timer;
        private bool loading;

        public McpPanelView()
        {
            InitializeComponent();
            FillInfo();

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (s, e) => UpdateStatus();

            // The panel can be created before the plugin is initialized: attach only when it is shown.
            Loaded += (s, e) =>
            {
                Attach();
                if (plugin != null) timer.Start();
            };
            Unloaded += (s, e) => timer.Stop();
        }

        private void Attach()
        {
            if (plugin != null || McpPlugin.Instance == null) return;
            plugin = McpPlugin.Instance;

            cbAddress.Items.Add("127.0.0.1");
            cbAddress.Items.Add("0.0.0.0");
            foreach (string ip in LocalAddresses()) cbAddress.Items.Add(ip);

            foreach (string g in ToolGroups.Switchable)
            {
                var cb = new CheckBox
                {
                    Content = Loc.T("Group_" + g),
                    Tag = g,
                    Margin = new Thickness(0, 2, 0, 2),
                    ToolTip = Loc.T("Group_" + g + "_Tip")
                };
                cb.SetResourceReference(StyleProperty, "VCCheckBoxStyle");
                spToolGroups.Children.Add(cb);
                groupBoxes[g] = cb;
            }

            LoadFrom(plugin.Settings);

            cbAddress.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((s, e) => Changed()));
            tbPort.TextChanged += (s, e) => Changed();
            tbPath.TextChanged += (s, e) => Changed();
            tbToken.TextChanged += (s, e) => Changed();
            cbToken.Checked += (s, e) => Changed();
            cbToken.Unchecked += (s, e) => Changed();

            UpdateStatus();
            UpdatePreview();
        }

        /// <summary>Switches to the given tab.</summary>
        public void ShowPage(McpPage page)
        {
            switch (page)
            {
                case McpPage.Connect: tabConnect.IsChecked = true; break;
                case McpPage.Log: tabLog.IsChecked = true; break;
                case McpPage.Info: tabInfo.IsChecked = true; break;
                default: tabSettings.IsChecked = true; break;
            }
        }

        /// <summary>
        /// After a language change: texts from XAML follow by themselves (binding), the texts set in code are set again here.
        /// </summary>
        public void RefreshTexts()
        {
            FillInfo();
            if (plugin == null) return;
            lastLogCount = -1;
            UpdatePreview();
            UpdateStatus();
        }

        /// <summary>Header and Info tab: product, company, version, contact and licence from <see cref="Branding"/>.</summary>
        private void FillInfo()
        {
            ImageSource logo = Branding.Logo, mark = Branding.LogoHeader;
            // with the word mark: "MCP by [inasoft]", otherwise the product name as text
            headerLogo.Source = mark;
            headerLogo.Visibility = mark != null ? Visibility.Visible : Visibility.Collapsed;
            headerTitle.Text = mark != null ? "MCP by" : Branding.Product;
            infoLogo.Source = logo;
            infoLogo.Visibility = logo != null ? Visibility.Visible : Visibility.Collapsed;
            // without a logo: the company name as a text mark
            infoWordmark.Text = "inasoft";
            infoWordmark.Visibility = logo == null ? Visibility.Visible : Visibility.Collapsed;
            infoProduct.Text = Branding.Product;
            infoVersion.Text = Loc.F("InfoVersion", Branding.Version);

            SetLink(infoWebsite, Branding.Website, Branding.Website.Replace("https://", "").Replace("http://", ""));
            SetLink(infoEmail, string.IsNullOrEmpty(Branding.ContactEmail) ? "" : "mailto:" + Branding.ContactEmail, Branding.ContactEmail);

            infoCopyright.Text = Loc.F("InfoCopyright", Branding.CopyrightYear, Branding.Company) +
                                 (string.IsNullOrEmpty(Branding.License) ? ". " + Loc.T("InfoAllRights") : "");
            infoLicense.Text = string.IsNullOrEmpty(Branding.License) ? "" : Loc.F("InfoLicense", Branding.License);
            infoLicense.Visibility = string.IsNullOrEmpty(Branding.License) ? Visibility.Collapsed : Visibility.Visible;
            SetLink(infoSource, Branding.SourceUrl, Loc.T("InfoSource"));
            infoNotAffiliated.Text = Loc.F("InfoNotAffiliated", Branding.Product);
        }

        /// <summary>Shows a clickable link in a TextBlock; an empty URL hides it.</summary>
        private void SetLink(TextBlock target, string url, string text)
        {
            target.Inlines.Clear();
            if (string.IsNullOrEmpty(url))
            {
                target.Visibility = Visibility.Collapsed;
                return;
            }
            var link = new Hyperlink(new Run(text)) { NavigateUri = new Uri(url) };
            link.SetResourceReference(TextElement.ForegroundProperty, "McpAccentBrush");
            link.RequestNavigate += (s, e) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception) { }
                e.Handled = true;
            };
            target.Inlines.Add(link);
            target.Visibility = Visibility.Visible;
        }

        private void Header_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            tabInfo.IsChecked = true;
        }

        private static string[] LocalAddresses()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString())
                    .Distinct()
                    .ToArray();
            }
            catch (Exception)
            {
                return new string[0];
            }
        }

        private void LoadFrom(McpSettings s)
        {
            loading = true;
            cbAddress.Text = s.BindAddress;
            tbPort.Text = s.Port.ToString();
            tbPath.Text = s.NormalizedPath;
            cbAutoStart.IsChecked = s.AutoStart;
            cbToken.IsChecked = s.RequireToken;
            cbReadOnly.IsChecked = s.ReadOnly;
            tbToken.Text = s.Token;
            foreach (var kv in groupBoxes)
                kv.Value.IsChecked = s.DisabledToolGroups == null || !s.DisabledToolGroups.Contains(kv.Key);
            loading = false;
        }

        /// <summary>Reads the input. Returns null and sets the error message if it is invalid.</summary>
        private McpSettings ReadInput(bool showError)
        {
            McpSettings s = plugin.Settings.Clone();
            s.ActivePort = 0;
            string address = (cbAddress.Text ?? "").Trim();
            IPAddress ip;
            int port;
            string error = null;
            if (address != "localhost" && !IPAddress.TryParse(address, out ip)) error = Loc.T("ErrorIp");
            else if (!int.TryParse(tbPort.Text.Trim(), out port) || port < 1 || port > 65535) error = Loc.T("ErrorPort");
            else
            {
                s.BindAddress = address == "localhost" ? "127.0.0.1" : address;
                s.Port = port;
                s.Path = tbPath.Text.Trim();
                s.AutoStart = cbAutoStart.IsChecked == true;
                s.RequireToken = cbToken.IsChecked == true;
                s.ReadOnly = cbReadOnly.IsChecked == true;
                s.Token = tbToken.Text.Trim();
                if (s.TokenActive && s.Token.Length == 0) s.Token = McpSettings.NewToken();
                s.DisabledToolGroups = groupBoxes.Where(kv => kv.Value.IsChecked != true).Select(kv => kv.Key).ToList();
            }
            if (error != null)
            {
                if (showError) errorText.Text = error;
                return null;
            }
            return s;
        }

        private void Changed()
        {
            if (loading) return;
            errorText.Text = "";
            UpdatePreview();
        }

        private void UpdatePreview()
        {
            McpSettings s = ReadInput(false);
            if (s == null)
            {
                tbUrl.Text = "";
                return;
            }
            // If the server runs with these settings on a fallback port (second instance), show the port actually in use
            McpSettings current = plugin.Settings;
            if (plugin.Server.IsRunning && current.ActivePort > 0 && s.Port == current.Port && s.BindAddress == current.BindAddress)
                s.ActivePort = current.ActivePort;

            tbUrl.Text = s.GetClientUrl();

            if (!s.IsLoopbackOnly) tokenHint.Text = Loc.T("HintNetwork");
            else if (!s.RequireToken) tokenHint.Text = Loc.T("HintNoToken");
            else tokenHint.Text = "";

            tbClaudeCode.Text = ClaudeCodeCommand(s);
            tbClaudeDesktop.Text = ClaudeDesktopConfig(s);
        }

        /// <summary>Command that connects Claude Code to the server.</summary>
        public static string ClaudeCodeCommand(McpSettings s)
        {
            string header = s.TokenActive ? " --header \"Authorization: Bearer " + s.Token + "\"" : "";
            return "claude mcp add --transport http visual-components " + s.GetClientUrl() + header;
        }

        /// <summary>Entry for claude_desktop_config.json.</summary>
        public static string ClaudeDesktopConfig(McpSettings s)
        {
            string bridge = Path.Combine(Path.GetDirectoryName(typeof(McpPanelView).Assembly.Location) ?? "", "VcMcpBridge.exe");
            var args = new JArray { s.GetClientUrl() };
            if (s.TokenActive) args.Add(s.Token);
            var config = new JObject
            {
                ["mcpServers"] = new JObject
                {
                    ["visual-components"] = new JObject { ["command"] = bridge, ["args"] = args }
                }
            };
            return config.ToString(Formatting.Indented);
        }

        private void UpdateStatus()
        {
            if (plugin == null) return;
            bool running = plugin.Server.IsRunning;
            // Color via the resource key, so that it follows VC's theme
            statusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, running ? "McpOkBrush" : "McpOffBrush");
            statusText.Text = Loc.T(running ? "StatusRunning" : "StatusStopped");

            string detail;
            if (!running) detail = plugin.Server.LastError;
            else
            {
                detail = plugin.Settings.GetClientUrl();
                McpClient client = plugin.Handler.GetActiveClient();
                detail += "\n" + (client == null
                    ? Loc.T("ClientNone")
                    : Loc.F("ClientDetail", client.DisplayName + (string.IsNullOrEmpty(client.Version) ? "" : " " + client.Version),
                            client.LastSeen.ToString("HH:mm:ss")));
            }
            statusDetail.Text = detail ?? "";
            statusDetail.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;
            btnStartStop.Content = Loc.T(running ? "Stop" : "Start");
            UpdateLog();
        }

        private int lastLogCount = -1;
        private DateTime lastLogTime;

        private void UpdateLog()
        {
            var entries = plugin.Handler.GetLog();
            DateTime newest = entries.Count > 0 ? entries[0].Time : DateTime.MinValue;
            if (entries.Count == lastLogCount && newest == lastLogTime) return;
            lastLogCount = entries.Count;
            lastLogTime = newest;
            // Bind the entries themselves (displayed via ToString), so that the template can color errors via IsError
            lbLog.ItemsSource = entries;
            logHint.Text = Loc.F("LogCount", entries.Count);
        }

        private void ClearLog_Click(object sender, RoutedEventArgs e)
        {
            plugin.Handler.ClearLog();
            UpdateLog();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            plugin.CancelRunningCall();
        }

        private void StartStop_Click(object sender, RoutedEventArgs e)
        {
            errorText.Text = "";
            if (plugin.Server.IsRunning)
            {
                plugin.StopServer();
            }
            else
            {
                McpSettings s = ReadInput(true);
                if (s == null)
                {
                    tabSettings.IsChecked = true;
                    return;
                }
                string error = plugin.ApplySettings(s, true);
                if (error != null) errorText.Text = error;
                LoadFrom(plugin.Settings);
                UpdatePreview();
            }
            UpdateStatus();
        }

        /// <summary>
        /// Saves the settings and closes the panel (from every tab). Invalid input or a failed server start:
        /// switch to the Settings tab, show the error and keep the panel open.
        /// </summary>
        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            errorText.Text = "";
            McpSettings s = ReadInput(true);
            if (s == null)
            {
                tabSettings.IsChecked = true;
                return;
            }
            // Nothing changed (e.g. Apply on the Log tab): do not restart the server, just close
            string error = SameSettings(s, plugin.Settings) ? null : plugin.ApplySettings(s, plugin.Server.IsRunning);
            LoadFrom(plugin.Settings);
            UpdatePreview();
            UpdateStatus();
            if (error != null)
            {
                errorText.Text = error;
                tabSettings.IsChecked = true;
                return;
            }
            // Like the panels of Visual Components (e.g. "Edit Connection"): Apply closes the panel, the ribbon reopens it
            plugin.HidePanel(this);
        }

        private static bool SameSettings(McpSettings a, McpSettings b)
        {
            return a.BindAddress == b.BindAddress && a.Port == b.Port && a.NormalizedPath == b.NormalizedPath &&
                   a.AutoStart == b.AutoStart && a.RequireToken == b.RequireToken && a.ReadOnly == b.ReadOnly &&
                   (a.Token ?? "") == (b.Token ?? "") &&
                   string.Join(",", (a.DisabledToolGroups ?? new List<string>()).OrderBy(x => x)) ==
                   string.Join(",", (b.DisabledToolGroups ?? new List<string>()).OrderBy(x => x));
        }

        /// <summary>Check boxes of the switchable tool groups (Settings tab), by group id.</summary>
        private readonly Dictionary<string, CheckBox> groupBoxes = new Dictionary<string, CheckBox>();

        /// <summary>Discards the unsaved input and closes the panel (from every tab).</summary>
        private void Cancel_Settings_Click(object sender, RoutedEventArgs e)
        {
            errorText.Text = "";
            LoadFrom(plugin.Settings);
            UpdatePreview();
            plugin.HidePanel(this);
        }

        private void NewToken_Click(object sender, RoutedEventArgs e)
        {
            tbToken.Text = McpSettings.NewToken();
        }

        public static void Copy(string text)
        {
            try { Clipboard.SetText(text ?? ""); } catch (Exception) { }
        }

        private void CopyUrl_Click(object sender, RoutedEventArgs e) { Copy(tbUrl.Text); }
        private void CopyToken_Click(object sender, RoutedEventArgs e) { Copy(tbToken.Text); }
        private void CopyCode_Click(object sender, RoutedEventArgs e) { Copy(tbClaudeCode.Text); }
        private void CopyDesktop_Click(object sender, RoutedEventArgs e) { Copy(tbClaudeDesktop.Text); }
    }
}
