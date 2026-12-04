// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;

namespace VcMcp
{
    /// <summary>
    /// Notices when the open layout changes between two calls of the same MCP client (the user opened another file
    /// in VC, or another client loaded or created a layout). The next answer to that client then says so, because
    /// component names from its earlier calls may no longer exist and vc_save_layout without a path would save to the new file.
    /// </summary>
    internal static class LayoutWatch
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, string> LastSeen = new Dictionary<string, string>();
        private static int generation;

        /// <summary>Called when a tool replaces the layout (new layout, load without merge).</summary>
        public static void Replaced()
        {
            lock (Sync) generation++;
        }

        /// <summary>Identity of the open layout: generation of replacements by MCP tools plus the file. UI thread.</summary>
        public static string Key(out string display)
        {
            Uri uri = null;
            try { uri = VcTools.CurrentLayoutUri(); } catch (Exception) { }
            display = uri != null ? VcTools.DisplayLayoutPath(uri) : "(new, unsaved layout)";
            lock (Sync) return generation + "|" + display;
        }

        /// <summary>
        /// Compares the layout with what this client saw after its previous call. Returns a notice or null.
        /// </summary>
        public static string Check(string session, string key, string display)
        {
            if (string.IsNullOrEmpty(session)) session = "-";
            lock (Sync)
            {
                string last;
                if (!LastSeen.TryGetValue(session, out last) || last == key) return null;
                string before = last.Substring(last.IndexOf('|') + 1);
                return "Note: the open layout has changed since your previous call (by the user in VC or by another MCP client). " +
                       "Now: " + display + (before != display ? "; before: " + before : " (reloaded or replaced)") +
                       ". Component names from earlier calls may no longer exist; vc_save_layout without a path saves to the file shown here.";
            }
        }

        /// <summary>Remembers the layout this client sees after its call.</summary>
        public static void Seen(string session, string key)
        {
            if (string.IsNullOrEmpty(session)) session = "-";
            lock (Sync)
            {
                if (LastSeen.Count > 200) LastSeen.Clear();
                LastSeen[session] = key;
            }
        }
    }
}
