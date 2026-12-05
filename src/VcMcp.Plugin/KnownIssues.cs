// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace VcMcp
{
    /// <summary>
    /// Known VC Python API pitfalls and Output message noise from known_pitfalls.json (embedded), merged with an optional
    /// %APPDATA%\VcMcp\known_pitfalls.json of the same format, so entries can be added without a new build.
    /// </summary>
    internal static class KnownIssues
    {
        internal sealed class Pitfall
        {
            public Regex Match;
            public Regex Code;      // optional: tested against the code (calls that fail without an error)
            public string Wrong, Hint, Example;
        }

        private static readonly object Sync = new object();
        private static List<Pitfall> pitfalls;
        private static List<Regex> noise;
        private static DateTime userStamp = DateTime.MinValue;

        public static string UserFile
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VcMcp", "known_pitfalls.json"); }
        }

        private static void Load()
        {
            lock (Sync)
            {
                DateTime stamp = File.Exists(UserFile) ? File.GetLastWriteTimeUtc(UserFile) : DateTime.MinValue;
                if (pitfalls != null && stamp == userStamp) return;
                var p = new List<Pitfall>();
                var n = new List<Regex>();
                Add(PythonRunner.ReadResourceText("VcMcp.known_pitfalls.json"), p, n);
                if (stamp != DateTime.MinValue)
                {
                    try { Add(File.ReadAllText(UserFile, Encoding.UTF8), p, n); }
                    catch (Exception) { /* a broken user file must not break the tools */ }
                }
                pitfalls = p;
                noise = n;
                userStamp = stamp;
            }
        }

        private static void Add(string json, List<Pitfall> p, List<Regex> n)
        {
            if (string.IsNullOrWhiteSpace(json)) return;
            JObject o = JObject.Parse(json);
            foreach (JToken t in (o["pitfalls"] as JArray) ?? new JArray())
            {
                try
                {
                    p.Add(new Pitfall
                    {
                        Match = new Regex((string)t["match"], RegexOptions.IgnoreCase),
                        Code = t["code"] != null ? new Regex((string)t["code"]) : null,
                        Wrong = (string)t["wrong"],
                        Hint = (string)t["hint"],
                        Example = (string)t["example"]
                    });
                }
                catch (Exception) { }
            }
            foreach (JToken t in (o["message_noise"] as JArray) ?? new JArray())
            {
                try { n.Add(new Regex(t.ToString(), RegexOptions.IgnoreCase)); }
                catch (Exception) { }
            }
        }

        /// <summary>Hints for an error text (empty if no known pitfall matches).</summary>
        public static List<string> HintsFor(string error)
        {
            Load();
            if (string.IsNullOrEmpty(error)) return new List<string>();
            return pitfalls.Where(x => x.Match.IsMatch(error))
                .Select(x => x.Hint + (string.IsNullOrEmpty(x.Example) ? "" : "\n  Example: " + x.Example)).ToList();
        }

        /// <summary>Hints for code that uses a call known to fail silently (empty if none).</summary>
        public static List<string> HintsForCode(string code)
        {
            Load();
            if (string.IsNullOrEmpty(code)) return new List<string>();
            return pitfalls.Where(x => x.Code != null && x.Code.IsMatch(code))
                .Select(x => x.Hint + (string.IsNullOrEmpty(x.Example) ? "" : "\n  Example: " + x.Example)).ToList();
        }

        /// <summary>Regular expressions of Output messages that are noise.</summary>
        public static List<Regex> MessageNoise
        {
            get { Load(); return noise; }
        }

        /// <summary>The pitfalls as a Markdown section for vc_recipes.</summary>
        public static string RecipeSection()
        {
            Load();
            var sb = new StringBuilder();
            sb.Append("## Common API pitfalls\n\n");
            sb.Append("Errors that happen again and again in vc_run_python (vc_run_python adds the hint to a matching error):\n\n");
            sb.Append("| Wrong | Right | Example |\n|---|---|---|\n");
            foreach (Pitfall x in pitfalls)
                sb.Append("| `").Append(Cell(x.Wrong)).Append("` | ").Append(Cell(x.Hint)).Append(" | `").Append(Cell(x.Example)).Append("` |\n");
            sb.Append("\nPredefined in every vc_run_python call: `vc` (vcCore), `app`, `world` (the active layout).\n");
            return sb.ToString();
        }

        private static string Cell(string s)
        {
            return (s ?? "").Replace("|", "\\|").Replace("\n", " ");
        }
    }
}
