// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VcMcp
{
    public class ToolResult
    {
        public JArray Content = new JArray();
        public bool IsError;

        public static ToolResult FromText(string text, bool isError = false)
        {
            var r = new ToolResult { IsError = isError };
            r.Content.Add(new JObject { ["type"] = "text", ["text"] = text ?? "" });
            return r;
        }

        public static ToolResult FromJson(JToken json, bool compact = false)
        {
            return FromText(json.ToString(compact ? Formatting.None : Formatting.Indented));
        }

        public static ToolResult FromImage(byte[] data, string mimeType)
        {
            var r = new ToolResult();
            r.Content.Add(new JObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(data),
                ["mimeType"] = mimeType
            });
            return r;
        }
    }

    public class McpTool
    {
        public string Name;
        public string Description;
        public JObject InputSchema;
        /// <summary>Runs on the Visual Components UI thread.</summary>
        public Func<JObject, ToolResult> Handler;
        /// <summary>
        /// Alternative to Handler: runs on the HTTP server thread and calls VC itself through VcDispatcher.
        /// For tools that have to wait without blocking the VC user interface.
        /// Can report progress to the client with ToolProgress.Current.Report(...).
        /// </summary>
        public Func<JObject, int, ToolResult> Background;
        /// <summary>True if the tool only reads.</summary>
        public bool ReadOnly;
    }

    /// <summary>
    /// Progress of the running tool call, sent to the client as MCP notifications/progress.
    /// Only active if the client asked for progress (params._meta.progressToken) and accepts an event stream;
    /// otherwise Report does nothing. Background handlers (they run on the HTTP thread) use ToolProgress.Current.
    /// </summary>
    public class ToolProgress
    {
        private static readonly ToolProgress None = new ToolProgress(null, null);
        [ThreadStatic] private static ToolProgress current;

        private readonly JToken token;
        private readonly Action<string> send;
        private readonly object sync = new object();
        private double last = double.NegativeInfinity;
        private bool closed, broken;

        /// <summary>Progress of the call on this thread; never null (an inactive instance if there is no progress token).</summary>
        public static ToolProgress Current
        {
            get { return current ?? None; }
            internal set { current = value; }
        }

        internal ToolProgress(JToken token, Action<string> send)
        {
            this.token = token;
            this.send = send;
        }

        /// <summary>True if the client receives the notifications.</summary>
        public bool IsActive { get { return send != null && !closed && !broken; } }

        /// <summary>True once the tool itself has reported progress (the generic heartbeat then stays quiet).</summary>
        internal bool ReportedByTool { get; private set; }

        /// <summary>
        /// Sends a progress notification. progress must increase from call to call (MCP requirement);
        /// values that do not increase are skipped. total is optional. Thread-safe, never throws.
        /// </summary>
        public void Report(double progress, double? total, string message)
        {
            ReportedByTool = true;
            Send(progress, total, message);
        }

        /// <summary>Generic "still running" notification while the tool reports nothing itself.</summary>
        internal void Heartbeat(double seconds, string message)
        {
            if (ReportedByTool) return;
            Send(seconds, null, message);
        }

        private void Send(double progress, double? total, string message)
        {
            if (send == null || double.IsNaN(progress) || double.IsInfinity(progress)) return;
            lock (sync)
            {
                if (closed || broken || progress <= last) return;
                last = progress;
                var p = new JObject { ["progressToken"] = token, ["progress"] = Math.Round(progress, 3) };
                if (total.HasValue && total.Value > 0 && !double.IsInfinity(total.Value)) p["total"] = Math.Round(total.Value, 3);
                if (!string.IsNullOrEmpty(message)) p["message"] = message;
                var n = new JObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/progress", ["params"] = p };
                try
                {
                    send(n.ToString(Formatting.None));
                }
                catch (Exception)
                {
                    // Client has gone away: the tool keeps running (disconnecting is not a cancellation in MCP)
                    broken = true;
                }
            }
        }

        /// <summary>No notifications after this (the final response follows).</summary>
        internal void Close()
        {
            lock (sync) closed = true;
        }
    }

    public class LogEntry
    {
        // Properties instead of fields: the log window binds to them (WPF does not bind to fields)
        public DateTime Time { get; set; }
        public string Tool { get; set; }
        public string Arguments { get; set; }
        public bool IsError { get; set; }
        public double Seconds { get; set; }
        public string Summary { get; set; }

        public override string ToString()
        {
            return Time.ToString("HH:mm:ss") + "  " + (IsError ? Loc.T("LogError").PadRight(8) : "ok      ") + Tool +
                   "  (" + Seconds.ToString("0.0") + " s)  " + Arguments + (IsError ? "   ->  " + Summary : "");
        }
    }

    /// <summary>A client (e.g. Claude Code) that has initialized a session with the server.</summary>
    public class McpClient
    {
        public string SessionId { get; set; }
        /// <summary>Name from the initialize request (clientInfo.name), null for clients that did not initialize.</summary>
        public string Name { get; set; }
        public string Version { get; set; }
        public DateTime Connected { get; set; }
        public DateTime LastSeen { get; set; }

        /// <summary>Name for display.</summary>
        public string DisplayName
        {
            get
            {
                if (string.IsNullOrEmpty(Name)) return "Client";
                if (Name.StartsWith("claude-code", StringComparison.OrdinalIgnoreCase)) return "Claude Code";
                if (Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)) return "Claude";
                return Name;
            }
        }
    }

    /// <summary>
    /// MCP over "Streamable HTTP": JSON-RPC 2.0 via POST, response as application/json.
    /// A tools/call with params._meta.progressToken (and "Accept: text/event-stream") is answered as an event stream:
    /// notifications/progress while the tool runs, then the JSON-RPC response as the last event.
    /// </summary>
    public class McpHandler
    {
        private const string SessionHeader = "Mcp-Session-Id";

        /// <summary>
        /// Without an explicit sign-off, a client still counts as connected for this long after its last request.
        /// The connection consists of individual HTTP requests: in between, there is no way to tell whether the client is still running.
        /// </summary>
        public static readonly TimeSpan ClientIdleTimeout = TimeSpan.FromMinutes(10);

        private readonly List<McpClient> clients = new List<McpClient>();
        /// <summary>Session ID assigned by the initialize call of the current request (for the response header).</summary>
        [ThreadStatic] private static string newSessionId;
        /// <summary>Session ID sent by the client with the current request (for the layout change notice).</summary>
        [ThreadStatic] private static string currentSessionId;

        /// <summary>The most recently active client that still counts as connected, otherwise null.</summary>
        public McpClient GetActiveClient()
        {
            lock (clients)
            {
                DateTime limit = DateTime.Now - ClientIdleTimeout;
                clients.RemoveAll(c => c.LastSeen < limit);
                return clients.OrderByDescending(c => c.LastSeen).FirstOrDefault();
            }
        }

        /// <summary>Number of clients that still count as connected.</summary>
        public int ClientCount
        {
            get
            {
                GetActiveClient();
                lock (clients) return clients.Count;
            }
        }

        /// <summary>Forgets all clients (when the server is stopped).</summary>
        public void ClearClients()
        {
            lock (clients) clients.Clear();
        }

        private McpClient AddClient(JObject initializeParams)
        {
            JObject info = initializeParams["clientInfo"] as JObject;
            var client = new McpClient
            {
                SessionId = Guid.NewGuid().ToString("N"),
                Name = info != null ? (string)info["name"] : null,
                Version = info != null ? (string)info["version"] : null,
                Connected = DateTime.Now,
                LastSeen = DateTime.Now
            };
            lock (clients)
            {
                // If a client with the same name initializes again (restart without sign-off), it replaces the old entry.
                // Two clients with the same name running at the same time therefore count as one.
                clients.RemoveAll(c => c.Name == client.Name);
                clients.Add(client);
            }
            return client;
        }

        /// <summary>Records that a client has just sent a request.</summary>
        private void TouchClient(string sessionId)
        {
            lock (clients)
            {
                McpClient client = null;
                if (!string.IsNullOrEmpty(sessionId)) client = clients.FirstOrDefault(c => c.SessionId == sessionId);
                // Clients that do not send the session ID (e.g. through the bridge): assign to the most recently active one
                if (client == null && string.IsNullOrEmpty(sessionId)) client = clients.OrderByDescending(c => c.LastSeen).FirstOrDefault();
                if (client == null)
                {
                    client = new McpClient { SessionId = sessionId, Connected = DateTime.Now };
                    clients.Add(client);
                }
                client.LastSeen = DateTime.Now;
            }
        }

        private void RemoveClient(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            lock (clients) clients.RemoveAll(c => c.SessionId == sessionId);
        }

        private static readonly string[] SupportedProtocolVersions = { "2025-06-18", "2025-03-26", "2024-11-05" };
        private const string RecipesUri = "vc://recipes";
        private const int MaxLogEntries = 300;

        private readonly Func<McpSettings> getSettings;
        private readonly Dictionary<string, McpTool> tools;
        private readonly List<McpTool> toolList;
        private readonly LinkedList<LogEntry> log = new LinkedList<LogEntry>();

        public McpHandler(Func<McpSettings> getSettings, IEnumerable<McpTool> tools)
        {
            this.getSettings = getSettings;
            this.toolList = tools.ToList();
            VcTools.ExtendTools(this.toolList);
            this.tools = this.toolList.ToDictionary(t => t.Name);
        }

        /// <summary>The most recent tool calls, newest first.</summary>
        public List<LogEntry> GetLog()
        {
            lock (log) return log.ToList();
        }

        public void ClearLog()
        {
            lock (log) log.Clear();
        }

        public HttpResponse Handle(HttpRequest request)
        {
            McpSettings settings = getSettings();

            // Reject requests from web pages (protection against DNS rebinding / access from the browser)
            string origin = request.Header("Origin");
            if (!string.IsNullOrEmpty(origin) && !IsLocalOrigin(origin))
                return HttpResponse.Text(403, "Origin not allowed");

            if (!string.Equals(request.Path.TrimEnd('/'), settings.NormalizedPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return HttpResponse.Text(404, "Not found. MCP endpoint: " + settings.NormalizedPath);

            if (settings.TokenActive)
            {
                string auth = request.Header("Authorization") ?? "";
                string expected = "Bearer " + settings.Token;
                if (string.IsNullOrEmpty(settings.Token) || !FixedTimeEquals(auth.Trim(), expected))
                {
                    var r = HttpResponse.Text(401, "Unauthorized");
                    r.Headers["WWW-Authenticate"] = "Bearer";
                    return r;
                }
            }

            switch (request.Method)
            {
                case "POST":
                    newSessionId = null;
                    currentSessionId = request.Header(SessionHeader);
                    HttpResponse response = HandlePost(request, settings);
                    if (newSessionId != null) response.Headers[SessionHeader] = newSessionId;
                    else TouchClient(request.Header(SessionHeader));
                    return response;
                case "DELETE":
                    // The client signs off
                    RemoveClient(request.Header(SessionHeader));
                    return new HttpResponse { Status = 200, Body = "" };
                default:
                    var resp = HttpResponse.Text(405, "Method not allowed");
                    resp.Headers["Allow"] = "POST, DELETE";
                    return resp;
            }
        }

        private static bool IsLocalOrigin(string origin)
        {
            Uri uri;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out uri)) return false;
            return uri.IsLoopback;
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private HttpResponse HandlePost(HttpRequest request, McpSettings settings)
        {
            JToken message;
            try
            {
                message = JToken.Parse(request.Body);
            }
            catch (Exception)
            {
                return Json(Error(null, -32700, "Parse error"));
            }

            if (message is JArray batch)
            {
                var responses = new JArray();
                foreach (JToken item in batch)
                {
                    JObject r = HandleMessage(item as JObject, settings);
                    if (r != null) responses.Add(r);
                }
                return responses.Count == 0 ? new HttpResponse { Status = 202 } : Json(responses);
            }

            JObject single = message as JObject;
            JToken progressToken = ProgressTokenOf(single);
            string accept = request.Header("Accept") ?? "";
            if (progressToken != null && accept.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) >= 0)
                return Streamed(single, progressToken, settings);

            JObject response = HandleMessage(single, settings);
            return response == null ? new HttpResponse { Status = 202 } : Json(response);
        }

        /// <summary>Interval of the generic "still running" notification for tools that report no progress themselves.</summary>
        private const int HeartbeatMilliseconds = 2000;

        /// <summary>The progress token of a tools/call request (string or integer), otherwise null.</summary>
        private static JToken ProgressTokenOf(JObject msg)
        {
            if (msg == null || (string)msg["method"] != "tools/call") return null;
            JToken id = msg["id"];
            if (id == null || id.Type == JTokenType.Null) return null;
            JObject meta = (msg["params"] as JObject)?["_meta"] as JObject;
            JToken token = meta?["progressToken"];
            if (token == null || (token.Type != JTokenType.String && token.Type != JTokenType.Integer)) return null;
            return token;
        }

        /// <summary>
        /// Answers a tools/call as a server-sent event stream: progress notifications while the tool runs,
        /// then the JSON-RPC response as the last event; the stream then ends.
        /// </summary>
        private HttpResponse Streamed(JObject msg, JToken progressToken, McpSettings settings)
        {
            string session = currentSessionId;
            return new HttpResponse
            {
                Status = 200,
                ContentType = "text/event-stream",
                EventStream = send =>
                {
                    var progress = new ToolProgress(progressToken, send);
                    var watch = Stopwatch.StartNew();
                    string toolName = (string)((msg["params"] as JObject)?["name"]) ?? "tool";
                    JObject response;
                    using (new Timer(_ => progress.Heartbeat(Math.Round(watch.Elapsed.TotalSeconds),
                               toolName + " is running (" + (int)watch.Elapsed.TotalSeconds + " s)"),
                               null, HeartbeatMilliseconds, HeartbeatMilliseconds))
                    {
                        ToolProgress.Current = progress;
                        currentSessionId = session;
                        try
                        {
                            response = HandleMessage(msg, settings);
                        }
                        finally
                        {
                            ToolProgress.Current = null;
                        }
                    }
                    // No notification may follow the response (Close takes the same lock as sending)
                    progress.Close();
                    if (response != null) send(response.ToString(Formatting.None));
                }
            };
        }

        private static HttpResponse Json(JToken body)
        {
            return new HttpResponse { Status = 200, ContentType = "application/json", Body = body.ToString(Formatting.None) };
        }

        private static JObject Error(JToken id, int code, string message)
        {
            return new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id ?? JValue.CreateNull(),
                ["error"] = new JObject { ["code"] = code, ["message"] = message }
            };
        }

        private static JObject Result(JToken id, JToken result)
        {
            return new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }

        private JObject HandleMessage(JObject msg, McpSettings settings)
        {
            if (msg == null) return Error(null, -32600, "Invalid request");
            JToken id = msg["id"];
            string method = (string)msg["method"];

            JObject p = msg["params"] as JObject ?? new JObject();

            // Responses from the client and notifications need no response
            if (method == null) return null;
            if (id == null || id.Type == JTokenType.Null)
            {
                if (method == "notifications/cancelled") CancelCall(p["requestId"]);
                return null;
            }

            try
            {
                switch (method)
                {
                    case "initialize":
                        return Result(id, Initialize(p));
                    case "ping":
                        return Result(id, new JObject());
                    case "tools/list":
                        return Result(id, ListTools());
                    case "tools/call":
                        return Result(id, CallTool(id, p, settings));
                    case "resources/list":
                        return Result(id, new JObject
                        {
                            ["resources"] = new JArray(new JObject
                            {
                                ["uri"] = RecipesUri,
                                ["name"] = "Visual Components Python recipes",
                                ["description"] = "Tested examples for the VC Python API (modeling, connecting, robots, processes, simulation).",
                                ["mimeType"] = "text/markdown"
                            })
                        });
                    case "resources/read":
                        if ((string)p["uri"] != RecipesUri) throw new McpException(-32002, "Resource not found: " + (string)p["uri"]);
                        return Result(id, new JObject
                        {
                            ["contents"] = new JArray(new JObject
                            {
                                ["uri"] = RecipesUri,
                                ["mimeType"] = "text/markdown",
                                ["text"] = VcTools.RecipesText
                            })
                        });
                    case "resources/templates/list":
                        return Result(id, new JObject { ["resourceTemplates"] = new JArray() });
                    case "prompts/list":
                        return Result(id, new JObject { ["prompts"] = new JArray() });
                    default:
                        return Error(id, -32601, "Method not found: " + method);
                }
            }
            catch (McpException ex)
            {
                return Error(id, ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                return Error(id, -32603, ex.Message);
            }
        }

        private JObject Initialize(JObject p)
        {
            newSessionId = AddClient(p).SessionId;
            string requested = (string)p["protocolVersion"];
            string version = SupportedProtocolVersions.Contains(requested) ? requested : SupportedProtocolVersions[0];
            return new JObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JObject
                {
                    ["tools"] = new JObject { ["listChanged"] = false },
                    ["resources"] = new JObject { ["listChanged"] = false, ["subscribe"] = false }
                },
                ["serverInfo"] = new JObject
                {
                    ["name"] = "visual-components",
                    ["title"] = Branding.Product + " for Visual Components",
                    ["version"] = typeof(McpHandler).Assembly.GetName().Version.ToString(3),
                    // AGPL section 13: users of the server over the network are offered the source code
                    ["websiteUrl"] = string.IsNullOrEmpty(Branding.SourceUrl) ? Branding.Website : Branding.SourceUrl
                },
                ["instructions"] =
                    "Controls a running instance of Visual Components (3D factory simulation). " +
                    "Typical workflow: find models with vc_catalog_search, load them with vc_add_component, dock them with vc_connect, " +
                    "test with vc_simulation_run, check with vc_screenshot. " +
                    "For anything without a dedicated tool (modeling, geometry, Process Modeling in detail) use vc_run_python: " +
                    "the code runs in VC with the Python 3 API (import vcCore as vc; app = vc.getApplication(); world = app.WorldManager.ActiveWorld). " +
                    "Read vc_recipes first (tested examples and pitfalls) and look up anything unknown with vc_python_api instead of guessing. " +
                    "For Process Modeling (feeders, conveyors, robots, sinks) read the recipe 'Process Modeling: conveyor cell' in vc_recipes " +
                    "before building. Way of working: look in the Visual Components library first and prefer its generic and parametric models (adjustable with parameters; " +
                    "other manufacturers only when asked for), choose components that fit in size (robot reach and payload, a gripper that covers the part; " +
                    "vc_get_component gives size_mm; do not shrink the Generic Articulated Robot below Reach 1400, it looks folded - place it farther away instead), " +
                    "arrange them logically with clearance, then call vc_layout_check (general plausibility: nothing inside something else, " +
                    "everything upright and standing on something, carriers larger than what they carry, sizes that fit each other and the task, " +
                    "parameters in a sensible range, clearance, robots on the loading side of the stations they serve - robot_stand station=... " +
                    "places a robot in front of a machine) and fix what it reports - these principles hold in every domain, also where no " +
                    "recipe exists (AGVs, workstations, modeled components). Set the values that decide the targets first (approach " +
                    "heights PickApproach/PlaceApproach, stack height, conveyor heights), then place the robot (robot_stand stations=[pick, place] part_height_mm=... derives the stand height) and check reach with " +
                    "vc_check_reach (its correction gives the tested change of height and distance). Fixed order before the first run: vc_layout_check -> vc_check_reach -> vc_flow_diagnose (it checks " +
                    "the configuration without a run, e.g. a process at a conveyor end that waits for the wrong source) -> " +
                    "vc_simulation_run without collision detection; vc_flow_diagnose again when fewer parts arrive than expected, and " +
                    "only at the end run once with detect_collisions as acceptance check. "  +
                    "Put several steps into one vc_batch call to save round trips. " +
                    "Lengths are in millimetres, angles in degrees."
            };
        }

        private JObject ListTools()
        {
            var arr = new JArray();
            McpSettings settings = getSettings();
            foreach (McpTool t in toolList)
            {
                if (!ToolGroups.IsEnabled(settings, t.Name)) continue;
                arr.Add(new JObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["inputSchema"] = t.InputSchema,
                    ["annotations"] = new JObject { ["readOnlyHint"] = t.ReadOnly }
                });
            }
            return new JObject { ["tools"] = arr };
        }

        /// <summary>Request IDs of the tool calls that are running (for notifications/cancelled).</summary>
        private readonly HashSet<string> runningCalls = new HashSet<string>();

        /// <summary>
        /// The client cancels a running tool call (notifications/cancelled). Same effect as the cancel button in the panel:
        /// wait loops stop, a running Python script is interrupted, and a cancellable VC operation is cancelled.
        /// Requests that are not running (any more) are ignored, as MCP requires.
        /// </summary>
        private void CancelCall(JToken requestId)
        {
            if (requestId == null) return;
            lock (runningCalls)
            {
                if (!runningCalls.Contains(requestId.ToString(Formatting.None))) return;
            }
            VcDispatcher.CancelRequested = true;
            VcDispatcher.CancelBlockingCall();
        }

        private JObject CallTool(JToken id, JObject p, McpSettings settings)
        {
            string key = id.ToString(Formatting.None);
            lock (runningCalls) runningCalls.Add(key);
            try
            {
                return CallToolCore(p, settings);
            }
            finally
            {
                lock (runningCalls) runningCalls.Remove(key);
            }
        }

        private JObject CallToolCore(JObject p, McpSettings settings)
        {
            string name = (string)p["name"];
            McpTool tool;
            if (name == null || !tools.TryGetValue(name, out tool))
                throw new McpException(-32602, "Unknown tool: " + name);

            JObject args = p["arguments"] as JObject ?? new JObject();
            int timeout = Math.Max(5, settings.CallTimeoutSeconds);
            JToken t = args["timeout_s"];
            if (t != null && (t.Type == JTokenType.Integer || t.Type == JTokenType.Float))
                timeout = Math.Max(5, Math.Min(3600, (int)t));

            var watch = Stopwatch.StartNew();
            ToolResult result;
            if (!ToolGroups.IsEnabled(settings, name))
            {
                result = ToolResult.FromText(
                    "The tool group '" + ToolGroups.GroupOf(name) + "' of '" + name + "' is switched off in the MCP panel (Settings, " +
                    "tool groups). The user can switch it on in VC.", true);
            }
            else if (settings.ReadOnly && !tool.ReadOnly)
            {
                result = ToolResult.FromText(
                    "The MCP server is in read-only mode: '" + name + "' modifies Visual Components and is blocked. " +
                    "The user can turn the mode off in VC on the ribbon tab 'MCP by Inasoft' under Settings.", true);
            }
            else
            {
                VcDispatcher.CancelRequested = false;
                string session = currentSessionId;
                string layoutNotice = null;
                try
                {
                    string display = null;
                    string keyBefore = VcDispatcher.Invoke(() => LayoutWatch.Key(out display), timeout);
                    layoutNotice = LayoutWatch.Check(session, keyBefore, display);
                    double? resetFrom = VcDispatcher.Invoke(() => VcTools.ResetBeforeLayoutChange(tool, args), timeout);
                    result = tool.Background != null
                        ? tool.Background(args, timeout)
                        : VcDispatcher.Invoke(() => tool.Handler(args), timeout);
                    SessionChanges.Record(tool, args, result);
                    if (layoutNotice != null) result.Content.Add(new JObject { ["type"] = "text", ["text"] = layoutNotice });
                    if (resetFrom.HasValue)
                    {
                        result.Content.Add(new JObject
                        {
                            ["type"] = "text",
                            ["text"] = "Note: the simulation was at t=" + Math.Round(resetFrom.Value, 2).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                                       " s and was reset before this change. VC's reset restores the state saved at the start of a run, " +
                                       "so changes made while the simulation has run would be lost."
                        });
                        string lost = VcTools.TakeLostChangesWarning();
                        if (lost != null) result.Content.Add(new JObject { ["type"] = "text", ["text"] = lost });
                    }
                }
                catch (Exception ex)
                {
                    Exception inner = ex is AggregateException && ex.InnerException != null ? ex.InnerException : ex;
                    string prefix = inner is ArgumentException || inner is OperationCanceledException ? "" : inner.GetType().Name + ": ";
                    result = ToolResult.FromText(prefix + inner.Message, true);
                    if (layoutNotice != null) result.Content.Add(new JObject { ["type"] = "text", ["text"] = layoutNotice });
                }
                try
                {
                    string ignored;
                    LayoutWatch.Seen(session, VcDispatcher.Invoke(() => LayoutWatch.Key(out ignored), timeout));
                }
                catch (Exception)
                {
                }
            }
            watch.Stop();
            AddLog(name, args, result, watch.Elapsed.TotalSeconds);
            return new JObject { ["content"] = result.Content, ["isError"] = result.IsError };
        }

        private void AddLog(string name, JObject args, ToolResult result, double seconds)
        {
            string a = args.ToString(Formatting.None);
            if (a.Length > 160) a = a.Substring(0, 160) + "…";
            string summary = "";
            JToken first = result.Content.FirstOrDefault(c => (string)c["type"] == "text");
            if (first != null)
            {
                summary = ((string)first["text"] ?? "").Replace("\r", " ").Replace("\n", " ");
                if (summary.Length > 200) summary = summary.Substring(0, 200) + "…";
            }
            lock (log)
            {
                log.AddFirst(new LogEntry
                {
                    Time = DateTime.Now, Tool = name, Arguments = a.Replace("\\n", " "),
                    IsError = result.IsError, Seconds = seconds, Summary = summary
                });
                while (log.Count > MaxLogEntries) log.RemoveLast();
            }
        }
    }

    public class McpException : Exception
    {
        public int Code { get; private set; }

        public McpException(int code, string message) : base(message)
        {
            Code = code;
        }
    }
}
