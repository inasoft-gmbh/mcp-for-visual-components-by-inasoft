// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Markup;
using Caliburn.Micro;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// User-interface texts in English and German. The language follows the one set in Visual Components:
    /// German if the user interface is German, otherwise English.
    /// New language: add a column to <see cref="Texts"/> and map it in <see cref="Detect"/>.
    /// </summary>
    public static class Loc
    {
        private const int En = 0;
        private const int De = 1;

        private static int language = -1;

        /// <summary>Language code ("en" or "de"). Setting it overrides the detection (for tests and preview).</summary>
        public static string Language
        {
            get { return Index == De ? "de" : "en"; }
            set
            {
                language = string.Equals(value, "de", StringComparison.OrdinalIgnoreCase) ? De : En;
                LocSource.Instance.NotifyChanged();
            }
        }

        private static int Index
        {
            get
            {
                if (language < 0) language = Detect();
                return language;
            }
        }

        /// <summary>
        /// Re-reads the language from Visual Components (after a language change). Texts set in XAML with
        /// <c>{l:Loc Key}</c> update themselves; texts set in code must be assigned again by the caller.
        /// </summary>
        public static void Refresh()
        {
            language = Detect();
            LocSource.Instance.NotifyChanged();
        }

        private static int Detect()
        {
            try
            {
                ILocalizationService service = IoC.Get<ILocalizationService>();
                if (service != null)
                {
                    if (service.CurrentCultureInfo != null && service.CurrentCultureInfo.TwoLetterISOLanguageName == "de") return De;
                    string name = (service.CurrentLanguage ?? "").ToLowerInvariant();
                    if (name == "de" || name.StartsWith("de-") || name.StartsWith("de_") ||
                        name.Contains("german") || name.Contains("deutsch")) return De;
                }
            }
            catch (Exception)
            {
                // Outside Visual Components (preview, tests) the service does not exist: English.
            }
            return En;
        }

        /// <summary>Text for the key in the current language. Unknown keys are returned unchanged.</summary>
        public static string T(string key)
        {
            string[] t;
            if (key == null || !Texts.TryGetValue(key, out t)) return key ?? "";
            return t[Index] ?? t[En];
        }

        /// <summary>Like <see cref="T"/>, with placeholders {0}, {1} ...</summary>
        public static string F(string key, params object[] args)
        {
            return string.Format(T(key), args);
        }

        // Info tab: company and licence texts, English in every language
        private const string InfoServiceText =
            "We program PLCs and robots and use Visual Components as a digital twin for virtual commissioning: " +
            "PLC and robot software is developed and tested against the simulation before it runs on the real machine.";
        private const string InfoMentionText =
            "Showing it in a video, post or talk? We would be glad if you mention \"MCP by Inasoft\" with a link to " +
            "www.inasoft.ch. Thank you!";
        private const string InfoNoWarrantyText =
            "This software is provided without any warranty. Check results produced by Claude before you rely on them.";
        private const string InfoNotAffiliatedText =
            "{0} is not a product of Visual Components and is not affiliated with or endorsed by Visual Components. " +
            "Visual Components is a trademark of its owner.";
        private const string InfoThirdPartyText =
            "Uses Newtonsoft.Json and Caliburn.Micro (MIT licence) from the Visual Components installation.";

        // Key -> { English, German }
        private static readonly Dictionary<string, string[]> Texts = new Dictionary<string, string[]>
        {
            // General
            { "Title", new[] { "MCP Server", "MCP Server" } },
            { "Copy", new[] { "Copy", "Kopieren" } },
            { "Apply", new[] { "Apply", "Übernehmen" } },
            { "Cancel", new[] { "Cancel", "Abbrechen" } },
            { "Start", new[] { "Start", "Starten" } },
            { "Stop", new[] { "Stop", "Stoppen" } },

            // Panel: header
            { "Intro", new[] { "Connects Claude to this instance of Visual Components.", "Verbindet Claude mit dieser Instanz von Visual Components." } },
            { "StatusRunning", new[] { "Server running", "Server läuft" } },
            { "StatusStopped", new[] { "Server stopped", "Server gestoppt" } },
            { "ClientNone", new[] { "No client connected", "Kein Client verbunden" } },
            { "ClientDetail", new[] { "{0} · last call {1}", "{0} · letzter Aufruf {1}" } },
            { "TabSettings", new[] { "Settings", "Einstellungen" } },
            { "TabConnect", new[] { "Connect", "Verbinden" } },
            { "TabLog", new[] { "Log", "Protokoll" } },
            { "TabInfo", new[] { "Info", "Info" } },
            { "HeaderTip", new[] { "Shows product and company information.", "Zeigt Informationen zu Produkt und Firma." } },

            // Panel: info (company and licence texts: English in both languages)
            { "InfoVersion", new[] { "Version {0}", "Version {0}" } },
            { "InfoService", new[] { InfoServiceText, InfoServiceText } },
            { "InfoSectionContact", new[] { "Contact", "Contact" } },
            { "InfoMention", new[] { InfoMentionText, InfoMentionText } },
            { "InfoSectionLicense", new[] { "Copyright and licence", "Copyright and licence" } },
            { "InfoCopyright", new[] { "© {0} {1}", "© {0} {1}" } },
            { "InfoAllRights", new[] { "All rights reserved.", "All rights reserved." } },
            { "InfoLicense", new[] { "Licence: {0}", "Licence: {0}" } },
            { "InfoSource", new[] { "Source code", "Source code" } },
            { "InfoNoWarranty", new[] { InfoNoWarrantyText, InfoNoWarrantyText } },
            { "InfoSectionNotice", new[] { "Notice", "Notice" } },
            { "InfoNotAffiliated", new[] { InfoNotAffiliatedText, InfoNotAffiliatedText } },
            { "InfoThirdParty", new[] { InfoThirdPartyText, InfoThirdPartyText } },

            // Panel: settings
            { "SectionNetwork", new[] { "Network", "Erreichbarkeit" } },
            { "IpAddress", new[] { "IP address", "IP-Adresse" } },
            { "IpAddressTip", new[] { "127.0.0.1 = this computer only. 0.0.0.0 = all network interfaces.", "127.0.0.1 = nur dieser Rechner. 0.0.0.0 = alle Netzwerkschnittstellen." } },
            { "Port", new[] { "Port", "Port" } },
            { "Path", new[] { "Path", "Pfad" } },
            { "AutoStart", new[] { "Start automatically", "Automatisch starten" } },
            { "AutoStartTip", new[] { "Start the server automatically when Visual Components starts.", "Server beim Start von Visual Components automatisch starten." } },
            { "ClientUrl", new[] { "Address for Claude", "Adresse für Claude" } },
            { "SectionAccess", new[] { "Access", "Zugriffsschutz" } },
            { "SectionToolGroups", new[] { "Tool groups", "Werkzeuggruppen" } },
            { "ToolGroupsHint", new[] { "Switched-off groups are not offered to Claude. Fewer tools save context in every conversation. Layout, components, simulation, camera and Python are always on.",
                                        "Ausgeschaltete Gruppen werden Claude nicht angeboten. Weniger Werkzeuge sparen in jedem Gespräch Kontext. Layout, Komponenten, Simulation, Kamera und Python sind immer an." } },
            { "Group_robots", new[] { "Robots (programs, via paths, collision check, cycle time)", "Roboter (Programme, Via-Pfade, Kollisionsprüfung, Taktzeit)" } },
            { "Group_robots_Tip", new[] { "vc_robot_*, vc_via_solver, vc_path_check, vc_cycle_time, vc_collision_detector, vc_motion_program", "vc_robot_*, vc_via_solver, vc_path_check, vc_cycle_time, vc_collision_detector, vc_motion_program" } },
            { "Group_process", new[] { "Process Modeling (products, processes, transport, navigation)", "Process Modeling (Produkte, Prozesse, Transport, Navigation)" } },
            { "Group_process_Tip", new[] { "vc_process_*, vc_product_*, vc_create_product_type, vc_transport_link, vc_navigation", "vc_process_*, vc_product_*, vc_create_product_type, vc_transport_link, vc_navigation" } },
            { "Group_modeling", new[] { "Modeling (scripts, geometry, physics, materials, CAD import)", "Modellierung (Skripte, Geometrie, Physik, Materialien, CAD-Import)" } },
            { "Group_modeling_Tip", new[] { "vc_component_script, vc_primitives, vc_geometry, vc_physics, vc_materials, vc_import_cad, vc_save_component, vc_sublayout", "vc_component_script, vc_primitives, vc_geometry, vc_physics, vc_materials, vc_import_cad, vc_save_component, vc_sublayout" } },
            { "Group_documentation", new[] { "Documentation (drawings, BOM, annotations, views, layers)", "Dokumentation (Zeichnungen, Stückliste, Anmerkungen, Ansichten, Ebenen)" } },
            { "Group_documentation_Tip", new[] { "vc_drawing, vc_bom, vc_annotations, vc_views, vc_layers", "vc_drawing, vc_bom, vc_annotations, vc_views, vc_layers" } },
            { "Group_analysis", new[] { "Analysis (parameter studies, statistics dashboard)", "Analyse (Parameterstudien, Statistik-Dashboard)" } },
            { "Group_analysis_Tip", new[] { "vc_parameter_study, vc_statistics_dashboard", "vc_parameter_study, vc_statistics_dashboard" } },
            { "Group_connectivity", new[] { "Connectivity (OPC UA and other servers)", "Connectivity (OPC UA und andere Server)" } },
            { "Group_connectivity_Tip", new[] { "vc_connectivity", "vc_connectivity" } },
            { "ReadOnly", new[] { "Read-only mode", "Nur-Lese-Modus" } },
            { "ReadOnlyTip", new[] { "Claude may read, but not change anything in Visual Components.", "Claude darf lesen, aber nichts in Visual Components ändern." } },
            { "RequireToken", new[] { "Require token", "Token verlangen" } },
            { "Token", new[] { "Token", "Token" } },
            { "NewToken", new[] { "Generate", "Neu erzeugen" } },
            { "HintNetwork", new[] { "The server is reachable on the network, so the token is mandatory. Windows asks for firewall access on first start.", "Der Server ist im Netzwerk erreichbar: das Token ist dann Pflicht. Windows fragt beim ersten Start nach der Firewall-Freigabe." } },
            { "HintNoToken", new[] { "Without a token, any program on this computer can control Visual Components.", "Ohne Token kann jedes Programm auf diesem Rechner Visual Components steuern." } },
            { "ErrorIp", new[] { "The IP address is invalid.", "Die IP-Adresse ist ungültig." } },
            { "ErrorPort", new[] { "The port must be between 1 and 65535.", "Der Port muss zwischen 1 und 65535 liegen." } },

            // Panel: connect
            { "ClaudeCodeHint", new[] { "Run this command once in a terminal:", "Diesen Befehl einmal im Terminal ausführen:" } },
            { "ClaudeDesktopHint", new[] { "Add to claude_desktop_config.json (Settings > Developer > Edit Config):", "In claude_desktop_config.json eintragen (Einstellungen > Entwickler > Konfiguration bearbeiten):" } },

            // Panel: log
            { "LogCount", new[] { "{0} calls (newest first)", "{0} Aufrufe (neueste zuerst)" } },
            { "LogClear", new[] { "Clear", "Leeren" } },
            { "LogCancel", new[] { "Cancel call", "Aufruf abbrechen" } },
            { "LogCancelTip", new[] { "Cancels a waiting simulation run or a running Python script.", "Bricht einen wartenden Simulationslauf oder ein laufendes Python-Skript ab." } },
            { "LogError", new[] { "ERROR", "FEHLER" } },

            // Ribbon
            { "RibbonTab", new[] { Branding.Product, Branding.Product } },
            { "GroupStatus", new[] { "Status", "Status" } },
            { "StateOpen", new[] { "Open", "Offen" } },
            { "StateClosed", new[] { "Closed", "Geschlossen" } },
            { "StateHeader", new[] { "MCP interface", "MCP-Schnittstelle" } },
            { "StateOpenTip", new[] { "The MCP interface is open: {0}\nClick to show the settings.", "Die MCP-Schnittstelle ist offen: {0}\nKlicken zeigt die Einstellungen." } },
            { "StateClosedTip", new[] { "The MCP interface is closed. Claude cannot reach Visual Components.\nClick to show the settings.", "Die MCP-Schnittstelle ist geschlossen. Claude erreicht Visual Components nicht.\nKlicken zeigt die Einstellungen." } },
            { "ClientNoneShort", new[] { "No client", "Kein Client" } },
            { "ClientHeader", new[] { "Connected client", "Verbundener Client" } },
            { "ClientTip", new[] { "{0}, last call at {1}.\nClick to show the log.", "{0}, letzter Aufruf um {1}.\nKlicken zeigt das Protokoll." } },
            { "ClientNoneTip", new[] { "No client has called the server in the last {0} minutes.\nClick to show the log.", "In den letzten {0} Minuten hat kein Client den Server aufgerufen.\nKlicken zeigt das Protokoll." } },
            { "GroupServer", new[] { "Server", "Server" } },
            { "GroupWindow", new[] { "Windows", "Fenster" } },
            { "CmdStartTip", new[] { "Starts the MCP server with the current settings.", "Startet den MCP-Server mit den aktuellen Einstellungen." } },
            { "CmdStopTip", new[] { "Stops the MCP server. Claude can no longer reach Visual Components.", "Stoppt den MCP-Server. Claude erreicht Visual Components dann nicht mehr." } },
            { "CmdSettings", new[] { "Settings", "Einstellungen" } },
            { "CmdSettingsTip", new[] { "Shows the MCP server panel: address, port, token and read-only mode.", "Zeigt das Panel des MCP-Servers: Adresse, Port, Token und Nur-Lese-Modus." } },
            { "CmdConnect", new[] { "Connect", "Verbinden" } },
            { "CmdConnectTip", new[] { "Shows how to connect Claude Code or Claude Desktop to this server.", "Zeigt, wie Claude Code oder Claude Desktop mit diesem Server verbunden wird." } },
            { "CmdLog", new[] { "Log", "Protokoll" } },
            { "CmdLogTip", new[] { "Shows the most recent calls made by Claude.", "Zeigt die letzten Aufrufe von Claude." } },
            { "CmdInfo", new[] { "Info", "Info" } },
            { "CmdInfoTip", new[] { "Version, licence and contact.", "Version, Lizenz und Kontakt." } },

            // Messages in the Output panel
            { "MsgRibbonFailed", new[] { "MCP: The ribbon could not be set up: {0}", "MCP: Das Ribbon konnte nicht eingerichtet werden: {0}" } },
            { "MsgStarted", new[] { "MCP server started: {0}", "MCP-Server gestartet: {0}" } },
            { "MsgWithToken", new[] { " (with token)", " (mit Token)" } },
            { "MsgNoToken", new[] { " (no token, local only)", " (ohne Token, nur lokal)" } },
            { "MsgReadOnly", new[] { " [read-only mode]", " [Nur-Lese-Modus]" } },
            { "MsgPortBusy", new[] { " - port {0} was in use (is another instance of Visual Components running?). Clients must use port {1} for this instance.", " - Port {0} war belegt (läuft eine weitere VC-Instanz?). Clients müssen für diese Instanz Port {1} verwenden." } },
            { "MsgStartFailed", new[] { "MCP server could not be started ({0}:{1}): {2}", "MCP-Server konnte nicht gestartet werden ({0}:{1}): {2}" } },
            { "MsgStopped", new[] { "MCP server stopped.", "MCP-Server gestoppt." } },
        };
    }

    /// <summary>
    /// Binding source for <see cref="LocExtension"/>: the indexer returns the text of a key; after a language change
    /// <see cref="NotifyChanged"/> makes all bindings read their text again.
    /// </summary>
    public sealed class LocSource : INotifyPropertyChanged
    {
        public static readonly LocSource Instance = new LocSource();

        private LocSource() { }

        public string this[string key]
        {
            get { return Loc.T(key); }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public void NotifyChanged()
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            // "Item[]" = all indexer values changed
            if (handler != null) handler(this, new PropertyChangedEventArgs(Binding.IndexerName));
        }
    }

    /// <summary>
    /// For XAML: <c>Text="{l:Loc Key}"</c> sets the text in the current language and follows a language change
    /// (one-way binding to <see cref="LocSource"/>).
    /// </summary>
    [MarkupExtensionReturnType(typeof(object))]
    public class LocExtension : MarkupExtension
    {
        public LocExtension() { }

        public LocExtension(string key)
        {
            Key = key;
        }

        [ConstructorArgument("key")]
        public string Key { get; set; }

        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            var binding = new Binding("[" + Key + "]") { Source = LocSource.Instance, Mode = BindingMode.OneWay };
            return binding.ProvideValue(serviceProvider);
        }
    }
}
