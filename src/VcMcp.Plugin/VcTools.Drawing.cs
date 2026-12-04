// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Caliburn.Micro;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;
using VisualComponents.UX.Shared;

namespace VcMcp
{
    /// <summary>
    /// 2D drawings (Drawing tab of Visual Components): template, projected views, dimensions, bill of materials and
    /// export to DWG/DXF. Uses the actions of the Drawing tab; the export calls the DWG writer that the Drawing tab's
    /// own export uses, without its file dialog.
    /// </summary>
    public static partial class VcTools
    {
        private const string DrawingContextId = "Drawing";

        private static void AddDrawingTools(List<McpTool> tools)
        {
            tools.Add(new McpTool
            {
                Name = "vc_drawing",
                Description =
                    "2D drawings of the layout (Drawing tab). Typical order: template (sheet with title block, e.g. 'A3'), view (projects the " +
                    "layout: top, front, back, left, right, down or current camera; scale like '1:50'), dimensions (VC does not measure the geometry itself: " +
                    "it copies the dimensions of the 3D layout, created with vc_annotations action=dimension, onto the views; this " +
                    "happens automatically when a view is created, so create the dimensions first; 'dimensions' adds those made later), " +
                    "bom (balloons and bill of materials table for the views), export (DWG or DXF file without dialog). " +
                    "status lists the drawing items; clear removes all drawings. The tool switches VC to the Drawing tab; " +
                    "context=configure switches back to the 3D layout.",
                InputSchema = Schema(
                    Prop("action", "string", "status | template | view | dimensions | bom | export | clear | context", true,
                        "status", "template", "view", "dimensions", "bom", "export", "clear", "context"),
                    Prop("template", "string", "template: A0 ... A4 or the path of a template file (.vcm/.vcmx)"),
                    Prop("direction", "string", "view: top, front, back, left, right, down or current", false,
                        "top", "front", "back", "left", "right", "down", "current"),
                    Prop("scale", "string", "view: scale such as '1:20' (default: as chosen by VC)"),
                    Prop("x", "number", "view/dimensions: position on the sheet in mm"),
                    Prop("y", "number", "view/dimensions: position on the sheet in mm"),
                    Prop("view", "string", "dimensions: name of the view (default: the last created view)"),
                    Prop("force", "boolean", "dimensions: copy again even if the dimensions are already on the sheet"),
                    Prop("path", "string", "export: target file (.dwg or .dxf)"),
                    Prop("version", "string", "export: DWG version, e.g. AC1032 (2018, default), AC1027 (2013), AC1024 (2010)"),
                    Prop("context", "string", "context: configure (3D layout), drawing, program, process", false,
                        "configure", "drawing", "program", "process")),
                Handler = Drawing
            });
        }

