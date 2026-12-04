// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Linq;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VcMcp
{
    /// <summary>
    /// Product and company information shown in the panel header and on the Info page. Change it here only.
    /// An empty value hides the line that shows it.
    /// </summary>
    internal static class Branding
    {
        public const string Product = "MCP by Inasoft";
        public const string Company = "Inasoft Systems GmbH";
        public const string Website = "https://www.inasoft.ch";

        /// <summary>Contact for licence and project requests (empty: not shown).</summary>
        public const string ContactEmail = "info@inasoft.ch";

        /// <summary>Public source code repository (empty until published).</summary>
        public const string SourceUrl = "https://github.com/inasoft-gmbh/mcp-for-visual-components-by-inasoft";

        /// <summary>Licence of the published source, e.g. "GNU AGPL v3" (empty: all rights reserved).</summary>
        public const string License = "GNU AGPL v3 (AGPL-3.0-only) with additional terms";

        public const int CopyrightYear = 2026;

        /// <summary>Full logo for the Info page (Resources\logo.png, build action Resource); null if there is none.</summary>
        public static ImageSource Logo
        {
            get { if (logo == null) logo = LoadResource("logo.png"); return logo; }
        }

        /// <summary>Word mark for the panel header (Resources\logo_header.png); null if there is none.</summary>
        public static ImageSource LogoHeader
        {
            get { if (logoHeader == null) logoHeader = LoadResource("logo_header.png"); return logoHeader; }
        }

        private static ImageSource logo, logoHeader;

        private static ImageSource LoadResource(string file)
        {
            try
            {
                string name = Assembly.GetExecutingAssembly().GetName().Name;
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri("pack://application:,,,/" + name + ";component/Resources/" + file, UriKind.Absolute);
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static string Version
        {
            get
            {
                var a = Assembly.GetExecutingAssembly();
                var info = a.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false)
                            .OfType<AssemblyInformationalVersionAttribute>().FirstOrDefault();
                return info != null ? info.InformationalVersion : a.GetName().Version.ToString(3);
            }
        }
    }
}
