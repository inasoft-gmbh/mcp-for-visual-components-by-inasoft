// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Caliburn.Micro;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// vc_export_animation: exports a simulation as an animated GLB for Blender (works in every VC edition; FBX export is
    /// licence dependent). Order (reset semantics: a reset restores the state of the last run start):
    ///   1. reset   2. dump geometry, create GLTF_Recorder (in the reset state)   3. start WITHOUT another reset, speed 20,
    ///   the recorder samples every frame after vcSimulation.update()   4. write the recording   5. reset, delete the recorder
    ///   (always, also after errors), save the initial state again   6. build the GLB outside the UI thread   7. check it.
    /// The call waits up to max_wait_s; longer exports continue as a job (action=status).
    /// </summary>
    public static partial class VcTools
    {
        private sealed class GltfJob
        {
            public string Id, State = "running", Phase = "prepare", Error;
            public double Target, Progress;
            public Stopwatch Watch = Stopwatch.StartNew();
            public JObject Args, Result;
            public volatile bool StopRequested;
            public readonly JObject Times = new JObject();
        }

        private static GltfJob gltfJob;
        private static readonly object GltfSync = new object();

        internal static bool GltfJobRunning
        {
            get { lock (GltfSync) return gltfJob != null && gltfJob.State == "running"; }
        }

        private static void AddGltfTools(List<McpTool> tools)
        {
            tools.Add(new McpTool
            {
                Name = "vc_export_animation",
                Description =
                    "Exports the simulation from t=0 as an ANIMATED GLB (glTF) for Blender - works in every VC edition (VC's FBX " +
                    "export needs another licence). Resets, dumps the geometry, records every frame in the simulation (joint moves " +
                    "by srv.move, components moved by scripts, visibility, components created/removed during the run, optional " +
                    "geometry variants of a property such as 'LED Color', optional VC camera, lights from components with property " +
                    "GLTF_LIGHT/BLENDER_OBJECT_TYPE), resets again and leaves the layout unchanged (not saved). Then builds and " +
                    "checks the GLB and writes <name>_Blender_Setup.py. Waits up to max_wait_s (default 100); longer exports " +
                    "continue: action=status. action=check validates a GLB, action=preview renders one at time_s to a PNG.",
                InputSchema = Schema(
                    Prop("action", "string", "start (default) | status | stop | check | preview", false, "start", "start", "status", "stop", "check", "preview"),
                    Prop("path", "string", "Target .glb (start); GLB to check or preview (check/preview)"),
                    Prop("duration_s", "number", "start: simulation time from 0 to record"),
                    Prop("fps", "number", "start: frames per second (default 25)"),
                    Prop("start_s", "number", "start: only this part into the GLB (recording still from 0); the GLB starts at 0 s"),
                    Prop("components", "array", "start: only these components (default: all; never visible ones are left out)"),
                    Prop("dynamic_components", "boolean", "start: record components created during the run (default true without components)"),
                    Prop("led_property", "string", "start: property whose values switch geometry variants (e.g. LED Color), on every component that has it"),
                    Prop("led_values", "array", "start: values to capture (default: the property's step values)"),
                    Prop("variants", "array", "start: general form [{component, property, values}]"),
                    Prop("record_camera", "boolean", "start: active VC camera as glTF camera VC_Kamera"),
                    Prop("material_table", "string", "start: CSV material;metallic;roughness;opacity;emissive (priority over the name rule)"),
                    Prop("write_material_table", "boolean", "start: write <name>_materials.csv with all used materials and the rule values"),
                    Prop("speed_factor", "number", "start: simulation speed during the recording (default 20)"),
                    Prop("keep_work", "boolean", "start: keep the intermediate files (<name>_work)"),
                    Prop("blender_script", "boolean", "start: also write <name>_Blender_Setup.py (default true)"),
                    Prop("max_wait_s", "integer", "start: seconds to wait for the result (default 100, max 110)"),
                    Prop("time_s", "number", "preview: time in the animation"),
                    Prop("png", "string", "preview: output PNG (default next to the GLB)"),
                    Prop("use_camera", "boolean", "preview: view from VC_Kamera if the GLB has it (default: isometric)")),
                Background = GltfTool
            });
        }

        private static ToolResult GltfTool(JObject a, int timeout)
        {
            string action = (Str(a, "action") ?? "start").ToLowerInvariant();
            switch (action)
            {
                case "status":
                case "stop":
                {
                    GltfJob job;
                    lock (GltfSync) job = gltfJob;
                    if (job == null) return ToolResult.FromText("No export has been started in this VC session.");
                    if (action == "stop" && job.State == "running") job.StopRequested = true;
                    return ToolResult.FromJson(GltfJobStatus(job));
                }
                case "check":
                {
                    string path = FullPath(Str(a, "path", true));
                    var summary = new JObject { ["path"] = path, ["size_mb"] = Math.Round(new FileInfo(path).Length / 1048576.0, 2) };
                    List<string> errors = GltfFile.Load(path).Check(summary);
                    summary["errors"] = errors.Count == 0 ? (JToken)"none" : new JArray(errors);
                    return ToolResult.FromJson(summary, errors.Count > 0);
                }
                case "preview":
                {
                    string path = FullPath(Str(a, "path", true));
                    double time = Num(a, "time_s") ?? 0;
                    string png = Str(a, "png");
                    png = string.IsNullOrEmpty(png) ? Path.ChangeExtension(path, null) + "_preview_" + time.ToString("0.##", CultureInfo.InvariantCulture) + "s.png" : FullPath(png);
                    var sw = Stopwatch.StartNew();
                    GltfFile.Load(path).Preview(time, png, 1280, 720, Bool(a, "use_camera"));
                    return ToolResult.FromJson(new JObject { ["png"] = png, ["time_s"] = time, ["render_s"] = Math.Round(sw.Elapsed.TotalSeconds, 1),
                        ["note"] = "Simple flat-shaded software preview (no textures, no transparency) to compare with vc_screenshot at the same simulation time." });
                }
                case "start":
                    return GltfStart(a, timeout);
                default:
                    throw new ArgumentException("Unknown action. Allowed: start, status, stop, check, preview.");
            }
        }

        private static string FullPath(string p)
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(p));
        }

        private static JObject GltfJobStatus(GltfJob job)
        {
            var o = new JObject { ["job"] = job.Id, ["state"] = job.State, ["phase"] = job.Phase, ["elapsed_s"] = Math.Round(job.Watch.Elapsed.TotalSeconds, 1) };
            if (job.State == "running")
            {
                if (job.Phase == "simulate") o["progress"] = Math.Round(job.Progress, 3);
                o["note"] = "Ask again with action=status (every 10-30 s). Do not change the layout meanwhile.";
            }
            if (job.Error != null) o["error"] = job.Error;
            if (job.Result != null) o["result"] = job.Result;
            return o;
        }

        private static ToolResult GltfStart(JObject a, int timeout)
        {
            string path = Str(a, "path", true);
            if (!path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("path must end with .glb.");
            double duration = Num(a, "duration_s") ?? throw new ArgumentException("duration_s is required (simulation time from 0).");
            if (duration <= 0) throw new ArgumentException("duration_s must be > 0.");
            double fps = Num(a, "fps") ?? 25;
            if (fps < 1 || fps > 120) throw new ArgumentException("fps must be between 1 and 120.");
            if ((Num(a, "start_s") ?? 0) >= duration) throw new ArgumentException("start_s must be smaller than duration_s.");
            string table = Str(a, "material_table");
            if (!string.IsNullOrEmpty(table) && !File.Exists(FullPath(table))) throw new ArgumentException("material_table not found: " + FullPath(table));
            lock (GltfSync)
            {
                if (gltfJob != null && gltfJob.State == "running")
                    throw new ArgumentException("An export is running (" + gltfJob.Id + ", phase " + gltfJob.Phase + "); vc_export_animation action=status or action=stop.");
            }
            lock (BackgroundSync)
            {
                if (backgroundRun != null && backgroundRun.State == "running")
                    throw new ArgumentException("A background simulation run is active (" + backgroundRun.Id + "); wait for it or stop it first.");
            }
            var job = new GltfJob { Id = "gltf-" + DateTime.Now.ToString("HHmmss"), Args = (JObject)a.DeepClone(), Target = duration + 0.5 };
            job.Args["path"] = FullPath(path);
            lock (GltfSync) gltfJob = job;
            var thread = new Thread(() => RunGltfJob(job)) { IsBackground = true, Name = "VcMcp glTF export" };
            thread.Start();

            int wait = Math.Max(1, Math.Min(MaxBlockingWait - 10, (int)(Num(a, "max_wait_s") ?? 100)));
            ToolProgress progress = ToolProgress.Current;
            var sw = Stopwatch.StartNew();
            while (job.State == "running" && sw.Elapsed.TotalSeconds < wait)
            {
                Thread.Sleep(250);
                double frac = job.Phase == "prepare" ? 0.05 : job.Phase == "simulate" ? 0.05 + 0.6 * job.Progress : job.Phase == "finish" ? 0.7 : 0.8;
                progress.Report(Math.Round(frac * 100), 100, "glTF export: " + job.Phase);
            }
            JObject st = GltfJobStatus(job);
            if (job.State == "running")
                st["note"] = "The export continues in Visual Components (phase " + job.Phase + "). Ask vc_export_animation action=status " +
                             "every 10-30 s; do not change the layout meanwhile.";
            return ToolResult.FromJson(st, job.State == "failed");
        }

        private static void RunGltfJob(GltfJob job)
        {
            JObject a = job.Args;
            string glb = (string)a["path"];
            string baseName = Path.Combine(Path.GetDirectoryName(glb), Path.GetFileNameWithoutExtension(glb));
            bool keep = Bool(a, "keep_work");
            string work = keep ? baseName + "_work" : Path.Combine(Path.GetTempPath(), "VcMcp", job.Id + "_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            var result = new JObject();
            var warnings = new List<string>();
            double fps = Num(a, "fps") ?? 25;
            double speed = Math.Max(0.01, Math.Min(1000, Num(a, "speed_factor") ?? 20));
            double fov = 35;
            bool recorderCreated = false, layoutWasModified = false;
            double previousSpeed = 1;
            var phase = Stopwatch.StartNew();
            try
            {
                Directory.CreateDirectory(work);
                // 1-3: reset, dump, recorder, start without another reset
                JToken prep = VcDispatcher.Invoke(() =>
                {
                    ISimulationService sim = IoC.Get<ISimulationService>();
                    layoutWasModified = App.LayoutModified;
                    ResetSimulationIfNeeded();
                    try
                    {
                        ICamera cam = App.ActiveWindow?.Camera ?? App.MainWindow?.Camera;
                        if (cam != null)
                        {
                            double f = cam.FieldOfViewY;
                            if (f > 0) fov = f < 3.2 ? f * 180 / Math.PI : f;
                        }
                    }
                    catch (Exception) { }
                    var args = new JObject
                    {
                        ["work"] = work, ["fps"] = fps, ["duration_s"] = Num(a, "duration_s"), ["components"] = a["components"],
                        ["led_property"] = a["led_property"], ["led_values"] = a["led_values"], ["variants"] = a["variants"],
                        ["record_camera"] = Bool(a, "record_camera")
                    };
                    if (a["dynamic_components"] != null) args["dynamic_components"] = a["dynamic_components"];
                    recorderCreated = true;
                    JToken r = PythonRunner.Call("gltf_prepare", args);
                    previousSpeed = sim.SpeedFactor;
                    sim.SpeedFactor = speed;
                    StatusBarStart("MCP: glTF export, recording to t=" + Seconds(job.Target) + " s");
                    StartSimulation(job.Target);
                    return r;
                }, 900);
                job.Times["dump_s"] = Math.Round(phase.Elapsed.TotalSeconds, 1);
                // the recorder's warnings come with the recording (rec.json), not twice
                result["triangles_dumped"] = prep["triangles"];

                // 4: wait for the run
                job.Phase = "simulate";
                phase.Restart();
                string stopReason = null;
                while (stopReason == null)
                {
                    Thread.Sleep(300);
                    VcDispatcher.Invoke(() =>
                    {
                        ISimulationService sim = IoC.Get<ISimulationService>();
                        double t = App.Simulation.Elapsed;
                        job.Progress = Math.Max(0, Math.Min(1, t / job.Target));
                        StatusBarProgress(job.Progress);
                        if (t >= job.Target - 0.05) stopReason = "done";
                        else if (job.StopRequested) stopReason = "Stopped with action=stop at t=" + R(t) + " s";
                        else if (!sim.IsSimulationRunning && phase.Elapsed.TotalSeconds > 2)
                            stopReason = "The simulation stopped at t=" + R(t) + " s (paused in VC, Halt statement or error)";
                        return true;
                    }, 60);
                }
                job.Times["simulate_s"] = Math.Round(phase.Elapsed.TotalSeconds, 1);
                if (stopReason != "done") warnings.Add(stopReason + "; the GLB covers the time recorded until then.");

                // 5: write the recording, reset, remove the recorder
                job.Phase = "finish";
                phase.Restart();
                JToken fin = VcDispatcher.Invoke(() =>
                {
                    ISimulationService sim = IoC.Get<ISimulationService>();
                    if (sim.IsSimulationRunning) sim.PauseSimulation();
                    JToken r = PythonRunner.Call("gltf_finish", new JObject());
                    return r;
                }, 300);
                result["recording"] = fin;
                job.Times["write_s"] = Math.Round(phase.Elapsed.TotalSeconds, 1);
            }
            catch (Exception ex)
            {
                job.Error = ex.Message;
            }
            finally
            {
                // always: reset (the recorder was created in the reset state, deleting it at t > 0 would bring it back with the
                // next reset), delete the recorder, save the initial state again, restore speed and the modified flag
                try
                {
                    VcDispatcher.Invoke(() =>
                    {
                        ISimulationService sim = IoC.Get<ISimulationService>();
                        if (sim.IsSimulationRunning) sim.PauseSimulation();
                        sim.SpeedFactor = previousSpeed;
                        App.Simulation.RunTime = App.Simulation.Elapsed + 86400;
                        StatusBarDone();
                        if (recorderCreated)
                        {
                            if (App.Simulation.Elapsed > 0) sim.ResetSimulation();
                            RepairScriptScheduler();
                            // the modified flag as before: the export changes nothing in the layout
                            JToken c = PythonRunner.Call("gltf_cleanup", new JObject { ["layout_modified"] = layoutWasModified });
                            if (App.Simulation.Elapsed <= 0) sim.SaveSimulationState();
                            result["recorder_removed"] = (int?)c["removed"] > 0;
                        }
                        return true;
                    }, 120);
                }
                catch (Exception ex)
                {
                    warnings.Add("Cleanup after the recording failed: " + ex.Message + " - check for a component GLTF_Recorder.");
                }
            }
            if (job.Error != null)
            {
                job.State = "failed";
                job.Phase = "failed";
                job.Result = new JObject { ["warnings"] = new JArray(warnings) };
                if (!keep) TryDeleteDir(work);
                return;
            }

            // 6-7: build and check outside the UI thread
            try
            {
                job.Phase = "build";
                phase.Restart();
                var b = new GltfBuilder { WorkDir = work, OutPath = glb, StartS = Num(a, "start_s") ?? 0, CameraFovDeg = fov };
                string table = Str(a, "material_table");
                if (!string.IsNullOrEmpty(table)) b.MaterialTable = GltfBuilder.ReadMaterialTable(FullPath(table));
                if (Bool(a, "write_material_table")) b.MaterialTableTemplate = baseName + "_materials.csv";
                b.Build();
                job.Times["build_s"] = Math.Round(phase.Elapsed.TotalSeconds, 1);
                warnings.AddRange(b.Warnings);
                job.Phase = "check";
                phase.Restart();
                var summary = new JObject();
                List<string> errors = GltfFile.Load(glb).Check(summary);
                job.Times["check_s"] = Math.Round(phase.Elapsed.TotalSeconds, 1);

                result["path"] = glb;
                result["size_mb"] = Math.Round(new FileInfo(glb).Length / 1048576.0, 2);
                result["frames"] = b.Frames;
                result["fps"] = fps;
                result["duration_s"] = Math.Round((b.Frames - 1) / fps, 3);
                if ((Num(a, "start_s") ?? 0) > 0) result["start_s"] = Num(a, "start_s");
                result["objects"] = b.Objects;
                if (b.DynamicObjects > 0) result["objects_appearing_later"] = b.DynamicObjects;
                if (b.Lights > 0) result["lights"] = b.Lights;
                result["channels"] = b.Channels;
                result["triangles"] = b.Triangles;
                result["check_errors"] = errors.Count == 0 ? (JToken)"none" : new JArray(errors);
                if (b.MaterialTableTemplate != null) result["material_table_template"] = b.MaterialTableTemplate;
                if (!(a["blender_script"] != null && a["blender_script"].Type == JTokenType.Boolean && !(bool)a["blender_script"]))
                {
                    string script = baseName + "_Blender_Setup.py";
                    File.WriteAllText(script, BlenderScript(glb, fps), new UTF8Encoding(false));
                    result["blender_script"] = script;
                }
                if (keep) result["work_dir"] = work;
                else TryDeleteDir(work);
                if (b.Notes.Count > 0) result["notes"] = new JArray(b.Notes);
                result["warnings"] = new JArray(warnings);
                job.Times["total_s"] = Math.Round(job.Watch.Elapsed.TotalSeconds, 1);
                result["times"] = job.Times;
                result["blender"] = "Before importing set the scene fps to " + fps.ToString(CultureInfo.InvariantCulture) + " (the importer converts " +
                                    "seconds to frames of the scene); the setup script does this and sets the frame range. Hidden parts have scale 0.";
                job.Result = result;
                job.State = errors.Count == 0 ? "finished" : "finished_with_errors";
                job.Phase = "done";
            }
            catch (Exception ex)
            {
                job.Error = "Building the GLB failed: " + ex.Message;
                result["warnings"] = new JArray(warnings);
                job.Result = result;
                job.State = "failed";
                job.Phase = "failed";
                if (!keep) TryDeleteDir(work);
            }
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
        }

        /// <summary>Blender script: fps before the import, import, frame range from the actions, camera and light if missing.</summary>
        private static string BlenderScript(string glb, double fps)
        {
            string f = fps.ToString(CultureInfo.InvariantCulture);
            return
"# Blender setup for " + Path.GetFileName(glb) + " (written by vc_export_animation)\n" +
"# Run in Blender: Scripting > Open > Run Script. Imports the GLB with the right fps and frame range.\n" +
"import bpy, math, os\n" +
"\n" +
"GLB = r\"" + glb + "\"\n" +
"FPS = " + f + "\n" +
"\n" +
"scene = bpy.context.scene\n" +
"# the glTF importer converts seconds to frames of the scene: set the fps BEFORE importing\n" +
"scene.render.fps = int(round(FPS))\n" +
"scene.render.fps_base = scene.render.fps / FPS\n" +
"before = set(bpy.data.objects)\n" +
"bpy.ops.import_scene.gltf(filepath=GLB)\n" +
"new = [o for o in bpy.data.objects if o not in before]\n" +
"\n" +
"# the importer does not set the frame range: take it from the imported actions\n" +
"start, end = None, None\n" +
"for act in bpy.data.actions:\n" +
"    try:\n" +
"        s, e = act.frame_range\n" +
"    except Exception:\n" +
"        continue\n" +
"    start = s if start is None else min(start, s)\n" +
"    end = e if end is None else max(end, e)\n" +
"if start is not None:\n" +
"    scene.frame_start = int(math.floor(start))\n" +
"    scene.frame_end = int(math.ceil(end))\n" +
"\n" +
"# camera: VC_Kamera from the export if present, else one that looks at the whole scene\n" +
"cams = [o for o in new if o.type == 'CAMERA']\n" +
"if cams:\n" +
"    scene.camera = cams[0]\n" +
"elif scene.camera is None:\n" +
"    pts = [o.matrix_world.translation for o in new if o.type == 'MESH']\n" +
"    if pts:\n" +
"        lo = [min(p[i] for p in pts) for i in range(3)]\n" +
"        hi = [max(p[i] for p in pts) for i in range(3)]\n" +
"        ctr = [(lo[i] + hi[i]) / 2 for i in range(3)]\n" +
"        size = max(hi[i] - lo[i] for i in range(3)) or 5.0\n" +
"    else:\n" +
"        ctr, size = [0, 0, 0], 5.0\n" +
"    cam_data = bpy.data.cameras.new('Kamera')\n" +
"    cam = bpy.data.objects.new('Kamera', cam_data)\n" +
"    scene.collection.objects.link(cam)\n" +
"    cam.location = (ctr[0] - 1.2 * size, ctr[1] - 1.6 * size, ctr[2] + 1.0 * size)\n" +
"    target = bpy.data.objects.new('Kamera_Ziel', None)\n" +
"    target.location = ctr\n" +
"    scene.collection.objects.link(target)\n" +
"    con = cam.constraints.new('TRACK_TO')\n" +
"    con.target = target\n" +
"    con.track_axis = 'TRACK_NEGATIVE_Z'\n" +
"    con.up_axis = 'UP_Y'\n" +
"    scene.camera = cam\n" +
"\n" +
"# light: a sun if the export brought none\n" +
"if not any(o.type == 'LIGHT' for o in scene.objects):\n" +
"    sun_data = bpy.data.lights.new('Sonne', type='SUN')\n" +
"    sun_data.energy = 3.0\n" +
"    sun = bpy.data.objects.new('Sonne', sun_data)\n" +
"    sun.rotation_euler = (math.radians(50), 0, math.radians(30))\n" +
"    scene.collection.objects.link(sun)\n" +
"\n" +
"scene.frame_set(scene.frame_start)\n" +
"print('Imported %d objects, frames %d-%d at %g fps' % (len(new), scene.frame_start, scene.frame_end, FPS))\n";
        }
    }
}
