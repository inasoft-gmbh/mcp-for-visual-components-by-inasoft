// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VcMcp
{
    /// <summary>
    /// Builds an animated GLB from the files written by the recorder in vcmcp_lib.py (gltf_prepare / gltf_finish):
    /// rec.json (materials, meshes, tracks, variants, camera), geo.bin (points in node coordinates, mm; indices;
    /// texture coordinates) and rec.bin (per track a world matrix and a visibility byte per frame).
    /// Conversion: VC mm, Z up -> glTF m, Y up: p' = 0.001 * RC * p with RC = [[1,0,0],[0,0,1],[0,-1,0]].
    /// Flat hierarchy: one glTF node per VC node with geometry, animated in world coordinates.
    /// Runs outside the UI thread (no VC calls).
    /// </summary>
    internal sealed class GltfBuilder
    {
        public string WorkDir, OutPath;
        public double StartS;
        public double CameraFovDeg = 35;
        public Dictionary<string, double[]> MaterialTable;   // name -> metallic, roughness, opacity, emissive (NaN = not given)
        public string MaterialTableTemplate;                 // write a template of the material table here

        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Notes = new List<string>();
        public int Objects, Channels, Triangles, Frames, Lights, FlatFallbacks, DynamicObjects;

        private JObject meta;
        private byte[] geo, rec;
        private readonly MemoryStream bin = new MemoryStream();
        private readonly JArray accessors = new JArray(), bufferViews = new JArray(), meshes = new JArray(), materials = new JArray(),
            nodes = new JArray(), images = new JArray(), textures = new JArray(), samplers = new JArray(), animSamplers = new JArray(),
            animChannels = new JArray(), lights = new JArray(), cameras = new JArray();
        private readonly Dictionary<string, int> materialIndex = new Dictionary<string, int>();
        private readonly Dictionary<int, int> meshIndex = new Dictionary<int, int>();
        private double fps;
        private int firstFrame, lastFrame;

        public void Build()
        {
            meta = JObject.Parse(File.ReadAllText(Path.Combine(WorkDir, "rec.json"), Encoding.UTF8));
            geo = File.ReadAllBytes(Path.Combine(WorkDir, "geo.bin"));
            rec = File.ReadAllBytes(Path.Combine(WorkDir, "rec.bin"));
            fps = (double)meta["fps"];
            int frames = (int)meta["frames"];
            if (frames < 1) throw new InvalidOperationException("The recording has no frames (did the simulation run?).");
            foreach (JToken w in meta["warnings"] as JArray ?? new JArray()) Warnings.Add((string)w);
            firstFrame = Math.Max(0, (int)Math.Ceiling(StartS * fps - 1e-6));
            lastFrame = frames - 1;
            if (firstFrame > lastFrame) throw new ArgumentException("start_s lies after the end of the recording.");
            Frames = lastFrame - firstFrame + 1;
            if (MaterialTableTemplate != null) WriteMaterialTemplate();

            var variantRecs = new List<byte[]>();
            var variantValues = new List<JArray>();
            foreach (JObject v in meta["variants"] as JArray ?? new JArray())
            {
                int off = (int)v["rec"], cnt = (int)v["count"];
                var b = new byte[cnt];
                Array.Copy(rec, off, b, 0, cnt);
                variantRecs.Add(b);
                variantValues.Add((JArray)v["values"]);
            }

            foreach (JObject t in meta["tracks"])
            {
                int start = (int)t["start"], count = (int)t["count"];
                long mOff = (long)t["m"], vOff = (long)t["v"];
                // pose and visibility per exported frame (before the track starts or after it ends: first/last pose, hidden)
                int n = Frames;
                var pos = new double[n][];
                var rot = new double[n][];
                var vis = new bool[n];
                double[] prevQ = null;
                for (int i = 0; i < n; i++)
                {
                    int f = firstFrame + i;
                    int k = Math.Max(0, Math.Min(count - 1, f - start));
                    bool inside = f >= start && f < start + count;
                    double[] m = ReadMatrix(mOff + (long)k * 48);
                    double[] q, p;
                    ToGltf(m, out q, out p);
                    if (prevQ != null && Dot(q, prevQ) < 0) for (int j = 0; j < 4; j++) q[j] = -q[j];
                    prevQ = q;
                    pos[i] = p;
                    rot[i] = q;
                    vis[i] = inside && rec[vOff + k] != 0;
                }
                if (start > firstFrame) DynamicObjects++;
                string key = (string)t["key"];
                if (t["light"] != null)
                {
                    if (!vis.Any(x => x)) continue;
                    AddLight(t, key, pos, rot, vis);
                    continue;
                }
                JToken meshTok = t["mesh"];
                if (meshTok != null && meshTok.Type != JTokenType.Null && vis.Any(x => x))
                    AddNode(key, (int)meshTok, pos, rot, vis);
                JObject vmap = t["variants"] as JObject;
                if (vmap != null && vmap.Count > 0)
                {
                    int spec = (int?)t["variant_spec"] ?? -1;
                    foreach (JProperty vp in vmap.Properties())
                    {
                        int vi = int.Parse(vp.Name, CultureInfo.InvariantCulture);
                        var vvis = new bool[n];
                        for (int i = 0; i < n; i++)
                        {
                            int f = firstFrame + i;
                            vvis[i] = vis[i] && spec >= 0 && f < variantRecs[spec].Length && variantRecs[spec][f] == vi;
                        }
                        string value = spec >= 0 ? (string)variantValues[spec][vi] : vp.Name;
                        string node = (string)t["node"];
                        string vkey = (string)t["comp"] + "|" + (string.IsNullOrEmpty(node) ? "" : node + "|") + "LED_" + value;
                        if (!vvis.Any(x => x)) { Notes.Add(vkey + " is never shown in the exported time range."); continue; }
                        AddNode(vkey, (int)vp.Value, pos, rot, vvis);
                    }
                }
            }
            if (meta["camera"] != null && meta["camera"].Type == JTokenType.Object) AddCamera((JObject)meta["camera"]);
            if (FlatFallbacks > 0) Warnings.Add(FlatFallbacks + " degenerate triangle corner(s) got a substitute normal (flat).");
            WriteGlb();
        }

        // ---------------------------------------------------------------- matrices

        private double[] ReadMatrix(long off)
        {
            var m = new double[12];
            for (int i = 0; i < 12; i++) m[i] = BitConverter.ToSingle(rec, (int)(off + i * 4));
            return m;   // N(3), O(3), A(3), P(3): columns of the rotation and the translation
        }

        /// <summary>VC world matrix -> glTF rotation (quaternion xyzw) and translation (m).</summary>
        internal static void ToGltf(double[] m, out double[] q, out double[] t)
        {
            // R columns N, O, A; R' = RC R RC^T with RC (x, y, z) -> (x, z, -y)
            var r = new double[3, 3];
            for (int c = 0; c < 3; c++)
            {
                double x = m[c * 3], y = m[c * 3 + 1], z = m[c * 3 + 2];
                // column c of RC*R
                r[0, c] = x; r[1, c] = z; r[2, c] = -y;
            }
            // (RC R) RC^T: column mapping x'->x, y'->-z, z'->y of the original columns
            var rr = new double[3, 3];
            for (int i = 0; i < 3; i++)
            {
                rr[i, 0] = r[i, 0];
                rr[i, 1] = r[i, 2];
                rr[i, 2] = -r[i, 1];
            }
            Orthonormalize(rr);
            q = MatToQuat(rr);
            t = new[] { 0.001 * m[9], 0.001 * m[11], -0.001 * m[10] };
        }

        /// <summary>Gram-Schmidt on the columns (VC matrices are orthonormal up to float noise; removes scale).</summary>
        internal static void Orthonormalize(double[,] r)
        {
            double[] x = { r[0, 0], r[1, 0], r[2, 0] }, y = { r[0, 1], r[1, 1], r[2, 1] };
            Normalize(x);
            double d = x[0] * y[0] + x[1] * y[1] + x[2] * y[2];
            for (int i = 0; i < 3; i++) y[i] -= d * x[i];
            Normalize(y);
            double[] z = Cross(x, y);
            for (int i = 0; i < 3; i++) { r[i, 0] = x[i]; r[i, 1] = y[i]; r[i, 2] = z[i]; }
        }

        internal static double[] MatToQuat(double[,] m)
        {
            double tr = m[0, 0] + m[1, 1] + m[2, 2], x, y, z, w;
            if (tr > 0)
            {
                double s = Math.Sqrt(tr + 1.0) * 2;
                w = 0.25 * s; x = (m[2, 1] - m[1, 2]) / s; y = (m[0, 2] - m[2, 0]) / s; z = (m[1, 0] - m[0, 1]) / s;
            }
            else if (m[0, 0] > m[1, 1] && m[0, 0] > m[2, 2])
            {
                double s = Math.Sqrt(1.0 + m[0, 0] - m[1, 1] - m[2, 2]) * 2;
                w = (m[2, 1] - m[1, 2]) / s; x = 0.25 * s; y = (m[0, 1] + m[1, 0]) / s; z = (m[0, 2] + m[2, 0]) / s;
            }
            else if (m[1, 1] > m[2, 2])
            {
                double s = Math.Sqrt(1.0 + m[1, 1] - m[0, 0] - m[2, 2]) * 2;
                w = (m[0, 2] - m[2, 0]) / s; x = (m[0, 1] + m[1, 0]) / s; y = 0.25 * s; z = (m[1, 2] + m[2, 1]) / s;
            }
            else
            {
                double s = Math.Sqrt(1.0 + m[2, 2] - m[0, 0] - m[1, 1]) * 2;
                w = (m[1, 0] - m[0, 1]) / s; x = (m[0, 2] + m[2, 0]) / s; y = (m[1, 2] + m[2, 1]) / s; z = 0.25 * s;
            }
            double n = Math.Sqrt(x * x + y * y + z * z + w * w);
            return new[] { x / n, y / n, z / n, w / n };
        }

        internal static double[] QuatMul(double[] a, double[] b)
        {
            return new[]
            {
                a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1],
                a[3] * b[1] - a[0] * b[2] + a[1] * b[3] + a[2] * b[0],
                a[3] * b[2] + a[0] * b[1] - a[1] * b[0] + a[2] * b[3],
                a[3] * b[3] - a[0] * b[0] - a[1] * b[1] - a[2] * b[2]
            };
        }

        private static double Dot(double[] a, double[] b) { double s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }
        private static double[] Cross(double[] a, double[] b) { return new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] }; }
        private static void Normalize(double[] v) { double l = Math.Sqrt(Dot(v, v)); if (l > 1e-12) for (int i = 0; i < v.Length; i++) v[i] /= l; }

        // ---------------------------------------------------------------- nodes and animation

        private void AddNode(string name, int meshId, double[][] pos, double[][] rot, bool[] vis)
        {
            int mesh = GetMesh(meshId);
            var node = new JObject { ["name"] = name, ["mesh"] = mesh };
            int idx = nodes.Count;
            nodes.Add(node);
            Objects++;
            Animate(node, idx, pos, rot, vis);
        }

        /// <summary>Static TRS in the node, channels only for what changes (only frames with a change plus their neighbours).</summary>
        private void Animate(JObject node, int idx, double[][] pos, double[][] rot, bool[] vis)
        {
            int n = pos.Length;
            int first = Array.IndexOf(vis, true);
            node["translation"] = Vec(pos[Math.Max(0, first)]);
            node["rotation"] = Vec(rot[Math.Max(0, first)]);
            List<int> tk = Changes(pos, 1e-6), rk = Changes(rot, 1e-7);
            if (tk != null) AddChannel(idx, "translation", tk, pos, "LINEAR");
            if (rk != null) AddChannel(idx, "rotation", rk, rot, "LINEAR");
            bool allVisible = vis.All(x => x);
            if (!allVisible)
            {
                var scale = new double[n][];
                var keys = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    scale[i] = vis[i] ? new double[] { 1, 1, 1 } : new double[] { 0, 0, 0 };
                    if (i == 0 || vis[i] != vis[i - 1]) keys.Add(i);
                }
                if (!vis[0]) node["scale"] = new JArray(0, 0, 0);
                AddChannel(idx, "scale", keys, scale, "STEP");
            }
        }

        /// <summary>Frames to key: first, last, and every frame that differs from its predecessor or successor. Null if constant.</summary>
        private static List<int> Changes(double[][] v, double tol)
        {
            int n = v.Length;
            var diff = new bool[n];
            bool any = false;
            for (int i = 1; i < n; i++)
            {
                for (int j = 0; j < v[i].Length; j++)
                    if (Math.Abs(v[i][j] - v[i - 1][j]) > tol) { diff[i] = true; any = true; break; }
            }
            if (!any) return null;
            var keys = new List<int>();
            for (int i = 0; i < n; i++)
                if (i == 0 || i == n - 1 || diff[i] || diff[i + 1]) keys.Add(i);
            return keys;
        }

        private void AddChannel(int node, string path, List<int> keys, double[][] values, string interpolation)
        {
            // own time accessor per sampler, with min/max (required for animation inputs)
            var times = new float[keys.Count];
            for (int i = 0; i < keys.Count; i++) times[i] = (float)(keys[i] / fps);
            int input = AddAccessor(times, 1, "SCALAR", true, null);
            int comps = values[0].Length;
            var data = new float[keys.Count * comps];
            for (int i = 0; i < keys.Count; i++)
                for (int j = 0; j < comps; j++) data[i * comps + j] = (float)values[keys[i]][j];
            int output = AddAccessor(data, comps, comps == 4 ? "VEC4" : "VEC3", false, null);
            animSamplers.Add(new JObject { ["input"] = input, ["output"] = output, ["interpolation"] = interpolation });
            animChannels.Add(new JObject { ["sampler"] = animSamplers.Count - 1, ["target"] = new JObject { ["node"] = node, ["path"] = path } });
            Channels++;
        }

        private static JArray Vec(double[] v) { return new JArray(v.Select(x => (object)Math.Round(x, 7)).ToArray()); }

        // ---------------------------------------------------------------- camera and lights

        private void AddCamera(JObject cam)
        {
            int off = (int)cam["offset"], count = (int)cam["count"];
            int n = Frames;
            var pos = new double[n][];
            var rot = new double[n][];
            double[] prev = null;
            for (int i = 0; i < n; i++)
            {
                int k = Math.Min(count - 1, firstFrame + i);
                var v = new double[6];
                for (int j = 0; j < 6; j++) v[j] = BitConverter.ToSingle(rec, off + (k * 6 + j) * 4);
                double[] eye = { 0.001 * v[0], 0.001 * v[2], -0.001 * v[1] }, coi = { 0.001 * v[3], 0.001 * v[5], -0.001 * v[4] };
                double[] zf = { eye[0] - coi[0], eye[1] - coi[1], eye[2] - coi[2] };   // camera looks along -Z
                Normalize(zf);
                double[] up = { 0, 1, 0 };
                double[] x = Cross(up, zf);
                if (Math.Sqrt(Dot(x, x)) < 1e-6) x = new double[] { 1, 0, 0 };   // looking straight down or up
                Normalize(x);
                double[] y = Cross(zf, x);
                var m = new double[3, 3];
                for (int r = 0; r < 3; r++) { m[r, 0] = x[r]; m[r, 1] = y[r]; m[r, 2] = zf[r]; }
                double[] q = MatToQuat(m);
                if (prev != null && Dot(q, prev) < 0) for (int j = 0; j < 4; j++) q[j] = -q[j];
                prev = q;
                pos[i] = eye;
                rot[i] = q;
            }
            cameras.Add(new JObject
            {
                ["name"] = "VC_Kamera",
                ["type"] = "perspective",
                ["perspective"] = new JObject { ["yfov"] = CameraFovDeg * Math.PI / 180, ["znear"] = 0.05, ["zfar"] = 2000 }
            });
            var node = new JObject { ["name"] = "VC_Kamera", ["camera"] = cameras.Count - 1 };
            int idx = nodes.Count;
            nodes.Add(node);
            Animate(node, idx, pos, rot, Enumerable.Repeat(true, n).ToArray());
            Notes.Add("Camera VC_Kamera: field of view " + CameraFovDeg.ToString("0.#", CultureInfo.InvariantCulture) + " deg (vertical), aspect ratio not set.");
        }

        private void AddLight(JObject t, string key, double[][] pos, double[][] rot, bool[] vis)
        {
            string kind = ((string)t["light"] ?? "").ToUpperInvariant();
            JObject props = t["light_props"] as JObject ?? new JObject();
            double watts = PropNumber(props, "Power", "Energy", "Watt", "Watts", "Strength", "Intensity") ?? (kind.StartsWith("SUN") ? 3 : 1000);
            double[] color = { 1, 1, 1 };
            foreach (var p in props.Properties())
                if (p.Name.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0 && p.Value is JArray ca && ca.Count >= 3)
                    color = new[] { (double)ca[0], (double)ca[1], (double)ca[2] };
            var light = new JObject { ["name"] = key, ["color"] = Vec(color) };
            string unit;
            if (kind.StartsWith("SUN") || kind.StartsWith("DIRECTIONAL"))
            {
                light["type"] = "directional";
                light["intensity"] = watts;
                unit = "sun " + watts.ToString("0.###", CultureInfo.InvariantCulture) + " W/m2 -> " + watts.ToString("0.###", CultureInfo.InvariantCulture) + " lux";
            }
            else
            {
                // Blender W -> candela as the glTF add-on converts (683 lm/W, isotropic): cd = W * 683 / (4 pi)
                double cd = watts * 683.0 / (4 * Math.PI);
                light["intensity"] = Math.Round(cd, 3);
                unit = watts.ToString("0.###", CultureInfo.InvariantCulture) + " W -> " + cd.ToString("0.#", CultureInfo.InvariantCulture) + " cd";
                if (kind.StartsWith("SPOT") || kind.StartsWith("AREA"))
                {
                    light["type"] = "spot";
                    double angle = PropNumber(props, "SpotSize", "SpotAngle", "Angle", "ConeAngle") ?? 45;
                    double blend = PropNumber(props, "SpotBlend", "Blend") ?? 0.15;
                    double outer = Math.Min(Math.PI / 2, angle * Math.PI / 360);
                    light["spot"] = new JObject { ["outerConeAngle"] = outer, ["innerConeAngle"] = outer * Math.Max(0, Math.Min(1, 1 - blend)) };
                    if (kind.StartsWith("AREA")) Notes.Add("Area light " + key + " exported as a spot (glTF has no area light).");
                }
                else light["type"] = "point";
            }
            lights.Add(light);
            Notes.Add("Light " + key + ": " + unit + "; check strength and units in Blender at the first use.");
            // a glTF light shines along its local -Z; the component's local -Z is local -Y after the axis conversion
            double[] fix = { -Math.Sin(Math.PI / 4), 0, 0, Math.Cos(Math.PI / 4) };   // -90 deg about X
            var rot2 = rot.Select(q => QuatMul(q, fix)).ToArray();
            var node = new JObject { ["name"] = key, ["extensions"] = new JObject { ["KHR_lights_punctual"] = new JObject { ["light"] = lights.Count - 1 } } };
            int idx = nodes.Count;
            nodes.Add(node);
            Lights++;
            Animate(node, idx, pos, rot2, vis);
        }

        private static double? PropNumber(JObject props, params string[] names)
        {
            foreach (string n in names)
                foreach (var p in props.Properties())
                    if (string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase) && (p.Value.Type == JTokenType.Float || p.Value.Type == JTokenType.Integer))
                        return (double)p.Value;
            return null;
        }

        // ---------------------------------------------------------------- meshes

        private int GetMesh(int meshId)
        {
            int idx;
            if (meshIndex.TryGetValue(meshId, out idx)) return idx;
            JObject m = (JObject)meta["meshes"][meshId];
            var prims = new JArray();
            foreach (JObject s in m["sets"])
            {
                JObject prim = BuildPrimitive(s);
                if (prim != null) prims.Add(prim);
            }
            meshes.Add(new JObject { ["name"] = "mesh" + meshId, ["primitives"] = prims });
            idx = meshes.Count - 1;
            meshIndex[meshId] = idx;
            return idx;
        }

        private JObject BuildPrimitive(JObject s)
        {
            int npts = (int)s["npts"], ntri = (int)s["ntri"];
            if (npts == 0 || ntri == 0) return null;
            long posOff = (long)s["pos"], idxOff = (long)s["idx"];
            long uvOff = s["uv"] != null ? (long)s["uv"] : -1;
            var p = new double[npts * 3];
            for (int i = 0; i < npts; i++)
            {
                double x = BitConverter.ToSingle(geo, (int)(posOff + i * 12)), y = BitConverter.ToSingle(geo, (int)(posOff + i * 12 + 4)),
                    z = BitConverter.ToSingle(geo, (int)(posOff + i * 12 + 8));
                p[i * 3] = 0.001 * x; p[i * 3 + 1] = 0.001 * z; p[i * 3 + 2] = -0.001 * y;
            }
            var tri = new int[ntri * 3];
            int bad = 0;
            for (int i = 0; i < tri.Length; i++)
            {
                uint v = BitConverter.ToUInt32(geo, (int)(idxOff + i * 4));
                if (v >= npts) { v = 0; bad++; }
                tri[i] = (int)v;
            }
            if (bad > 0) Warnings.Add(bad + " triangle index(es) outside the point list replaced.");
            double crease = (double)s["crease"];
            int[] remap;
            float[] normals;
            SmoothNormals(p, tri, crease, out remap, out normals);
            int nv = remap.Length;
            var pos = new float[nv * 3];
            float[] uv = uvOff >= 0 ? new float[nv * 2] : null;
            for (int i = 0; i < nv; i++)
            {
                int o = remap[i];
                pos[i * 3] = (float)p[o * 3]; pos[i * 3 + 1] = (float)p[o * 3 + 1]; pos[i * 3 + 2] = (float)p[o * 3 + 2];
                if (uv != null)
                {
                    uv[i * 2] = BitConverter.ToSingle(geo, (int)(uvOff + o * 8));
                    uv[i * 2 + 1] = 1f - BitConverter.ToSingle(geo, (int)(uvOff + o * 8 + 4));   // VC: OBJ convention, origin bottom
                }
            }
            var attrs = new JObject
            {
                ["POSITION"] = AddAccessor(pos, 3, "VEC3", true, 34962),
                ["NORMAL"] = AddAccessor(normals, 3, "VEC3", false, 34962)
            };
            if (uv != null) attrs["TEXCOORD_0"] = AddAccessor(uv, 2, "VEC2", false, 34962);
            int indices = AddIndexAccessor(tri, nv);
            Triangles += ntri;
            int mat = GetMaterial((int)s["mat"], (bool?)s["emissive"] ?? false, uv != null);
            return new JObject { ["attributes"] = attrs, ["indices"] = indices, ["material"] = mat, ["mode"] = 4 };
        }

        /// <summary>
        /// Smooth normals with VC's crease angle (getPointNormals needs the Robotics licence): per corner the area-weighted
        /// face normals of the triangles at that point that lie within the crease angle; points are split by
        /// (index, quantized normal). tri is rewritten to the new vertex indices.
        /// </summary>
        private void SmoothNormals(double[] p, int[] tri, double creaseDeg, out int[] remap, out float[] normals)
        {
            int ntri = tri.Length / 3, npts = p.Length / 3;
            var fn = new double[ntri * 3];      // area-weighted face normals
            var fu = new double[ntri * 3];      // unit face normals
            for (int t = 0; t < ntri; t++)
            {
                int a = tri[t * 3], b = tri[t * 3 + 1], c = tri[t * 3 + 2];
                double ux = p[b * 3] - p[a * 3], uy = p[b * 3 + 1] - p[a * 3 + 1], uz = p[b * 3 + 2] - p[a * 3 + 2];
                double vx = p[c * 3] - p[a * 3], vy = p[c * 3 + 1] - p[a * 3 + 1], vz = p[c * 3 + 2] - p[a * 3 + 2];
                double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
                fn[t * 3] = nx; fn[t * 3 + 1] = ny; fn[t * 3 + 2] = nz;
                double l = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (l > 1e-18) { fu[t * 3] = nx / l; fu[t * 3 + 1] = ny / l; fu[t * 3 + 2] = nz / l; }
            }
            // triangles per point (CSR)
            var cnt = new int[npts + 1];
            foreach (int v in tri) cnt[v + 1]++;
            for (int i = 0; i < npts; i++) cnt[i + 1] += cnt[i];
            var fill = new int[npts];
            var adj = new int[tri.Length];
            for (int i = 0; i < tri.Length; i++) { int v = tri[i]; adj[cnt[v] + fill[v]++] = i / 3; }
            double cosLimit = creaseDeg <= 0 ? 2 : Math.Cos(Math.Min(180, creaseDeg) * Math.PI / 180) - 1e-9;
            var map = new Dictionary<long, int>();
            var outIdx = new List<int>();
            var outN = new List<float>();
            for (int i = 0; i < tri.Length; i++)
            {
                int t = i / 3, v = tri[i];
                double nx = 0, ny = 0, nz = 0;
                bool degenerate = fu[t * 3] == 0 && fu[t * 3 + 1] == 0 && fu[t * 3 + 2] == 0;
                if (!degenerate && cosLimit <= 1)
                {
                    for (int k = cnt[v]; k < cnt[v + 1]; k++)
                    {
                        int o = adj[k];
                        double d = fu[t * 3] * fu[o * 3] + fu[t * 3 + 1] * fu[o * 3 + 1] + fu[t * 3 + 2] * fu[o * 3 + 2];
                        if (d >= cosLimit) { nx += fn[o * 3]; ny += fn[o * 3 + 1]; nz += fn[o * 3 + 2]; }
                    }
                }
                else if (!degenerate) { nx = fu[t * 3]; ny = fu[t * 3 + 1]; nz = fu[t * 3 + 2]; }
                double l = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (l < 1e-18)
                {
                    // degenerate triangle: take any valid neighbour normal, else +Y; a zero normal fails validation
                    nx = 0; ny = 1; nz = 0;
                    for (int k = cnt[v]; k < cnt[v + 1]; k++)
                    {
                        int o = adj[k];
                        if (fu[o * 3] != 0 || fu[o * 3 + 1] != 0 || fu[o * 3 + 2] != 0) { nx = fu[o * 3]; ny = fu[o * 3 + 1]; nz = fu[o * 3 + 2]; break; }
                    }
                    FlatFallbacks++;
                    l = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                }
                nx /= l; ny /= l; nz /= l;
                long qx = (long)Math.Round(nx * 1000) + 1000, qy = (long)Math.Round(ny * 1000) + 1000, qz = (long)Math.Round(nz * 1000) + 1000;
                long key = (((long)v * 2001 + qx) * 2001 + qy) * 2001 + qz;
                int ni;
                if (!map.TryGetValue(key, out ni))
                {
                    ni = outIdx.Count;
                    map[key] = ni;
                    outIdx.Add(v);
                    outN.Add((float)nx); outN.Add((float)ny); outN.Add((float)nz);
                }
                tri[i] = ni;
            }
            remap = outIdx.ToArray();
            normals = outN.ToArray();
        }

        // ---------------------------------------------------------------- materials

        private static readonly string[] MetalWords = { "alu", "stahl", "blech", "steel", "metal" };

        private int GetMaterial(int vcIndex, bool emissive, bool hasUv)
        {
            string key = vcIndex + (emissive ? "#e" : "") + (hasUv ? "#t" : "");
            int idx;
            if (materialIndex.TryGetValue(key, out idx)) return idx;
            JObject vm = (JObject)meta["materials"][vcIndex];
            string name = (string)vm["name"];
            double[] d = ((JArray)vm["diffuse"]).Select(x => (double)x).ToArray();
            double alpha = Math.Max(0, Math.Min(1, (double)vm["opacity"] * (d.Length > 3 ? d[3] : 1)));
            string lower = name.ToLowerInvariant();
            double metallic = 0, roughness = 0.6, emissiveStrength = emissive ? 1 : 0;
            if (MetalWords.Any(w => lower.Contains(w))) { metallic = 0.85; roughness = 0.35; }
            else if (lower.Contains("glass") || lower.Contains("glas")) roughness = 0.05;
            double[] row;
            if (MaterialTable != null && MaterialTable.TryGetValue(name, out row))
            {
                // the table has priority over the name rule
                if (!double.IsNaN(row[0])) metallic = row[0];
                if (!double.IsNaN(row[1])) roughness = row[1];
                if (!double.IsNaN(row[2])) alpha = row[2];
                if (!double.IsNaN(row[3])) emissiveStrength = Math.Max(emissiveStrength, row[3]);
            }
            var pbr = new JObject
            {
                ["baseColorFactor"] = new JArray(Math.Round(d[0], 4), Math.Round(d[1], 4), Math.Round(d[2], 4), Math.Round(alpha, 4)),
                ["metallicFactor"] = metallic,
                ["roughnessFactor"] = roughness
            };
            var mat = new JObject { ["name"] = name + (emissive ? "_LED" : ""), ["pbrMetallicRoughness"] = pbr, ["doubleSided"] = true };
            if (alpha < 0.999) mat["alphaMode"] = "BLEND";
            if (emissiveStrength > 0)
                mat["emissiveFactor"] = new JArray(Math.Min(1, d[0] * emissiveStrength), Math.Min(1, d[1] * emissiveStrength), Math.Min(1, d[2] * emissiveStrength));
            string tex = (string)vm["texture"];
            if (hasUv && !string.IsNullOrEmpty(tex) && File.Exists(tex))
            {
                int ti = AddTexture(tex, name);
                if (ti >= 0)
                {
                    pbr["baseColorTexture"] = new JObject { ["index"] = ti };
                    pbr["baseColorFactor"] = new JArray(1, 1, 1, Math.Round(alpha, 4));
                }
            }
            materials.Add(mat);
            idx = materials.Count - 1;
            materialIndex[key] = idx;
            return idx;
        }

        private readonly Dictionary<string, int> textureIndex = new Dictionary<string, int>();

        private int AddTexture(string file, string name)
        {
            int idx;
            if (textureIndex.TryGetValue(file, out idx)) return idx;
            try
            {
                // vcBitmap.save writes BMP whatever the extension; embed it as PNG
                byte[] png;
                using (var fs = File.OpenRead(file))
                {
                    BitmapFrame frame = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(frame));
                    using (var ms = new MemoryStream()) { enc.Save(ms); png = ms.ToArray(); }
                }
                int view = AddBufferView(png, null);
                images.Add(new JObject { ["name"] = name, ["bufferView"] = view, ["mimeType"] = "image/png" });
                if (samplers.Count == 0) samplers.Add(new JObject { ["wrapS"] = 10497, ["wrapT"] = 10497 });
                textures.Add(new JObject { ["source"] = images.Count - 1, ["sampler"] = 0 });
                idx = textures.Count - 1;
            }
            catch (Exception ex)
            {
                Warnings.Add("Texture of material " + name + " not embedded: " + ex.Message);
                idx = -1;
            }
            textureIndex[file] = idx;
            return idx;
        }

        private void WriteMaterialTemplate()
        {
            var sb = new StringBuilder("material;metallic;roughness;opacity;emissive\r\n");
            foreach (JObject vm in meta["materials"])
            {
                string name = (string)vm["name"], lower = name.ToLowerInvariant();
                double metallic = 0, roughness = 0.6;
                if (MetalWords.Any(w => lower.Contains(w))) { metallic = 0.85; roughness = 0.35; }
                else if (lower.Contains("glass") || lower.Contains("glas")) roughness = 0.05;
                double[] d = ((JArray)vm["diffuse"]).Select(x => (double)x).ToArray();
                double alpha = (double)vm["opacity"] * (d.Length > 3 ? d[3] : 1);
                sb.Append(name).Append(';').Append(F(metallic)).Append(';').Append(F(roughness)).Append(';').Append(F(alpha)).Append(";0\r\n");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(MaterialTableTemplate));
            File.WriteAllText(MaterialTableTemplate, sb.ToString(), new UTF8Encoding(false));
        }

        private static string F(double v) { return Math.Round(v, 3).ToString(CultureInfo.InvariantCulture); }

        /// <summary>Reads material;metallic;roughness;opacity;emissive (';' or ',' separated, empty cell = not given).</summary>
        internal static Dictionary<string, double[]> ReadMaterialTable(string path)
        {
            var table = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] c = line.Split(line.Contains(";") ? ';' : ',');
                if (c[0].Trim().Equals("material", StringComparison.OrdinalIgnoreCase)) continue;
                var row = new double[4];
                for (int i = 0; i < 4; i++)
                {
                    double v;
                    row[i] = c.Length > i + 1 && double.TryParse(c[i + 1].Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
                }
                table[c[0].Trim()] = row;
            }
            return table;
        }

        // ---------------------------------------------------------------- buffers

        private int AddBufferView(byte[] data, int? target)
        {
            while (bin.Length % 4 != 0) bin.WriteByte(0);
            long off = bin.Length;
            bin.Write(data, 0, data.Length);
            var bv = new JObject { ["buffer"] = 0, ["byteOffset"] = off, ["byteLength"] = data.Length };
            if (target.HasValue) bv["target"] = target.Value;
            bufferViews.Add(bv);
            return bufferViews.Count - 1;
        }

        private int AddAccessor(float[] data, int comps, string type, bool minMax, int? target)
        {
            var bytes = new byte[data.Length * 4];
            Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
            int view = AddBufferView(bytes, target);
            var acc = new JObject { ["bufferView"] = view, ["componentType"] = 5126, ["count"] = data.Length / comps, ["type"] = type };
            if (minMax)
            {
                var mn = new double[comps];
                var mx = new double[comps];
                for (int j = 0; j < comps; j++) { mn[j] = double.MaxValue; mx[j] = double.MinValue; }
                for (int i = 0; i < data.Length; i++) { int j = i % comps; if (data[i] < mn[j]) mn[j] = data[i]; if (data[i] > mx[j]) mx[j] = data[i]; }
                acc["min"] = new JArray(mn.Select(x => (object)(float)x).ToArray());
                acc["max"] = new JArray(mx.Select(x => (object)(float)x).ToArray());
            }
            accessors.Add(acc);
            return accessors.Count - 1;
        }

        private int AddIndexAccessor(int[] tri, int vertexCount)
        {
            byte[] bytes;
            int type;
            if (vertexCount < 65535)
            {
                bytes = new byte[tri.Length * 2];
                for (int i = 0; i < tri.Length; i++) { bytes[i * 2] = (byte)tri[i]; bytes[i * 2 + 1] = (byte)(tri[i] >> 8); }
                type = 5123;
            }
            else
            {
                bytes = new byte[tri.Length * 4];
                Buffer.BlockCopy(tri, 0, bytes, 0, bytes.Length);
                type = 5125;
            }
            int view = AddBufferView(bytes, 34963);
            accessors.Add(new JObject { ["bufferView"] = view, ["componentType"] = type, ["count"] = tri.Length, ["type"] = "SCALAR" });
            return accessors.Count - 1;
        }

        private void WriteGlb()
        {
            while (bin.Length % 4 != 0) bin.WriteByte(0);
            var root = new JObject
            {
                ["asset"] = new JObject { ["version"] = "2.0", ["generator"] = "VcMcp vc_export_animation" },
                ["scene"] = 0,
                ["scenes"] = new JArray(new JObject { ["name"] = Path.GetFileNameWithoutExtension(OutPath), ["nodes"] = new JArray(Enumerable.Range(0, nodes.Count)) }),
                ["nodes"] = nodes,
                ["buffers"] = new JArray(new JObject { ["byteLength"] = bin.Length }),
                ["bufferViews"] = bufferViews,
                ["accessors"] = accessors
            };
            if (meshes.Count > 0) root["meshes"] = meshes;
            if (materials.Count > 0) root["materials"] = materials;
            if (images.Count > 0) { root["images"] = images; root["textures"] = textures; root["samplers"] = samplers; }
            if (cameras.Count > 0) root["cameras"] = cameras;
            if (lights.Count > 0)
            {
                root["extensionsUsed"] = new JArray("KHR_lights_punctual");
                root["extensions"] = new JObject { ["KHR_lights_punctual"] = new JObject { ["lights"] = lights } };
            }
            if (animChannels.Count > 0)
                root["animations"] = new JArray(new JObject { ["name"] = "VC_Simulation", ["samplers"] = animSamplers, ["channels"] = animChannels });
            byte[] json = Encoding.UTF8.GetBytes(root.ToString(Formatting.None));
            int jsonPad = (4 - json.Length % 4) % 4;
            long total = 12 + 8 + json.Length + jsonPad + 8 + bin.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(OutPath));
            string tmp = OutPath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var w = new BinaryWriter(fs))
            {
                w.Write(0x46546C67u); w.Write(2u); w.Write((uint)total);
                w.Write((uint)(json.Length + jsonPad)); w.Write(0x4E4F534Au); w.Write(json);
                for (int i = 0; i < jsonPad; i++) w.Write((byte)0x20);
                w.Write((uint)bin.Length); w.Write(0x004E4942u);
                bin.Position = 0;
                bin.CopyTo(fs);
            }
            if (File.Exists(OutPath)) File.Delete(OutPath);
            File.Move(tmp, OutPath);
        }
    }

    /// <summary>
    /// Structural check of a GLB (like gltf_check.py): chunks, buffer views and accessors in range, POSITION and
    /// animation input min/max present and correct, indices in range, normals unit length, times strictly increasing,
    /// no NaN; plus a simple software preview at a point in time.
    /// </summary>
    internal sealed class GltfFile
    {
        public JObject Json;
        public byte[] Bin;

        public static GltfFile Load(string path)
        {
            byte[] all = File.ReadAllBytes(path);
            if (all.Length < 20 || BitConverter.ToUInt32(all, 0) != 0x46546C67u) throw new InvalidDataException("Not a GLB file.");
            if (BitConverter.ToUInt32(all, 4) != 2) throw new InvalidDataException("GLB version is not 2.");
            if (BitConverter.ToUInt32(all, 8) != all.Length) throw new InvalidDataException("GLB length field does not match the file size.");
            int jl = (int)BitConverter.ToUInt32(all, 12);
            if (BitConverter.ToUInt32(all, 16) != 0x4E4F534Au) throw new InvalidDataException("First chunk is not JSON.");
            var f = new GltfFile { Json = JObject.Parse(Encoding.UTF8.GetString(all, 20, jl)) };
            int bo = 20 + jl;
            if (bo + 8 <= all.Length)
            {
                int bl = (int)BitConverter.ToUInt32(all, bo);
                if (BitConverter.ToUInt32(all, bo + 4) != 0x004E4942u) throw new InvalidDataException("Second chunk is not BIN.");
                if (bo + 8 + bl > all.Length) throw new InvalidDataException("BIN chunk exceeds the file.");
                f.Bin = new byte[bl];
                Array.Copy(all, bo + 8, f.Bin, 0, bl);
            }
            return f;
        }

        private static int Comps(string type)
        {
            switch (type) { case "SCALAR": return 1; case "VEC2": return 2; case "VEC3": return 3; case "VEC4": return 4; case "MAT4": return 16; default: return 0; }
        }

        private static int Size(int componentType)
        {
            switch (componentType) { case 5120: case 5121: return 1; case 5122: case 5123: return 2; default: return 4; }
        }

        /// <summary>Accessor values as doubles (no sparse accessors; the builder does not write them).</summary>
        public double[] Read(int accessor)
        {
            JObject a = (JObject)Json["accessors"][accessor];
            JObject bv = (JObject)Json["bufferViews"][(int)a["bufferView"]];
            int ct = (int)a["componentType"], n = (int)a["count"] * Comps((string)a["type"]);
            int off = ((int?)bv["byteOffset"] ?? 0) + ((int?)a["byteOffset"] ?? 0);
            var r = new double[n];
            for (int i = 0; i < n; i++)
            {
                switch (ct)
                {
                    case 5126: r[i] = BitConverter.ToSingle(Bin, off + i * 4); break;
                    case 5125: r[i] = BitConverter.ToUInt32(Bin, off + i * 4); break;
                    case 5123: r[i] = BitConverter.ToUInt16(Bin, off + i * 2); break;
                    case 5121: r[i] = Bin[off + i]; break;
                    default: throw new InvalidDataException("Unsupported component type " + ct);
                }
            }
            return r;
        }

        public List<string> Check(JObject summary)
        {
            var errors = new List<string>();
            Action<string> err = s => { if (errors.Count < 50) errors.Add(s); };
            JArray acc = Json["accessors"] as JArray ?? new JArray(), views = Json["bufferViews"] as JArray ?? new JArray();
            int binLen = Bin?.Length ?? 0;
            if ((long?)Json["buffers"]?[0]?["byteLength"] > binLen) err("buffers[0].byteLength is larger than the BIN chunk.");
            for (int i = 0; i < views.Count; i++)
            {
                long o = (long?)views[i]["byteOffset"] ?? 0, l = (long)views[i]["byteLength"];
                if (o < 0 || o + l > binLen) err("bufferView " + i + " lies outside the buffer.");
            }
            for (int i = 0; i < acc.Count; i++)
            {
                JObject a = (JObject)acc[i];
                int bvi = (int)a["bufferView"];
                if (bvi < 0 || bvi >= views.Count) { err("accessor " + i + ": invalid bufferView."); continue; }
                long need = ((long?)a["byteOffset"] ?? 0) + (long)a["count"] * Comps((string)a["type"]) * Size((int)a["componentType"]);
                if (need > (long)views[bvi]["byteLength"]) { err("accessor " + i + " exceeds its bufferView."); continue; }
                if ((int)a["componentType"] == 5126)
                {
                    double[] v = Read(i);
                    if (v.Any(x => double.IsNaN(x) || double.IsInfinity(x))) err("accessor " + i + " contains NaN or infinity.");
                    if (a["min"] != null && a["max"] != null)
                    {
                        int c = Comps((string)a["type"]);
                        for (int j = 0; j < c; j++)
                        {
                            double mn = double.MaxValue, mx = double.MinValue;
                            for (int k = j; k < v.Length; k += c) { mn = Math.Min(mn, v[k]); mx = Math.Max(mx, v[k]); }
                            if (Math.Abs(mn - (double)a["min"][j]) > 1e-5 * (1 + Math.Abs(mn)) || Math.Abs(mx - (double)a["max"][j]) > 1e-5 * (1 + Math.Abs(mx)))
                            { err("accessor " + i + ": min/max do not match the data."); break; }
                        }
                    }
                }
            }
            int prims = 0, tris = 0;
            foreach (JObject m in Json["meshes"] as JArray ?? new JArray())
                foreach (JObject p in m["primitives"])
                {
                    prims++;
                    int pa = (int)p["attributes"]["POSITION"];
                    JObject pacc = (JObject)acc[pa];
                    if (pacc["min"] == null || pacc["max"] == null) err("POSITION accessor " + pa + " without min/max.");
                    int nv = (int)pacc["count"];
                    if (p["attributes"]["NORMAL"] != null)
                    {
                        double[] nn = Read((int)p["attributes"]["NORMAL"]);
                        int badN = 0;
                        for (int k = 0; k + 2 < nn.Length; k += 3)
                            if (Math.Abs(Math.Sqrt(nn[k] * nn[k] + nn[k + 1] * nn[k + 1] + nn[k + 2] * nn[k + 2]) - 1) > 1e-3) badN++;
                        if (badN > 0) err("mesh " + (string)m["name"] + ": " + badN + " normal(s) not unit length.");
                        if ((int)acc[(int)p["attributes"]["NORMAL"]]["count"] != nv) err("mesh " + (string)m["name"] + ": NORMAL count differs from POSITION.");
                    }
                    if (p["indices"] != null)
                    {
                        double[] ix = Read((int)p["indices"]);
                        if (ix.Length % 3 != 0) err("mesh " + (string)m["name"] + ": index count not a multiple of 3.");
                        if (ix.Any(x => x >= nv)) err("mesh " + (string)m["name"] + ": index outside the vertex range.");
                        tris += ix.Length / 3;
                    }
                }
            int channels = 0;
            double maxTime = 0;
            foreach (JObject an in Json["animations"] as JArray ?? new JArray())
            {
                JArray samp = (JArray)an["samplers"];
                for (int s = 0; s < samp.Count; s++)
                {
                    int ia = (int)samp[s]["input"], oa = (int)samp[s]["output"];
                    JObject ia_ = (JObject)acc[ia];
                    if (ia_["min"] == null || ia_["max"] == null) err("animation input accessor " + ia + " without min/max.");
                    double[] t = Read(ia);
                    for (int k = 1; k < t.Length; k++) if (!(t[k] > t[k - 1])) { err("animation sampler " + s + ": times not strictly increasing."); break; }
                    if (t.Length > 0) maxTime = Math.Max(maxTime, t[t.Length - 1]);
                    if ((int)acc[oa]["count"] != t.Length) err("animation sampler " + s + ": output count differs from input count.");
                }
                foreach (JObject ch in an["channels"])
                {
                    channels++;
                    int node = (int)ch["target"]["node"];
                    if (node < 0 || node >= ((JArray)Json["nodes"]).Count) err("animation channel targets a missing node.");
                }
            }
            if (summary != null)
            {
                summary["nodes"] = ((JArray)Json["nodes"])?.Count ?? 0;
                summary["primitives"] = prims;
                summary["triangles"] = tris;
                summary["channels"] = channels;
                summary["duration_s"] = Math.Round(maxTime, 3);
            }
            return errors;
        }

        // ---------------------------------------------------------------- preview

        private static double[] Sample(GltfFile f, JObject sampler, double time, int comps)
        {
            double[] t = f.Read((int)sampler["input"]), v = f.Read((int)sampler["output"]);
            int n = t.Length;
            if (time <= t[0] || n == 1) return v.Take(comps).ToArray();
            if (time >= t[n - 1]) return v.Skip((n - 1) * comps).Take(comps).ToArray();
            int i = 0;
            while (i < n - 2 && t[i + 1] <= time) i++;
            if ((string)sampler["interpolation"] == "STEP") return v.Skip(i * comps).Take(comps).ToArray();
            double u = (time - t[i]) / (t[i + 1] - t[i]);
            var r = new double[comps];
            for (int j = 0; j < comps; j++) r[j] = v[i * comps + j] * (1 - u) + v[(i + 1) * comps + j] * u;
            if (comps == 4) { double l = Math.Sqrt(r.Sum(x => x * x)); for (int j = 0; j < 4; j++) r[j] /= l; }
            return r;
        }

        private static double[] Rotate(double[] q, double[] v)
        {
            double x = q[0], y = q[1], z = q[2], w = q[3];
            double ix = w * v[0] + y * v[2] - z * v[1], iy = w * v[1] + z * v[0] - x * v[2], iz = w * v[2] + x * v[1] - y * v[0], iw = -x * v[0] - y * v[1] - z * v[2];
            return new[] { ix * w + iw * -x + iy * -z - iz * -y, iy * w + iw * -y + iz * -x - ix * -z, iz * w + iw * -z + ix * -y - iy * -x };
        }

        /// <summary>Renders the scene at a time (flat shading, z-buffer) from an isometric view, or from VC_Kamera if present.</summary>
        public void Preview(double time, string png, int width, int height, bool useCamera)
        {
            JArray nodesArr = (JArray)Json["nodes"];
            int nn = nodesArr.Count;
            var T = new double[nn][]; var R = new double[nn][]; var S = new double[nn][];
            for (int i = 0; i < nn; i++)
            {
                JObject n = (JObject)nodesArr[i];
                T[i] = n["translation"] != null ? n["translation"].Select(x => (double)x).ToArray() : new double[3];
                R[i] = n["rotation"] != null ? n["rotation"].Select(x => (double)x).ToArray() : new double[] { 0, 0, 0, 1 };
                S[i] = n["scale"] != null ? n["scale"].Select(x => (double)x).ToArray() : new double[] { 1, 1, 1 };
            }
            foreach (JObject an in Json["animations"] as JArray ?? new JArray())
                foreach (JObject ch in an["channels"])
                {
                    int node = (int)ch["target"]["node"];
                    string path = (string)ch["target"]["path"];
                    JObject s = (JObject)an["samplers"][(int)ch["sampler"]];
                    if (path == "translation") T[node] = Sample(this, s, time, 3);
                    else if (path == "rotation") R[node] = Sample(this, s, time, 4);
                    else if (path == "scale") S[node] = Sample(this, s, time, 3);
                }
            // world triangles with colour
            var tris = new List<double[]>();
            var cols = new List<double[]>();
            JArray mats = Json["materials"] as JArray;
            double[] lo = { double.MaxValue, double.MaxValue, double.MaxValue }, hi = { double.MinValue, double.MinValue, double.MinValue };
            for (int i = 0; i < nn; i++)
            {
                JObject n = (JObject)nodesArr[i];
                if (n["mesh"] == null || S[i][0] == 0) continue;
                foreach (JObject p in Json["meshes"][(int)n["mesh"]]["primitives"])
                {
                    double[] pos = Read((int)p["attributes"]["POSITION"]), ix = Read((int)p["indices"]);
                    double[] col = { 0.7, 0.7, 0.7 };
                    if (p["material"] != null && mats != null)
                    {
                        JToken bc = mats[(int)p["material"]]["pbrMetallicRoughness"]?["baseColorFactor"];
                        if (bc != null) col = new[] { (double)bc[0], (double)bc[1], (double)bc[2] };
                    }
                    var wp = new double[pos.Length];
                    for (int k = 0; k < pos.Length; k += 3)
                    {
                        double[] v = Rotate(R[i], new[] { pos[k] * S[i][0], pos[k + 1] * S[i][1], pos[k + 2] * S[i][2] });
                        for (int j = 0; j < 3; j++) { wp[k + j] = v[j] + T[i][j]; lo[j] = Math.Min(lo[j], wp[k + j]); hi[j] = Math.Max(hi[j], wp[k + j]); }
                    }
                    for (int k = 0; k + 2 < ix.Length; k += 3)
                    {
                        int a = (int)ix[k] * 3, b = (int)ix[k + 1] * 3, c = (int)ix[k + 2] * 3;
                        tris.Add(new[] { wp[a], wp[a + 1], wp[a + 2], wp[b], wp[b + 1], wp[b + 2], wp[c], wp[c + 1], wp[c + 2] });
                        cols.Add(col);
                    }
                }
            }
            // camera: VC_Kamera or isometric from (-1, 1, 1) direction (glTF) = VC view from front-left above
            double[] eye, fwd, up = { 0, 1, 0 };
            double fov = 35 * Math.PI / 180;
            int camNode = -1;
            for (int i = 0; i < nn; i++) if (nodesArr[i]["camera"] != null) camNode = i;
            if (tris.Count == 0) { lo = new double[3]; hi = new double[] { 1, 1, 1 }; }
            if (useCamera && camNode >= 0)
            {
                eye = T[camNode];
                fwd = Rotate(R[camNode], new double[] { 0, 0, -1 });
                up = Rotate(R[camNode], new double[] { 0, 1, 0 });
                fov = (double?)Json["cameras"][(int)nodesArr[camNode]["camera"]]["perspective"]["yfov"] ?? fov;
            }
            else
            {
                double[] ctr = { (lo[0] + hi[0]) / 2, (lo[1] + hi[1]) / 2, (lo[2] + hi[2]) / 2 };
                double rad = Math.Sqrt(Math.Pow(hi[0] - lo[0], 2) + Math.Pow(hi[1] - lo[1], 2) + Math.Pow(hi[2] - lo[2], 2)) / 2 + 1e-3;
                double[] dir = { 0.55, -0.5, -0.67 };
                Normalize(dir);
                double dist = rad / Math.Sin(fov / 2) * 1.05;
                eye = new[] { ctr[0] - dir[0] * dist, ctr[1] - dir[1] * dist, ctr[2] - dir[2] * dist };
                fwd = dir;
            }
            double[] fw = (double[])fwd.Clone(); Normalize(fw);
            double[] rt = Cross(fw, up); Normalize(rt);
            double[] u2 = Cross(rt, fw);
            double focal = height / 2.0 / Math.Tan(fov / 2);
            var z = new double[width * height];
            for (int i = 0; i < z.Length; i++) z[i] = double.MaxValue;
            var pix = new byte[width * height * 4];
            for (int i = 0; i < width * height; i++) { pix[i * 4] = 245; pix[i * 4 + 1] = 240; pix[i * 4 + 2] = 235; pix[i * 4 + 3] = 255; }
            double[] light = { 0.4, 0.8, 0.45 }; Normalize(light);
            var sx = new double[3]; var sy = new double[3]; var sz = new double[3];
            for (int t = 0; t < tris.Count; t++)
            {
                double[] tr = tris[t];
                bool behind = false;
                for (int k = 0; k < 3; k++)
                {
                    double dx = tr[k * 3] - eye[0], dy = tr[k * 3 + 1] - eye[1], dz = tr[k * 3 + 2] - eye[2];
                    double cz = dx * fw[0] + dy * fw[1] + dz * fw[2];
                    if (cz < 1e-3) { behind = true; break; }
                    sx[k] = width / 2.0 + focal * (dx * rt[0] + dy * rt[1] + dz * rt[2]) / cz;
                    sy[k] = height / 2.0 - focal * (dx * u2[0] + dy * u2[1] + dz * u2[2]) / cz;
                    sz[k] = cz;
                }
                if (behind) continue;
                double[] e1 = { tr[3] - tr[0], tr[4] - tr[1], tr[5] - tr[2] }, e2 = { tr[6] - tr[0], tr[7] - tr[1], tr[8] - tr[2] };
                double[] nrm = Cross(e1, e2); Normalize(nrm);
                double shade = 0.35 + 0.65 * Math.Abs(Dot(nrm, light));
                double[] c = cols[t];
                byte cr = (byte)Math.Min(255, c[0] * shade * 255), cg = (byte)Math.Min(255, c[1] * shade * 255), cb = (byte)Math.Min(255, c[2] * shade * 255);
                int minX = Math.Max(0, (int)Math.Floor(Math.Min(sx[0], Math.Min(sx[1], sx[2])))), maxX = Math.Min(width - 1, (int)Math.Ceiling(Math.Max(sx[0], Math.Max(sx[1], sx[2]))));
                int minY = Math.Max(0, (int)Math.Floor(Math.Min(sy[0], Math.Min(sy[1], sy[2])))), maxY = Math.Min(height - 1, (int)Math.Ceiling(Math.Max(sy[0], Math.Max(sy[1], sy[2]))));
                double area = (sx[1] - sx[0]) * (sy[2] - sy[0]) - (sx[2] - sx[0]) * (sy[1] - sy[0]);
                if (Math.Abs(area) < 1e-12 || minX > maxX || minY > maxY) continue;
                for (int y = minY; y <= maxY; y++)
                    for (int x = minX; x <= maxX; x++)
                    {
                        double px = x + 0.5, py = y + 0.5;
                        double w0 = ((sx[1] - px) * (sy[2] - py) - (sx[2] - px) * (sy[1] - py)) / area;
                        double w1 = ((sx[2] - px) * (sy[0] - py) - (sx[0] - px) * (sy[2] - py)) / area;
                        double w2 = 1 - w0 - w1;
                        if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                        double depth = w0 * sz[0] + w1 * sz[1] + w2 * sz[2];
                        int o = y * width + x;
                        if (depth >= z[o]) continue;
                        z[o] = depth;
                        pix[o * 4] = cb; pix[o * 4 + 1] = cg; pix[o * 4 + 2] = cr;
                    }
            }
            BitmapSource img = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pix, width * 4);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(img));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(png)));
            using (var fs = File.Create(png)) enc.Save(fs);
        }

        private static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
        private static double[] Cross(double[] a, double[] b) { return new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] }; }
        private static void Normalize(double[] v) { double l = Math.Sqrt(Dot(v, v)); if (l > 1e-12) for (int i = 0; i < 3; i++) v[i] /= l; }
    }
}
