// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace VcMcp.Bridge
{
    /// <summary>
    /// Bridge for MCP clients that can only start local programs over stdio (e.g. Claude Desktop).
    /// Forwards each JSON-RPC line from stdin via HTTP to the MCP server in the Visual Components plugin
    /// and writes the response to stdout.
    ///
    /// The bridge also works when Visual Components is not running (yet): it then answers the initialize request
    /// itself, reports an empty tool list and notifies the client as soon as VC is reachable
    /// (notifications/tools/list_changed). This way the client does not have to be restarted.
    ///
    /// Usage: VcMcpBridge.exe [URL] [TOKEN]
    /// </summary>
    internal static class Program
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static readonly object OutLock = new object();
        private static StreamWriter stdout;
        private static string url;
        private static string token;
        private static volatile string sessionId;

        /// <summary>Last known state: is the server in VC reachable?</summary>
        private static volatile bool reachable;
        private static volatile bool initialized;

        /// <summary>
        /// Without a token argument the bridge uses the token from the plugin's settings of the same Windows user
        /// (%APPDATA%\VcMcp\settings.json), so switching the token on in the panel needs no change in the client config.
        /// </summary>
        private static string TokenFromSettings()
        {
            try
            {
                string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VcMcp", "settings.json");
                if (!File.Exists(file)) return null;
                Match m = Regex.Match(File.ReadAllText(file), "\"Token\"\\s*:\\s*\"([^\"]*)\"");
                return m.Success && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int Main(string[] args)
        {
            url = args.Length > 0 ? args[0] : "http://127.0.0.1:8765/mcp";
            token = args.Length > 1 ? args[1] : TokenFromSettings();

            ServicePointManager.Expect100Continue = false;

            var stdin = new StreamReader(Console.OpenStandardInput(), Utf8);
            stdout = new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = true, NewLine = "\n" };

            var watcher = new Thread(Watch) { IsBackground = true, Name = "vc-watch" };
            watcher.Start();

            string line;
            while ((line = stdin.ReadLine()) != null)
            {
                if (line.Trim().Length == 0) continue;
                string method = MethodOf(line);
                string response;
                try
                {
                    // An event stream (progress notifications, then the response) is written to stdout while it arrives
                    response = Post(line, 3600, Write);
                    reachable = true;
                    if (method == "initialize" && response != null)
                    {
                        // The client should listen for changes to the tool list (VC can start later or restart)
                        response = response.Replace("\"tools\":{\"listChanged\":false}", "\"tools\":{\"listChanged\":true}");
                    }
                }
                catch (WebException ex)
                {
                    var http = ex.Response as HttpWebResponse;
                    if (http != null)
                    {
                        response = ErrorFor(line, "The Visual Components MCP server rejected the request: " + HttpHint(http));
                    }
                    else
                    {
                        reachable = false;
                        response = Offline(line, method, ex.Message);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("VcMcpBridge: " + ex.Message);
                    response = ErrorFor(line, "Error in the bridge: " + ex.Message);
                }
                if (method == "initialize") initialized = true;
                Write(response);
            }
            return 0;
        }

        private static void Write(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            lock (OutLock) stdout.WriteLine(json.Replace("\r", "").Replace("\n", ""));
        }

        /// <summary>Checks periodically whether VC is reachable and reports every change to the client.</summary>
        private static void Watch()
        {
            bool last = false;
            bool first = true;
            while (true)
            {
                Thread.Sleep(first ? 500 : 3000);
                bool now;
                try
                {
                    Post("{\"jsonrpc\":\"2.0\",\"id\":\"bridge-ping\",\"method\":\"ping\"}", 5, null);
                    now = true;
                }
                catch (WebException ex)
                {
                    now = ex.Response != null;   // HTTP error (e.g. 401) means: the server is running
                }
                catch (Exception)
                {
                    now = false;
                }
                reachable = now;
                if (!first && now != last && initialized)
                    Write("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}");
                last = now;
                first = false;
            }
        }

        /// <summary>Responses while Visual Components is not reachable.</summary>
        private static string Offline(string requestLine, string method, string detail)
        {
            string id = IdOf(requestLine);
            if (id == null) return null;   // Notification: no response
            const string hint = "Visual Components is not running or the MCP server is stopped. " +
                                "Start VC (the ribbon tab 'MCP by Inasoft' shows the status); the tools then appear automatically.";
            switch (method)
            {
                case "initialize":
                    string version = Regex.Match(requestLine, "\"protocolVersion\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
                    if (version.Length == 0) version = "2025-06-18";
                    return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"protocolVersion\":\"" + Escape(version) + "\"," +
                           "\"capabilities\":{\"tools\":{\"listChanged\":true},\"resources\":{\"listChanged\":false,\"subscribe\":false}}," +
                           "\"serverInfo\":{\"name\":\"visual-components\",\"title\":\"Visual Components\",\"version\":\"bridge\"}," +
                           "\"instructions\":\"" + Escape(hint) + "\"}}";
                case "ping":
                    return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{}}";
                case "tools/list":
                    return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"tools\":[]}}";
                case "resources/list":
                    return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"resources\":[]}}";
                case "resources/templates/list":
                    return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"resourceTemplates\":[]}}";
                case "prompts/list":
                    return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"prompts\":[]}}";
                case "tools/call":
                    return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"" +
                           Escape(hint) + "\"}],\"isError\":true}}";
                default:
                    return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":-32000,\"message\":\"" + Escape(hint + " (" + detail + ")") + "\"}}";
            }
        }

        private static string HttpHint(HttpWebResponse http)
        {
            string text;
            using (var reader = new StreamReader(http.GetResponseStream(), Utf8)) text = reader.ReadToEnd();
            int status = (int)http.StatusCode;
            http.Close();
            return http.StatusCode == HttpStatusCode.Unauthorized ? "The token is missing or wrong." : "HTTP " + status + " " + text;
        }

        /// <summary>
        /// Sends one JSON-RPC message. Returns the response body for an application/json response.
        /// For a text/event-stream response (Streamable HTTP, e.g. tool calls with progress) every event is passed to
        /// onEvent as soon as it arrives, in order, and null is returned. Throws IOException if the stream ends without
        /// the JSON-RPC response.
        /// </summary>
        private static string Post(string body, int timeoutSeconds, Action<string> onEvent)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Accept = "application/json, text/event-stream";
            request.Proxy = null;
            request.Timeout = timeoutSeconds * 1000;
            request.ReadWriteTimeout = timeoutSeconds * 1000;
            if (!string.IsNullOrEmpty(token)) request.Headers["Authorization"] = "Bearer " + token;
            string sid = sessionId;
            if (!string.IsNullOrEmpty(sid)) request.Headers["Mcp-Session-Id"] = sid;

            byte[] data = Utf8.GetBytes(body);
            request.ContentLength = data.Length;
            using (Stream s = request.GetRequestStream()) s.Write(data, 0, data.Length);

            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Utf8))
            {
                // the server assigns a session on initialize; sending it back lets the server tell this client apart
                string assigned = response.Headers["Mcp-Session-Id"];
                if (!string.IsNullOrEmpty(assigned)) sessionId = assigned;
                string contentType = response.ContentType ?? "";
                if (contentType.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) < 0) return reader.ReadToEnd();
                ReadEventStream(reader, onEvent);
                return null;
            }
        }

        /// <summary>
        /// Reads server-sent events: "data:" lines up to an empty line form one event (one JSON-RPC message).
        /// Other fields (event, id, retry) and comments are ignored.
        /// </summary>
        private static void ReadEventStream(TextReader reader, Action<string> onEvent)
        {
            var data = new StringBuilder();
            bool gotResponse = false;
            string line;
            while (true)
            {
                line = reader.ReadLine();
                if (line == null || line.Length == 0)
                {
                    if (data.Length > 0)
                    {
                        string message = data.ToString();
                        data.Clear();
                        // A message without "method" is the response to the request (notifications and requests have one)
                        if (MethodOf(message).Length == 0) gotResponse = true;
                        if (onEvent != null) onEvent(message);
                    }
                    if (line == null) break;
                    continue;
                }
                if (line.StartsWith(":")) continue;
                if (line.StartsWith("data:"))
                {
                    string value = line.Substring(5);
                    if (value.StartsWith(" ")) value = value.Substring(1);
                    if (data.Length > 0) data.Append('\n');
                    data.Append(value);
                }
            }
            if (!gotResponse) throw new IOException("The event stream from Visual Components ended without a response.");
        }

        private static string MethodOf(string requestLine)
        {
            return Regex.Match(requestLine, "\"method\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
        }

        private static string IdOf(string requestLine)
        {
            Match m = Regex.Match(requestLine, "\"id\"\\s*:\\s*(\"(?:[^\"\\\\]|\\\\.)*\"|-?\\d+)");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>Builds a JSON-RPC error response. Notifications (without id) get no response.</summary>
        private static string ErrorFor(string requestLine, string message)
        {
            string id = IdOf(requestLine);
            if (id == null) return null;
            return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":-32000,\"message\":\"" + Escape(message) + "\"}}";
        }

        private static string Escape(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < ' ') sb.Append(' ');
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