        private static ToolResult Drawing(JObject a)
        {
            string action = (Str(a, "action", true) ?? "").ToLowerInvariant();
            IApplication app = App;
            ISimWorld drawing = DrawingWorldOf(app);
            switch (action)
            {
                case "status":
                    return ToolResult.FromJson(DrawingStatus(app));
                case "context":
                {
                    string ctx = (Str(a, "context", true) ?? "").ToLowerInvariant();
                    string id = ctx == "drawing" ? DrawingContextId : ctx == "program" ? "Teach" : ctx == "process" ? "Process" : "Configure";
                    IoC.Get<IApplicationContext>().SetContext(id);
                    return ToolResult.FromJson(new JObject { ["context"] = CurrentContext() });
                }
                case "template":
                {
                    string t = Str(a, "template", true);
                    string path = ResolveTemplate(t);
                    EnterDrawingContext();
                    bool merged;
                    ISimComponent[] loaded = app.LoadLayout(new Uri(path), new Vector3(0, 0, 0), out merged, drawing);
                    return ToolResult.FromJson(new JObject
                    {
                        ["template"] = path,
                        ["loaded"] = new JArray((loaded ?? new ISimComponent[0]).Select(c => c.Name)),
                        ["status"] = DrawingStatus(app)
                    });
                }
                case "view":
                {
                    EnterDrawingContext();
                    DrawingViewPoints dir = ParseViewPoint(Str(a, "direction") ?? "top");
                    var before = new HashSet<IntPtr>(Views(drawing).Select(v => v.Pointer));
                    IoC.Get<IDrawingViewGenerationAction>().CreateView(dir);
                    IDrawingView view = Views(drawing).LastOrDefault(v => !before.Contains(v.Pointer));
                    if (view == null)
                        throw new ArgumentException("VC created no view. Load a template first (action=template) and make sure the layout is not empty.");
                    string scale = Str(a, "scale");
                    if (!string.IsNullOrEmpty(scale)) view.Scale = scale;
                    double? x = Num(a, "x"), y = Num(a, "y");
                    if (x.HasValue || y.HasValue)
                    {
                        Matrix m = view.TransformationInWorld;
                        Vector3 p = m.GetP();
                        m.SetP(new Vector3(x ?? p.X, y ?? p.Y, p.Z));
                        view.TransformationInWorld = m;
                    }
                    view.Update();
                    return ToolResult.FromJson(new JObject { ["created"] = ViewInfo(view), ["status"] = DrawingStatus(app) });
                }
                case "dimensions":
                {
                    EnterDrawingContext();
                    IDrawingView view = FindView(drawing, Str(a, "view"));
                    Vector3 p = view.TransformationInWorld.GetP();
                    var at = new Vector3(Num(a, "x") ?? p.X, Num(a, "y") ?? p.Y, p.Z);
                    // VC does not measure the geometry itself: it copies the dimensions of the 3D layout (attached to
                    // components on both ends) whose components appear in the view, and drops those that are
                    // perpendicular to the view plane (zero length when projected).
                    // VC also does this by itself when a view is created; copies that already exist are named "<dimension>_drawing".
                    var inView = new HashSet<string>(view.Lines.Select(l => l.Name), StringComparer.Ordinal);
                    var onSheet = new HashSet<string>(drawing.LayoutItems.Select(i => i.Name), StringComparer.Ordinal);
                    var candidates = new JArray();
                    int missing = 0;
                    foreach (IDimension d in app.WorldManager.StaticSimWorld.LayoutItems.OfType<IDimension>())
                    {
                        if (d.Node1 == null || d.Node2 == null) continue;
                        bool visible = (inView.Contains(d.Node1.Name) || (d.Node1.Component != null && inView.Contains(d.Node1.Component.Name))) &&
                                       (inView.Contains(d.Node2.Name) || (d.Node2.Component != null && inView.Contains(d.Node2.Component.Name)));
                        bool copied = onSheet.Contains(d.Name + "_drawing");
                        if (visible && !copied) missing++;
                        candidates.Add(new JObject
                        {
                            ["name"] = d.Name, ["length_mm"] = R(d.Dimension), ["components_in_view"] = visible, ["already_on_sheet"] = copied
                        });
                    }
                    int added = 0;
                    if (missing > 0 || Bool(a, "force"))
                    {
                        int itemsBefore = drawing.LayoutItems.Count();
                        IoC.Get<IDrawingViewGenerationAction>().AddDimensions(view, at);
                        added = drawing.LayoutItems.Count() - itemsBefore;
                    }
                    var res = new JObject
                    {
                        ["view"] = view.Name, ["added"] = added, ["layout_dimensions"] = candidates, ["status"] = DrawingStatus(app)
                    };
                    if (added == 0)
                    {
                        res["note"] = candidates.Count == 0
                            ? "VC does not measure views itself: it copies the dimensions of the 3D layout onto the view. The layout has " +
                              "none. Create them with vc_annotations (action=dimension, from_component/to_component), then call this again."
                            : missing == 0 && candidates.OfType<JObject>().Any(c => (bool)c["already_on_sheet"])
                                ? "The layout dimensions are already on the sheet (VC copies them when a view is created)."
                                : "None of the layout dimensions could be placed. A dimension is copied only if both of its components are in " +
                                  "the view and it is not perpendicular to the view plane (a height does not show in a top view; use a front view).";
                    }
                    return ToolResult.FromJson(res);
                }
                case "bom":
                {
                    EnterDrawingContext();
                    IDrawingView[] views = Views(drawing).ToArray();
                    if (views.Length == 0) throw new ArgumentException("There are no drawing views; create one with action=view.");
                    IoC.Get<IBOMAction>().Create(views);
                    return ToolResult.FromJson(new JObject { ["views"] = new JArray(views.Select(v => v.Name)), ["status"] = DrawingStatus(app) });
                }
                case "export":
                    return ToolResult.FromJson(ExportDrawing(app, Str(a, "path", true), Str(a, "version")));
                case "clear":
                {
                    IActionItem item = IoC.Get<ICommandRegistry>().FindItem("ClearAllDrawings");
                    if (item == null) throw new ArgumentException("The command 'ClearAllDrawings' is not available.");
                    item.Execute();
                    return ToolResult.FromJson(DrawingStatus(app));
                }
                default:
                    throw new ArgumentException("Unknown action. Allowed: status, template, view, dimensions, bom, export, clear, context");
            }
        }

