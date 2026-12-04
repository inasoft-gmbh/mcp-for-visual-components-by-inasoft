// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.IO;
using System.Security.Cryptography;
using Newtonsoft.Json;

namespace VcMcp
{
    /// <summary>
    /// Settings of the MCP server. Stored in %APPDATA%\VcMcp\settings.json.
    /// </summary>
    public class McpSettings
    {
        /// <summary>IP address the server listens on. "127.0.0.1" = this computer only, "0.0.0.0" = all interfaces.</summary>
        public string BindAddress { get; set; } = "127.0.0.1";

        public int Port { get; set; } = 8765;

        /// <summary>URL path of the MCP endpoint.</summary>
        public string Path { get; set; } = "/mcp";

        /// <summary>Start the server automatically when Visual Components starts.</summary>
        public bool AutoStart { get; set; } = true;

        /// <summary>Require a bearer token. With network access (not 127.0.0.1) it is always required.</summary>
        public bool RequireToken { get; set; } = false;

        public string Token { get; set; } = "";

        /// <summary>Allow only read-only tools; anything that modifies Visual Components is rejected.</summary>
        public bool ReadOnly { get; set; } = false;

        /// <summary>Port the server is actually running on (differs if the configured port was in use).</summary>
        [JsonIgnore]
        public int ActivePort { get; set; }

        /// <summary>Maximum run time of a single tool call in seconds.</summary>
        public int CallTimeoutSeconds { get; set; } = 120;

        /// <summary>Tool groups that are switched off (see ToolGroups): their tools are not offered to the client.</summary>
        public System.Collections.Generic.List<string> DisabledToolGroups { get; set; } = new System.Collections.Generic.List<string>();

        [JsonIgnore]
        public bool IsLoopbackOnly
        {
            get { return BindAddress == "127.0.0.1" || BindAddress == "localhost" || BindAddress == "::1"; }
        }

        /// <summary>The token is active if it is required or the server is reachable on the network.</summary>
        [JsonIgnore]
        public bool TokenActive
        {
            get { return RequireToken || !IsLoopbackOnly; }
        }

        [JsonIgnore]
        public string NormalizedPath
        {
            get
            {
                string p = string.IsNullOrWhiteSpace(Path) ? "/mcp" : Path.Trim();
                if (!p.StartsWith("/")) p = "/" + p;
                return p.TrimEnd('/').Length == 0 ? "/" : p.TrimEnd('/');
            }
        }

        /// <summary>URL a client connects to.</summary>
        public string GetClientUrl()
        {
            string host = BindAddress;
            if (host == "0.0.0.0" || host == "::" || string.IsNullOrWhiteSpace(host)) host = Environment.MachineName;
            return "http://" + host + ":" + (ActivePort > 0 ? ActivePort : Port) + NormalizedPath;
        }

        public static string SettingsFile
        {
            get
            {
                return System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VcMcp", "settings.json");
            }
        }

        public static string NewToken()
        {
            byte[] bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        public static McpSettings Load()
        {
            try
            {
                if (File.Exists(SettingsFile))
                {
                    var s = JsonConvert.DeserializeObject<McpSettings>(File.ReadAllText(SettingsFile));
                    if (s != null) return s;
                }
            }
            catch (Exception)
            {
                // Corrupt file: continue with default values
            }
            return new McpSettings();
        }

        public void Save()
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsFile));
            File.WriteAllText(SettingsFile, JsonConvert.SerializeObject(this, Formatting.Indented));
        }

        public McpSettings Clone()
        {
            var copy = (McpSettings)MemberwiseClone();
            copy.DisabledToolGroups = new System.Collections.Generic.List<string>(DisabledToolGroups ?? new System.Collections.Generic.List<string>());
            return copy;
        }
    }
}
