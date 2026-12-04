// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VcMcp
{
    public class HttpRequest
    {
        public string Method;
        public string Path;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Body = "";

        public string Header(string name)
        {
            string v;
            return Headers.TryGetValue(name, out v) ? v : null;
        }
    }

    public class HttpResponse
    {
        public int Status = 200;
        public string ContentType = "application/json";
        public string Body = "";
        public Dictionary<string, string> Headers = new Dictionary<string, string>();

        /// <summary>
        /// If set, the response is sent as a server-sent event stream (text/event-stream, chunked) instead of Body.
        /// The server writes the headers and then calls this action with a function that sends one event
        /// (the argument is the event data, one line without line breaks). The stream ends when the action returns.
        /// The send function is thread-safe and throws IOException if the client has gone away.
        /// </summary>
        public Action<Action<string>> EventStream;

        public static HttpResponse Text(int status, string text)
        {
            return new HttpResponse { Status = status, ContentType = "text/plain; charset=utf-8", Body = text };
        }
    }

    /// <summary>
    /// Small HTTP/1.1 server based on TcpListener. Deliberately without HttpListener,
    /// so that network access needs no URL reservation (netsh urlacl).
    /// </summary>
    public class HttpServer
    {
        private const int MaxBodyBytes = 32 * 1024 * 1024;

        private readonly Func<HttpRequest, HttpResponse> handler;
        private TcpListener listener;
        private CancellationTokenSource cts;

        public bool IsRunning { get; private set; }
        public string LastError { get; private set; }

        public HttpServer(Func<HttpRequest, HttpResponse> handler)
        {
            this.handler = handler;
        }

        public void Start(string bindAddress, int port)
        {
            Stop();
            IPAddress ip;
            if (string.IsNullOrWhiteSpace(bindAddress) || bindAddress == "localhost") ip = IPAddress.Loopback;
            else if (!IPAddress.TryParse(bindAddress.Trim(), out ip))
                throw new ArgumentException("Invalid IP address: " + bindAddress);

            listener = new TcpListener(ip, port);
            listener.Start();
            cts = new CancellationTokenSource();
            IsRunning = true;
            LastError = null;
            var token = cts.Token;
            var l = listener;
            Task.Run(() => AcceptLoop(l, token));

            // "localhost" may resolve to ::1 first (Node.js, mcp-remote): also listen on the IPv6 loopback
            if (IPAddress.IsLoopback(ip) && ip.AddressFamily == AddressFamily.InterNetwork && Socket.OSSupportsIPv6)
            {
                try
                {
                    listener6 = new TcpListener(IPAddress.IPv6Loopback, port);
                    listener6.Start();
                    var l6 = listener6;
                    Task.Run(() => AcceptLoop(l6, token, false));
                }
                catch (Exception)
                {
                    listener6 = null;   // IPv6 not available or port taken: IPv4 is enough
                }
            }
        }

        private TcpListener listener6;

        public void Stop()
        {
            IsRunning = false;
            try { if (cts != null) cts.Cancel(); } catch (Exception) { }
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            try { if (listener6 != null) listener6.Stop(); } catch (Exception) { }
            listener = null;
            listener6 = null;
            cts = null;
        }

        private async Task AcceptLoop(TcpListener l, CancellationToken token, bool primary = true)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await l.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested && primary)
                    {
                        LastError = ex.Message;
                        IsRunning = false;
                    }
                    return;
                }
                var c = client;
                var ignored = Task.Run(() => HandleClient(c, token));
            }
        }

        private void HandleClient(TcpClient client, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    stream.ReadTimeout = 120000;
                    stream.WriteTimeout = 30000;
                    var buffered = new BufferedStream(stream, 16384);
                    while (!token.IsCancellationRequested)
                    {
                        HttpRequest request = ReadRequest(buffered);
                        if (request == null) return;

                        HttpResponse response;
                        try
                        {
                            response = handler(request);
                        }
                        catch (Exception ex)
                        {
                            response = HttpResponse.Text(500, "Internal error: " + ex.Message);
                        }

                        bool close = string.Equals(request.Header("Connection"), "close", StringComparison.OrdinalIgnoreCase);
                        if (response.EventStream != null) WriteEventStream(stream, response, close);
                        else WriteResponse(stream, response, close);
                        if (close) return;
                    }
                }
            }
            catch (Exception)
            {
                // Connection dropped or timeout: just close
            }
        }

        private static string ReadLine(Stream s)
        {
            var sb = new StringBuilder();
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) return sb.Length == 0 ? null : sb.ToString();
                if (b == '\n') break;
                if (b != '\r') sb.Append((char)b);
                if (sb.Length > 16384) throw new InvalidDataException("Header line too long");
            }
            return sb.ToString();
        }

        private static HttpRequest ReadRequest(Stream s)
        {
            string line = ReadLine(s);
            while (line != null && line.Length == 0) line = ReadLine(s);
            if (line == null) return null;

            string[] parts = line.Split(' ');
            if (parts.Length < 2) return null;
            var request = new HttpRequest { Method = parts[0].ToUpperInvariant() };
            string target = parts[1];
            int q = target.IndexOf('?');
            request.Path = q >= 0 ? target.Substring(0, q) : target;

            while (true)
            {
                line = ReadLine(s);
                if (line == null) return null;
                if (line.Length == 0) break;
                int colon = line.IndexOf(':');
                if (colon > 0) request.Headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }

            string te = request.Header("Transfer-Encoding");
            if (te != null && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var ms = new MemoryStream();
                while (true)
                {
                    string sizeLine = ReadLine(s);
                    if (sizeLine == null) return null;
                    int semi = sizeLine.IndexOf(';');
                    if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                    int size = Convert.ToInt32(sizeLine.Trim(), 16);
                    if (size == 0)
                    {
                        // Skip trailers up to the empty line
                        string t;
                        while ((t = ReadLine(s)) != null && t.Length > 0) { }
                        break;
                    }
                    if (ms.Length + size > MaxBodyBytes) throw new InvalidDataException("Body too large");
                    byte[] chunk = ReadExact(s, size);
                    ms.Write(chunk, 0, chunk.Length);
                    ReadLine(s);
                }
                request.Body = Encoding.UTF8.GetString(ms.ToArray());
            }
            else
            {
                int length;
                string cl = request.Header("Content-Length");
                if (cl != null && int.TryParse(cl, out length) && length > 0)
                {
                    if (length > MaxBodyBytes) throw new InvalidDataException("Body too large");
                    request.Body = Encoding.UTF8.GetString(ReadExact(s, length));
                }
            }
            return request;
        }

        private static byte[] ReadExact(Stream s, int count)
        {
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int n = s.Read(buffer, offset, count - offset);
                if (n <= 0) throw new EndOfStreamException();
                offset += n;
            }
            return buffer;
        }

        private static string StatusText(int status)
        {
            switch (status)
            {
                case 200: return "OK";
                case 202: return "Accepted";
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                default: return status >= 500 ? "Internal Server Error" : "Status";
            }
        }

        private static void WriteResponse(Stream s, HttpResponse r, bool close)
        {
            byte[] body = Encoding.UTF8.GetBytes(r.Body ?? "");
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(r.Status).Append(' ').Append(StatusText(r.Status)).Append("\r\n");
            if (body.Length > 0 || r.Status == 200) sb.Append("Content-Type: ").Append(r.ContentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            foreach (var h in r.Headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
            sb.Append("Connection: ").Append(close ? "close" : "keep-alive").Append("\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            s.Write(head, 0, head.Length);
            if (body.Length > 0) s.Write(body, 0, body.Length);
            s.Flush();
        }

        /// <summary>
        /// Sends a server-sent event stream with chunked transfer encoding (the connection can stay open afterwards).
        /// Each event is "event: message" plus one "data:" line, as MCP Streamable HTTP expects.
        /// </summary>
        private static void WriteEventStream(Stream s, HttpResponse r, bool close)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(r.Status).Append(' ').Append(StatusText(r.Status)).Append("\r\n");
            sb.Append("Content-Type: text/event-stream; charset=utf-8\r\n");
            sb.Append("Cache-Control: no-cache\r\n");
            sb.Append("Transfer-Encoding: chunked\r\n");
            foreach (var h in r.Headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
            sb.Append("Connection: ").Append(close ? "close" : "keep-alive").Append("\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            var writeLock = new object();
            lock (writeLock)
            {
                s.Write(head, 0, head.Length);
                s.Flush();
            }

            r.EventStream(data =>
            {
                string text = "event: message\ndata: " + (data ?? "").Replace("\r", "").Replace("\n", " ") + "\n\n";
                byte[] payload = Encoding.UTF8.GetBytes(text);
                byte[] size = Encoding.ASCII.GetBytes(payload.Length.ToString("X") + "\r\n");
                lock (writeLock)
                {
                    s.Write(size, 0, size.Length);
                    s.Write(payload, 0, payload.Length);
                    s.Write(new byte[] { 13, 10 }, 0, 2);
                    s.Flush();
                }
            });

            byte[] end = Encoding.ASCII.GetBytes("0\r\n\r\n");
            lock (writeLock)
            {
                s.Write(end, 0, end.Length);
                s.Flush();
            }
        }
    }
}