        /// <summary>The world that holds the drawing sheet, views and template.</summary>
        private static ISimWorld DrawingWorldOf(IApplication app)
        {
            return app.WorldManager.StaticDrawingWorld;
        }

        private static string CurrentContext()
        {
            try { return IoC.Get<IApplicationContext>().Current.Id; } catch (Exception) { return null; }
        }

        private static void EnterDrawingContext()
        {
            if (!string.Equals(CurrentContext(), DrawingContextId, StringComparison.OrdinalIgnoreCase))
                IoC.Get<IApplicationContext>().SetContext(DrawingContextId);
        }

        private static IEnumerable<IDrawingView> Views(ISimWorld drawing)
        {
            return drawing.LayoutItems.OfType<IDrawingView>();
        }

        private static IDrawingView FindView(ISimWorld drawing, string name)
        {
            List<IDrawingView> views = Views(drawing).ToList();
            if (views.Count == 0) throw new ArgumentException("There are no drawing views; create one with action=view.");
            if (string.IsNullOrEmpty(name)) return views.Last();
            IDrawingView v = views.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (v == null) throw new ArgumentException("View not found: " + name + ". Available: " + string.Join(", ", views.Select(x => x.Name)));
            return v;
        }

        private static JObject ViewInfo(IDrawingView v)
        {
            Vector3 p = v.TransformationInWorld.GetP();
            return new JObject
            {
                ["name"] = v.Name, ["scale"] = v.Scale, ["x_mm"] = R(p.X), ["y_mm"] = R(p.Y),
                ["width_mm"] = R(v.Width), ["height_mm"] = R(v.Height), ["annotations"] = v.Annotations.Count
            };
        }

        private static JObject DrawingStatus(IApplication app)
        {
            ISimWorld drawing = DrawingWorldOf(app);
            return new JObject
            {
                ["context"] = CurrentContext(),
                ["template_components"] = new JArray(drawing.Components.Select(c => c.Name)),
                ["views"] = new JArray(Views(drawing).Select(ViewInfo)),
                ["other_items"] = new JArray(drawing.LayoutItems.Where(i => !(i is IDrawingView)).Select(i => i.Name + " (" + i.GetType().Name + ")"))
            };
        }

        private static DrawingViewPoints ParseViewPoint(string s)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "top": return DrawingViewPoints.Top;
                case "down": case "bottom": return DrawingViewPoints.Down;
                case "front": return DrawingViewPoints.Front;
                case "back": return DrawingViewPoints.Back;
                case "left": return DrawingViewPoints.Left;
                case "right": return DrawingViewPoints.Right;
                case "current": case "camera": return DrawingViewPoints.Current;
                default: throw new ArgumentException("Unknown direction '" + s + "'. Allowed: top, front, back, left, right, down, current");
            }
        }

        /// <summary>A0 ... A4 refer to the templates in "My Templates\Drawings" (as the Drawing tab offers them).</summary>
        private static string ResolveTemplate(string t)
        {
            if (File.Exists(t)) return Path.GetFullPath(t);
            string folder = Path.Combine(IoC.Get<ICustomizationService>().MyTemplatesFolder, "Drawings");
            var candidates = new List<string>();
            if (Directory.Exists(folder)) candidates.AddRange(Directory.GetFiles(folder));
            string src = Path.Combine(Path.GetDirectoryName(typeof(VcTools).Assembly.Location) ?? "", "SrcTemplates", "Drawings");
            if (Directory.Exists(src)) candidates.AddRange(Directory.GetFiles(src));
            string key = t.Trim().ToLowerInvariant();
            string hit = candidates.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).ToLowerInvariant().EndsWith(key)) ??
                         candidates.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).ToLowerInvariant() == key);
            if (hit == null)
                throw new ArgumentException("Template not found: " + t + ". Available: " +
                                            string.Join(", ", candidates.Select(Path.GetFileNameWithoutExtension).Distinct()));
            return hit;
        }

        /// <summary>
        /// Writes the drawing to DWG/DXF with the RealDWG writer, as the Drawing tab's export does after its file dialog
        /// (RealDWG.RealDWGWriter: SetDrawingWord, SetSaveFormat, SetVersion, SetSelectAll, WriteFile).
        /// </summary>
        private static JObject ExportDrawing(IApplication app, string path, string version)
        {
            path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".dwg" && ext != ".dxf") throw new ArgumentException("The file must end in .dwg or .dxf.");
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            string dll = Path.Combine(Path.GetDirectoryName(typeof(VcTools).Assembly.Location) ?? "", "RealDWG", "RealDWG.dll");
            if (!File.Exists(dll)) throw new ArgumentException("The DWG writer of Visual Components was not found: " + dll);
            Assembly asm = Assembly.LoadFile(dll);
            Type writerType = asm.GetType("RealDWG.RealDWGWriter", true);
            object writer = Activator.CreateInstance(writerType);

            InvokeAdaptive(writer, "SetDrawingWord", app);
            InvokeAdaptive(writer, "SetSaveFormat", app, ext == ".dxf" ? VectorDrawingFormat.DXF : VectorDrawingFormat.DWG);
            if (ext == ".dwg")
                InvokeAdaptive(writer, "SetVersion", app, string.IsNullOrEmpty(version) ? DWGInternalVersion.AC1032.ToString() : version.ToUpperInvariant());
            InvokeAdaptive(writer, "SetSelectAll", app, false);
            if (File.Exists(path)) File.Delete(path);
            InvokeAdaptive(writer, "WriteFile", app, path);
            if (!File.Exists(path)) throw new InvalidOperationException("The DWG writer reported no error, but no file was written: " + path);
            return new JObject { ["file"] = path, ["bytes"] = new FileInfo(path).Length, ["format"] = ext.TrimStart('.') };
        }

        /// <summary>Calls a method of the writer by name, filling world/application parameters from the application.</summary>
        private static void InvokeAdaptive(object target, string name, IApplication app, params object[] values)
        {
            MethodInfo m = target.GetType().GetMethods().FirstOrDefault(x => x.Name == name);
            if (m == null) throw new InvalidOperationException("The DWG writer has no method " + name + ".");
            ParameterInfo[] ps = m.GetParameters();
            var args = new object[ps.Length];
            int next = 0;
            for (int i = 0; i < ps.Length; i++)
            {
                Type t = ps[i].ParameterType;
                if (typeof(ISimWorld).IsAssignableFrom(t)) args[i] = DrawingWorldOf(app);
                else if (typeof(IApplication).IsAssignableFrom(t)) args[i] = app;
                else if (next < values.Length)
                {
                    object v = values[next++];
                    args[i] = t.IsEnum && !(v.GetType().IsEnum && v.GetType() == t) ? Enum.Parse(t, v.ToString(), true)
                            : t == typeof(string) ? v.ToString() : v;
                }
                else args[i] = t.IsValueType ? Activator.CreateInstance(t) : null;
            }
            m.Invoke(target, args);
        }
    }
}
