using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace Road96Toolkit
{
    // Saves objects as Wavefront .obj with a .mtl and the base colour textures as PNG, so they open
    // in Blender or any 3D program (File > Import > Wavefront).
    //
    // The game locks most of its meshes in memory, so those are read from the game's files instead
    // (see DiskMeshes). Characters are posed as they stand right now: their skin is moved with their
    // own skeleton. Level geometry that Unity merged into one big mesh (static batching) is cut back
    // out by keeping the parts of the merged mesh that sit inside the object.
    internal static class ObjExport
    {
        public static string Folder => Path.Combine(BepInEx.Paths.ConfigPath, "Road96Toolkit", "exported", "models");
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        class Part
        {
            public string Name;
            public Vector3[] Verts, Normals;
            public Vector2[] Uvs;
            public List<int[]> Subs = new List<int[]>();
            public List<Material> Mats = new List<Material>();
            public Matrix4x4 ToRoot;
            public Texture2D Tex;      // a picture made for this part (the ground), used instead of the materials
        }

        class Job
        {
            public Matrix4x4 ToRoot;
            public readonly List<Part> Parts = new List<Part>();
            public readonly List<string> Locked = new List<string>();
            public readonly HashSet<string> Done = new HashSet<string>();
            public int FromDisk, Terrains, Trees;
        }

        public static string LastResult { get; private set; }

        public static void Export(GameObject go)
        {
            if (go == null) return;
            var name = go.name.Replace(" (toolkit)", "").Trim();
            Run(name, go.transform.worldToLocalMatrix, go.GetComponentsInChildren<Renderer>(true).ToList());
        }

        // everything around a point, as one file with the point in the middle
        public static void ExportArea(Vector3 center, float radius)
        {
            // a switched off object has no size, so its position is used instead
            var list = LevelRenderers(r =>
            {
                var b = r.bounds;
                return b.size == Vector3.zero ? (r.transform.position - center).sqrMagnitude <= radius * radius : b.SqrDistance(center) <= radius * radius;
            });
            Run($"area {TravelTab.SceneName} {(int)radius}m {DateTime.Now:HHmmss}", Matrix4x4.Translate(-center), list, center, radius);
        }

        // what a level is made of: every visible model, only the most detailed version of things that have
        // several (LODs), smallest first so small things in merged level meshes get their own pieces
        // also save what the game has switched off right now: characters that have not come in yet, cars and
        // props hidden by distance or by the story
        public static bool HiddenToo = true;

        static bool InLevel(GameObject go)
        {
            var sc = go.scene;
            if (!sc.IsValid() || sc.name == "DontDestroyOnLoad") return false;   // the camera, menus and the toolkit itself
            var root = go.transform.root;
            return root == null || !root.name.StartsWith("Toolkit");             // the toolkit's own templates and helpers
        }

        static List<Renderer> LevelRenderers(Func<Renderer, bool> want)
        {
            var list = new List<Renderer>();
            Game.Try("Find level", () =>
            {
                var groups = HiddenToo
                    ? Resources.FindObjectsOfTypeAll<LODGroup>().Where(g => g != null && InLevel(g.gameObject)).ToArray()
                    : UnityEngine.Object.FindObjectsOfType<LODGroup>();
                var lower = LowerLods(groups);
                var all = HiddenToo ? Resources.FindObjectsOfTypeAll<Renderer>() : UnityEngine.Object.FindObjectsOfType<Renderer>();
                foreach (var r in all)
                {
                    if (r == null) continue;
                    if (!HiddenToo && (!r.enabled || !r.gameObject.activeInHierarchy)) continue;
                    if (r.TryCast<MeshRenderer>() == null && r.TryCast<SkinnedMeshRenderer>() == null) continue;
                    if (!InLevel(r.gameObject)) continue;
                    if (lower.Contains(r.Pointer)) continue;
                    if (Helper(r)) continue;
                    if (!want(r)) continue;
                    list.Add(r);
                }
            });
            return list.OrderBy(r => { try { return r.bounds.size.sqrMagnitude; } catch { return 0f; } }).ToList();
        }

        // flat far away stand ins (impostors) and the green collision shapes, not part of how the level looks
        static bool Helper(Renderer r)
        {
            var n = r.name.ToLowerInvariant();
            if (n.Contains("impostor") || n.Contains("collider") || n.Contains("occluder")) return true;
            try
            {
                var ms = r.sharedMaterials;
                if (ms == null || ms.Length == 0) return false;
                foreach (var m in ms)
                {
                    if (m == null) continue;
                    var mn = m.name.ToLowerInvariant();
                    if (!mn.Contains("collider") && !mn.Contains("green_alpha") && !mn.Contains("invisible")) return false;
                }
                return true;
            }
            catch { return false; }
        }

        // renderers that are only the far, rougher versions of something
        static HashSet<IntPtr> LowerLods(LODGroup[] groups = null)
        {
            var skip = new HashSet<IntPtr>();
            foreach (var g in groups ?? UnityEngine.Object.FindObjectsOfType<LODGroup>())
            {
                try
                {
                    var lods = g.GetLODs();
                    if (lods == null || lods.Length < 2) continue;
                    var keep = new HashSet<IntPtr>();
                    int first = -1;
                    for (int i = 0; i < lods.Length && first < 0; i++)
                    {
                        var rs = lods[i].renderers;
                        if (rs == null) continue;
                        foreach (var r in rs) if (r != null) { keep.Add(r.Pointer); first = i; }
                    }
                    for (int i = first + 1; i < lods.Length; i++)
                    {
                        var rs = lods[i].renderers;
                        if (rs == null) continue;
                        foreach (var r in rs) if (r != null && !keep.Contains(r.Pointer)) skip.Add(r.Pointer);
                    }
                }
                catch { }
            }
            return skip;
        }

        // every visible model in every loaded part of the level, in world positions so several saves line up.
        // It is started a couple of frames later so the "saving" message shows before the game stops for it
        static int _levelIn;
        public static bool LevelPending => _levelIn > 0;

        public static void ExportLevel()
        {
            if (_levelIn > 0) return;
            _levelIn = 3;
            ToolkitBehaviour.Toast("Saving the whole level as OBJ, the game stops for a few seconds...");
        }

        public static void Tick()
        {
            if (_levelIn <= 0 || --_levelIn > 0) return;
            var list = LevelRenderers(r => true);
            var t = DateTime.Now;
            Run($"level {TravelTab.SceneName} {t:HHmmss}", Matrix4x4.identity, list, Vector3.zero, float.PositiveInfinity);
            Plugin.Log.LogInfo($"Whole level export took {(DateTime.Now - t).TotalSeconds:0.0} s for {list.Count} renderers");
        }

        // a mesh asset on its own
        public static bool ExportMesh(Mesh mesh, IList<Material> mats, bool quiet = false)
        {
            if (mesh == null) return false;
            bool ok = false;
            Game.Try("Export mesh", () =>
            {
                var job = new Job { ToRoot = Matrix4x4.identity };
                var g = Geo(mesh, -1, job, mesh.name);
                if (g != null) job.Parts.Add(ToPart(mesh.name, g, mats, Matrix4x4.identity, null));
                ok = Save(mesh.name, job, quiet);
            });
            return ok;
        }

        static void Run(string name, IList<Renderer> renderers) => Run(name, Matrix4x4.identity, renderers);

        // center and radius: also take the ground (terrains) and the trees painted on it within that range
        static void Run(string name, Matrix4x4 toRoot, IList<Renderer> renderers, Vector3? center = null, float radius = 0f)
        {
            Game.Try("Export OBJ", () =>
            {
                var job = new Job { ToRoot = toRoot };
                foreach (var r in renderers)
                {
                    if (r == null) continue;
                    try { Collect(r, job); }
                    catch (Exception e) { job.Locked.Add(r.name + " (" + e.GetType().Name + ": " + e.Message + ")"); }
                }
                if (center.HasValue)
                    foreach (var t in Resources.FindObjectsOfTypeAll<Terrain>())
                    {
                        if (t == null || t.terrainData == null || !InLevel(t.gameObject)) continue;
                        if (!HiddenToo && (!t.enabled || !t.gameObject.activeInHierarchy)) continue;
                        try { AddTerrain(t, job, center.Value, radius); }
                        catch (Exception e) { job.Locked.Add(t.name + " ground (" + e.GetType().Name + ": " + e.Message + ")"); }
                        try { AddTrees(t, job, center.Value, radius); }
                        catch (Exception e) { job.Locked.Add(t.name + " trees (" + e.GetType().Name + ": " + e.Message + ")"); }
                    }
                Save(name, job, false);
            });
        }

        static bool Save(string rawName, Job job, bool quiet)
        {
            var name = SceneEditor.Safe(rawName);
            if (job.Parts.Count == 0)
            {
                LastResult = job.Locked.Count > 0 ? $"Could not read any of the {job.Locked.Count} meshes, see the log" : "Nothing with a mesh in it";
                if (!DiskMeshes.Ready) LastResult += ". The game files are still being read, try again in a moment";
                if (!quiet) ToolkitBehaviour.Toast(LastResult);
                foreach (var l in job.Locked) Plugin.Log.LogInfo("OBJ export, skipped: " + l);
                return false;
            }
            var dir = Path.Combine(Folder, name);
            Directory.CreateDirectory(dir);
            int tex = Write(dir, name, job.Parts);
            LastResult = $"Saved {job.Parts.Count} meshes and {tex} textures to exported/models/{name}"
                + (job.FromDisk > 0 ? $" ({job.FromDisk} read from the game files)" : "")
                + (job.Terrains > 0 ? $", {job.Terrains} ground pieces" : "")
                + (job.Trees > 0 ? $", {job.Trees} trees" : "")
                + (job.Locked.Count > 0 ? $", {job.Locked.Count} skipped" : "");
            if (!quiet) ToolkitBehaviour.Toast(LastResult);
            Plugin.Log.LogInfo($"OBJ export: {dir}  parts {job.Parts.Count}  textures {tex}  from disk {job.FromDisk}");
            foreach (var l in job.Locked) Plugin.Log.LogInfo("OBJ export, skipped: " + l);
            return true;
        }

        static int SceneIndex(Component c)
        {
            try { return c.gameObject.scene.IsValid() ? c.gameObject.scene.buildIndex : -1; } catch { return -1; }
        }

        // the shape of a mesh: from memory when the game allows it, else from the game files
        static DiskMeshes.Data Geo(Mesh mesh, int buildIndex, Job job, string who)
        {
            if (mesh.isReadable)
            {
                var d = new DiskMeshes.Data { Name = mesh.name, VertexCount = mesh.vertexCount, V = mesh.vertices.ToArray() };
                var n = mesh.normals; if (n != null && n.Length == d.V.Length) d.N = n.ToArray();
                var uv = mesh.uv; if (uv != null && uv.Length == d.V.Length) d.Uv = uv.ToArray();
                for (int i = 0; i < mesh.subMeshCount; i++) d.Subs.Add(mesh.GetTriangles(i).ToArray());
                return d;
            }
            var disk = DiskMeshes.Get(mesh, buildIndex);
            if (disk == null)
            {
                job.Locked.Add(who + " (" + mesh.name + (DiskMeshes.Ready ? ", not found in the game files)" : ", game files not read yet)"));
                return null;
            }
            job.FromDisk++;
            return disk;
        }

        static Part ToPart(string name, DiskMeshes.Data g, IList<Material> mats, Matrix4x4 m, IList<int> onlySubs)
        {
            var p = new Part { Name = name, ToRoot = m, Verts = g.V, Normals = g.N, Uvs = g.Uv };
            int mi = 0;
            for (int i = 0; i < g.Subs.Count; i++)
            {
                if (onlySubs != null && !onlySubs.Contains(i)) continue;
                p.Subs.Add(g.Subs[i]);
                int slot = onlySubs != null ? mi++ : i;
                p.Mats.Add(mats != null && mats.Count > 0 ? mats[Math.Min(slot, mats.Count - 1)] : null);
            }
            return p;
        }

        static void Collect(Renderer r, Job job)
        {
            var smr = r.TryCast<SkinnedMeshRenderer>();
            if (smr != null) { AddSkinned(smr, job); return; }
            var mr = r.TryCast<MeshRenderer>();
            if (mr == null) return;
            var mf = mr.GetComponent<MeshFilter>();
            var mesh = mf != null ? mf.sharedMesh : null;
            if (mesh == null) return;
            if (mr.isPartOfStaticBatch) { AddBatched(mr, mesh, job); return; }
            var g = Geo(mesh, SceneIndex(mr), job, mr.name);
            if (g == null) return;
            job.Parts.Add(ToPart(mr.name, g, mr.sharedMaterials, job.ToRoot * mr.transform.localToWorldMatrix, null));
        }

        static void AddSkinned(SkinnedMeshRenderer smr, Job job)
        {
            var src = smr.sharedMesh;
            if (src == null) return;
            if (src.isReadable)
            {
                var baked = new Mesh();
                try
                {
                    smr.BakeMesh(baked);
                    // the baked mesh already holds the renderer's scale, so only move and turn it
                    var t = smr.transform;
                    var g = Geo(baked, -1, job, smr.name);
                    if (g != null) job.Parts.Add(ToPart(smr.name, g, smr.sharedMaterials, job.ToRoot * Matrix4x4.TRS(t.position, t.rotation, Vector3.one), null));
                }
                finally { UnityEngine.Object.Destroy(baked); }
                return;
            }
            var d = Geo(src, SceneIndex(smr), job, smr.name);
            if (d == null) return;
            var bones = smr.bones;
            if (d.Bi == null || bones == null || bones.Length == 0 || d.Bind == null || d.Bind.Length == 0)
            {
                job.Parts.Add(ToPart(smr.name, d, smr.sharedMaterials, job.ToRoot * smr.transform.localToWorldMatrix, null));
                return;
            }
            // pose it like it stands now: every vertex follows its bones
            int nb = Math.Min(bones.Length, d.Bind.Length);
            var mats = new Matrix4x4[nb];
            var fallback = smr.transform.localToWorldMatrix;
            for (int i = 0; i < nb; i++) mats[i] = bones[i] != null ? bones[i].localToWorldMatrix * d.Bind[i] : fallback;
            var v = new Vector3[d.V.Length];
            var n = d.N != null ? new Vector3[d.N.Length] : null;
            for (int i = 0; i < v.Length; i++)
            {
                Vector3 pv = Vector3.zero, pn = Vector3.zero;
                float sum = 0f;
                for (int k = 0; k < 4; k++)
                {
                    float w = d.W[i * 4 + k];
                    int b = d.Bi[i * 4 + k];
                    if (w <= 0f || b < 0 || b >= nb) continue;
                    pv += mats[b].MultiplyPoint3x4(d.V[i]) * w;
                    if (n != null) pn += mats[b].MultiplyVector(d.N[i]) * w;
                    sum += w;
                }
                if (sum <= 0f) { pv = fallback.MultiplyPoint3x4(d.V[i]); if (n != null) pn = fallback.MultiplyVector(d.N[i]); }
                else if (sum < 0.999f) pv /= sum;
                v[i] = pv;
                if (n != null) n[i] = pn;
            }
            var posed = new DiskMeshes.Data { Name = d.Name, VertexCount = d.VertexCount, V = v, N = n, Uv = d.Uv, Subs = d.Subs };
            job.Parts.Add(ToPart(smr.name, posed, smr.sharedMaterials, job.ToRoot, null));
        }

        // merged level meshes: keep the sub meshes that sit inside this renderer
        static void AddBatched(MeshRenderer mr, Mesh mesh, Job job)
        {
            var g = Geo(mesh, SceneIndex(mr), job, mr.name + " (merged level mesh)");
            if (g == null) return;
            var bounds = mr.bounds;
            bounds.Expand(0.02f);
            var batchRoot = mr.staticBatchRootTransform;
            var toWorld = batchRoot != null ? batchRoot.localToWorldMatrix : Matrix4x4.identity;
            var keep = new List<int>();
            // Unity remembers which pieces of the merged mesh belong to this renderer
            int first = -1, count = 0;
            try { first = mr.staticBatchIndex; count = mr.sharedMaterials.Length; } catch { }
            if (first >= 0 && count > 0 && first + count <= g.Subs.Count)
            {
                bool ok = true, noSize = mr.bounds.size == Vector3.zero;   // switched off, nothing to check against
                for (int i = first; i < first + count && ok; i++)
                {
                    if (job.Done.Contains(mesh.Pointer.ToInt64() + "/" + i)) { ok = false; break; }
                    if (!noSize)
                        foreach (var k in g.Subs[i])
                            if (!bounds.Contains(toWorld.MultiplyPoint3x4(g.V[k]))) { ok = false; break; }
                }
                if (ok)
                {
                    for (int i = first; i < first + count; i++) { keep.Add(i); job.Done.Add(mesh.Pointer.ToInt64() + "/" + i); }
                    job.Parts.Add(ToPart(mr.name, g, mr.sharedMaterials, job.ToRoot * toWorld, keep));
                    return;
                }
            }
            for (int i = 0; i < g.Subs.Count; i++)
            {
                var tri = g.Subs[i];
                if (tri.Length == 0) continue;
                string key = mesh.Pointer.ToInt64() + "/" + i;
                if (job.Done.Contains(key)) continue;
                bool inside = true;
                foreach (var k in tri)
                    if (!bounds.Contains(toWorld.MultiplyPoint3x4(g.V[k]))) { inside = false; break; }
                if (!inside) continue;
                keep.Add(i);
                job.Done.Add(key);
            }
            if (keep.Count == 0) { job.Locked.Add(mr.name + " (could not find it in the merged level mesh)"); return; }
            job.Parts.Add(ToPart(mr.name, g, mr.sharedMaterials, job.ToRoot * toWorld, keep));
        }

        // the ground: a Unity terrain is a height grid, not a mesh. It is turned into one, at most 512 squares
        // a side, with a picture of its painted layers blended together
        static void AddTerrain(Terrain t, Job job, Vector3 center, float radius)
        {
            var td = t.terrainData;
            var size = td.size;
            int res = td.heightmapResolution;
            if (res < 2) return;
            int step = Math.Max(1, (res - 1) / 512);
            int n = (res - 1) / step + 1;
            var pos = t.transform.position;
            var v = new Vector3[n * n];
            var nr = new Vector3[n * n];
            var uv = new Vector2[n * n];
            for (int z = 0; z < n; z++)
                for (int x = 0; x < n; x++)
                {
                    int hx = Math.Min(x * step, res - 1), hz = Math.Min(z * step, res - 1);
                    float u = hx / (float)(res - 1), w = hz / (float)(res - 1);
                    int i = z * n + x;
                    v[i] = new Vector3(u * size.x, td.GetHeight(hx, hz), w * size.z);
                    nr[i] = td.GetInterpolatedNormal(u, w);
                    uv[i] = new Vector2(u, w);
                }
            bool all = float.IsInfinity(radius);
            float r2 = radius * radius;
            var tris = new List<int>();
            for (int z = 0; z < n - 1; z++)
                for (int x = 0; x < n - 1; x++)
                {
                    int a = z * n + x, b = a + 1, c = a + n, d = c + 1;
                    if (!all)
                    {
                        var mid = pos + (v[a] + v[d]) * 0.5f;
                        float dx = mid.x - center.x, dz = mid.z - center.z;
                        if (dx * dx + dz * dz > r2) continue;
                    }
                    tris.Add(a); tris.Add(c); tris.Add(b);
                    tris.Add(b); tris.Add(c); tris.Add(d);
                }
            if (tris.Count == 0) return;
            var part = new Part { Name = t.name, Verts = v, Normals = nr, Uvs = uv, ToRoot = job.ToRoot * Matrix4x4.Translate(pos) };
            part.Subs.Add(tris.ToArray());
            part.Mats.Add(t.materialTemplate);
            try { part.Tex = BakeGround(td, 2048); } catch (Exception e) { Plugin.Log.LogWarning("Ground picture for " + t.name + ": " + e.Message); }
            job.Parts.Add(part);
            job.Terrains++;
        }

        // pixels of any texture, read back through a render texture. Linear for data like the layer masks
        static Color32[] Pixels(Texture src, int maxSize, bool linear, out int w, out int h)
        {
            w = h = 0;
            if (src == null) return null;
            float k = Math.Min(1f, (float)maxSize / Math.Max(src.width, src.height));
            w = Math.Max(1, (int)(src.width * k)); h = Math.Max(1, (int)(src.height * k));
            var prev = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, linear ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.sRGB);
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false, linear);
            try
            {
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                t.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                var px = t.GetPixels32();
                var o = new Color32[px.Length];
                for (int i = 0; i < o.Length; i++) o[i] = px[i];
                return o;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.Destroy(t);
            }
        }

        // the terrain's painted layers (grass, dirt, road...) blended by their masks into one picture
        static Texture2D BakeGround(TerrainData td, int outSize)
        {
            var layers = td.terrainLayers;
            if (layers == null || layers.Length == 0) return null;
            int nl = Math.Min(layers.Length, Math.Max(1, td.alphamapLayers));
            var size = td.size;
            var masks = new List<Color32[]>();
            int mw = 0, mh = 0;
            for (int i = 0; i * 4 < nl; i++)
            {
                var m = Pixels(td.GetAlphamapTexture(i), 4096, true, out mw, out mh);
                masks.Add(m);
            }
            var dif = new Color32[nl][];
            var dw = new int[nl]; var dh = new int[nl];
            var tile = new Vector2[nl]; var off = new Vector2[nl];
            for (int l = 0; l < nl; l++)
            {
                var L = layers[l];
                if (L == null) continue;
                dif[l] = Pixels(L.diffuseTexture, 1024, false, out dw[l], out dh[l]);
                tile[l] = L.tileSize; off[l] = L.tileOffset;
                if (tile[l].x <= 0.001f) tile[l].x = 1f;
                if (tile[l].y <= 0.001f) tile[l].y = 1f;
            }
            var outPx = new byte[outSize * outSize * 4];
            var wts = new float[nl];
            for (int py = 0; py < outSize; py++)
            {
                float v = (py + 0.5f) / outSize;
                for (int px = 0; px < outSize; px++)
                {
                    float u = (px + 0.5f) / outSize;
                    float total = 0f;
                    if (masks.Count > 0 && mw > 0)
                    {
                        int mi = Math.Min(mh - 1, (int)(v * mh)) * mw + Math.Min(mw - 1, (int)(u * mw));
                        for (int l = 0; l < nl; l++)
                        {
                            var m = masks[l / 4];
                            if (m == null) { wts[l] = 0f; continue; }
                            var c = m[mi];
                            byte b = (l % 4) == 0 ? c.r : (l % 4) == 1 ? c.g : (l % 4) == 2 ? c.b : c.a;
                            wts[l] = b / 255f; total += wts[l];
                        }
                    }
                    if (total <= 0.001f) { for (int l = 0; l < nl; l++) wts[l] = 0f; wts[0] = 1f; total = 1f; }
                    float R = 0, G = 0, B = 0;
                    float wx = u * size.x, wz = v * size.z;
                    for (int l = 0; l < nl; l++)
                    {
                        if (wts[l] <= 0f || dif[l] == null) continue;
                        float tu = (wx + off[l].x) / tile[l].x, tv = (wz + off[l].y) / tile[l].y;
                        tu -= Mathf.Floor(tu); tv -= Mathf.Floor(tv);
                        var c = dif[l][Math.Min(dh[l] - 1, (int)(tv * dh[l])) * dw[l] + Math.Min(dw[l] - 1, (int)(tu * dw[l]))];
                        float k = wts[l] / total;
                        R += c.r * k; G += c.g * k; B += c.b * k;
                    }
                    int o = (py * outSize + px) * 4;
                    outPx[o] = (byte)Mathf.Clamp(R, 0, 255); outPx[o + 1] = (byte)Mathf.Clamp(G, 0, 255);
                    outPx[o + 2] = (byte)Mathf.Clamp(B, 0, 255); outPx[o + 3] = 255;
                }
            }
            var tex = new Texture2D(outSize, outSize, TextureFormat.RGBA32, false);
            tex.LoadRawTextureData(outPx);
            return tex;
        }

        // trees painted on a terrain are not objects in the level, the terrain draws copies of a few models
        static void AddTrees(Terrain t, Job job, Vector3 center, float radius)
        {
            var td = t.terrainData;
            var protos = TreePrefabs(td);
            var inst = td.treeInstances;
            if (protos.Count == 0 || inst == null || inst.Length == 0) return;
            var size = td.size;
            var tpos = t.transform.position;
            bool all = float.IsInfinity(radius);
            // per tree model: its meshes, materials and where they sit inside the model
            var models = new List<(DiskMeshes.Data g, Material[] mats, Matrix4x4 rel, string name)>[protos.Count];
            for (int p = 0; p < protos.Count; p++)
            {
                var list = new List<(DiskMeshes.Data, Material[], Matrix4x4, string)>();
                models[p] = list;
                var prefab = protos[p];
                if (prefab == null) continue;
                var lower = LowerLods(prefab.GetComponentsInChildren<LODGroup>(true));
                var root = prefab.transform.worldToLocalMatrix;
                foreach (var r in prefab.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (lower.Contains(r.Pointer)) continue;
                    var mf = r.GetComponent<MeshFilter>();
                    if (mf == null || mf.sharedMesh == null) continue;
                    var g = Geo(mf.sharedMesh, -1, job, prefab.name);
                    if (g == null) continue;
                    list.Add((g, r.sharedMaterials.ToArray(), root * r.transform.localToWorldMatrix, prefab.name));
                }
            }
            int made = 0;
            for (int i = 0; i < inst.Length; i++)
            {
                var ti = inst[i];
                if (ti.prototypeIndex < 0 || ti.prototypeIndex >= models.Length) continue;
                var wp = tpos + Vector3.Scale(ti.position, size);
                if (!all && (wp - center).sqrMagnitude > radius * radius) continue;
                var m = Matrix4x4.TRS(wp, Quaternion.Euler(0f, ti.rotation * Mathf.Rad2Deg, 0f), new Vector3(ti.widthScale, ti.heightScale, ti.widthScale));
                foreach (var (g, mats, rel, name) in models[ti.prototypeIndex])
                    job.Parts.Add(ToPart(name, g, mats, job.ToRoot * m * rel, null));
                if (models[ti.prototypeIndex].Count > 0) made++;
            }
            job.Trees += made;
        }

        // the tree models of a terrain, read through il2cpp directly because the game's wrapper for them does not load
        static unsafe List<GameObject> TreePrefabs(TerrainData td)
        {
            var res = new List<GameObject>();
            var klass = Il2CppInterop.Runtime.IL2CPP.GetIl2CppClass("UnityEngine.TerrainModule.dll", "UnityEngine", "TerrainData");
            var pklass = Il2CppInterop.Runtime.IL2CPP.GetIl2CppClass("UnityEngine.TerrainModule.dll", "UnityEngine", "TreePrototype");
            if (klass == IntPtr.Zero || pklass == IntPtr.Zero) return res;
            var get = Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_method_from_name(klass, "get_treePrototypes", 0);
            var field = Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_field_from_name(pklass, "m_Prefab");
            if (get == IntPtr.Zero || field == IntPtr.Zero) return res;
            uint off = Il2CppInterop.Runtime.IL2CPP.il2cpp_field_get_offset(field);
            IntPtr exc = IntPtr.Zero;
            var arr = Il2CppInterop.Runtime.IL2CPP.il2cpp_runtime_invoke(get, td.Pointer, (void**)0, ref exc);
            if (exc != IntPtr.Zero || arr == IntPtr.Zero) return res;
            long n = (long)Il2CppInterop.Runtime.IL2CPP.il2cpp_array_length(arr);
            var data = (IntPtr*)((byte*)arr + 4 * IntPtr.Size);
            for (long i = 0; i < n; i++)
            {
                var o = data[i];
                if (o == IntPtr.Zero || Il2CppInterop.Runtime.IL2CPP.il2cpp_object_get_class(o) != pklass) { res.Add(null); continue; }
                var go = *(IntPtr*)((byte*)o + off);
                res.Add(go == IntPtr.Zero ? null : new GameObject(go));
            }
            return res;
        }

        static string F(float v) => v.ToString("0.######", Inv);

        static int Write(string dir, string name, List<Part> parts)
        {
            var obj = new StringBuilder();
            var mtl = new StringBuilder();
            using var file = new StreamWriter(Path.Combine(dir, name + ".obj"), false, new UTF8Encoding(false), 1 << 20);
            obj.AppendLine("# Road 96, " + name);
            obj.AppendLine("mtllib " + name + ".mtl");
            var matNames = new Dictionary<IntPtr, string>();
            int texCount = 0, baseV = 1;

            foreach (var p in parts)
            {
                obj.AppendLine("o " + Clean(p.Name));
                var nm = p.ToRoot.inverse.transpose;
                // only the vertices the faces use (a merged level mesh holds far more)
                var remap = new int[p.Verts.Length];
                for (int i = 0; i < remap.Length; i++) remap[i] = -1;
                var used = new List<int>();
                foreach (var tri0 in p.Subs) foreach (var k in tri0) if (remap[k] < 0) { remap[k] = used.Count; used.Add(k); }
                bool hasN = p.Normals != null && p.Normals.Length == p.Verts.Length;
                bool hasT = p.Uvs != null && p.Uvs.Length == p.Verts.Length;
                // Unity is left handed, OBJ is right handed: flip X and the face order
                foreach (var k in used)
                {
                    var w = p.ToRoot.MultiplyPoint3x4(p.Verts[k]);
                    obj.Append("v ").Append(F(-w.x)).Append(' ').Append(F(w.y)).Append(' ').Append(F(w.z)).AppendLine();
                }
                if (hasT) foreach (var k in used) obj.Append("vt ").Append(F(p.Uvs[k].x)).Append(' ').Append(F(p.Uvs[k].y)).AppendLine();
                if (hasN)
                    foreach (var k in used)
                    {
                        var w = nm.MultiplyVector(p.Normals[k]).normalized;
                        obj.Append("vn ").Append(F(-w.x)).Append(' ').Append(F(w.y)).Append(' ').Append(F(w.z)).AppendLine();
                    }

                for (int s = 0; s < p.Subs.Count; s++)
                {
                    var mat = p.Mats[s];
                    string mn = "none";
                    if (p.Tex != null)
                    {
                        mn = Clean(p.Name) + "_ground_" + matNames.Count;
                        matNames[new IntPtr(-1 - matNames.Count)] = mn;
                        var tf = mn + ".png";
                        try { File.WriteAllBytes(Path.Combine(dir, tf), ImageConversion.EncodeToPNG(p.Tex)); texCount++; }
                        catch (Exception e) { Plugin.Log.LogWarning("Ground picture: " + e.Message); tf = null; }
                        finally { UnityEngine.Object.Destroy(p.Tex); p.Tex = null; }
                        mtl.AppendLine("newmtl " + mn).AppendLine("Kd 1 1 1");
                        if (tf != null) mtl.AppendLine("map_Kd " + tf);
                        mtl.AppendLine();
                    }
                    else if (mat != null)
                    {
                        if (!matNames.TryGetValue(mat.Pointer, out mn))
                        {
                            mn = Clean(mat.name) + "_" + matNames.Count;
                            matNames[mat.Pointer] = mn;
                            texCount += WriteMaterial(dir, mn, mat, mtl);
                        }
                    }
                    obj.AppendLine("usemtl " + mn);
                    var tri = p.Subs[s];
                    for (int i = 0; i + 2 < tri.Length; i += 3)
                    {
                        obj.Append('f');
                        foreach (var k in new[] { tri[i + 2], tri[i + 1], tri[i] })
                        {
                            int idx = remap[k] + baseV;
                            obj.Append(' ').Append(idx);
                            if (hasT || hasN) obj.Append('/').Append(hasT ? idx.ToString(Inv) : "");
                            if (hasN) obj.Append('/').Append(idx);
                        }
                        obj.AppendLine();
                    }
                }
                baseV += used.Count;
                file.Write(obj);
                obj.Clear();
            }
            file.Write(obj);
            File.WriteAllText(Path.Combine(dir, name + ".mtl"), mtl.ToString());
            return texCount;
        }

        static readonly string[] ColorMaps = { "_BaseColorMap", "_MainTex", "_BaseMap", "_UnlitColorMap", "_Albedo" };
        static readonly string[] Colors = { "_BaseColor", "_Color", "_UnlitColor" };

        static int WriteMaterial(string dir, string mn, Material mat, StringBuilder mtl)
        {
            mtl.AppendLine("newmtl " + mn);
            var c = Color.white;
            bool found = false;
            foreach (var k in Colors) if (mat.HasProperty(k)) { c = mat.GetColor(k); found = true; break; }
            Texture other = null;
            if (!found) ShaderLook(mat, ref c, ref other);
            var lower = mat.name.ToLowerInvariant();
            if (lower.Contains("water") || lower.Contains("river") || lower.Contains("lake"))
            {
                mtl.AppendLine("Ns 900");
                mtl.AppendLine("Ks 0.5 0.5 0.5");
                if (!found && c.r > 0.9f && c.g > 0.9f && c.b > 0.9f) c = new Color(0.05f, 0.2f, 0.25f);
            }
            mtl.AppendLine($"Kd {F(c.r)} {F(c.g)} {F(c.b)}");
            if (c.a < 0.999f) mtl.AppendLine("d " + F(c.a));
            Texture tex = null;
            foreach (var k in ColorMaps)
                if (mat.HasProperty(k)) { tex = mat.GetTexture(k); if (tex != null) break; }
            if (tex == null) tex = other;
            if (tex == null) { mtl.AppendLine(); return 0; }
            var file = Clean(tex.name) + ".png";
            var path = Path.Combine(dir, file);
            if (!File.Exists(path))
            {
                var png = Png(tex);
                if (png == null) { mtl.AppendLine(); return 0; }
                File.WriteAllBytes(path, png);
            }
            mtl.AppendLine("map_Kd " + file);
            mtl.AppendLine();
            return 1;
        }

        // a shader the toolkit does not know: take the colour that best sounds like the surface colour
        // (water has a deep and a shallow colour) and the first picture that is not a normal or mask map
        static void ShaderLook(Material mat, ref Color c, ref Texture tex)
        {
            try
            {
                var sh = mat.shader;
                if (sh == null) return;
                int n = sh.GetPropertyCount();
                int best = -1;
                for (int i = 0; i < n; i++)
                {
                    var name = sh.GetPropertyName(i);
                    var lname = name.ToLowerInvariant();
                    var type = sh.GetPropertyType(i);
                    if (type == UnityEngine.Rendering.ShaderPropertyType.Color)
                    {
                        if (lname.Contains("emiss") || lname.Contains("spec") || lname.Contains("foam") || lname.Contains("fresnel")) continue;
                        int score = lname.Contains("deep") ? 5 : lname.Contains("water") ? 4 : lname.Contains("shallow") ? 3
                            : lname.Contains("albedo") || lname.Contains("main") || lname.Contains("base") ? 2
                            : lname.Contains("color") || lname.Contains("colour") || lname.Contains("tint") ? 1 : 0;
                        if (score > best) { best = score; c = mat.GetColor(name); }
                    }
                    else if (type == UnityEngine.Rendering.ShaderPropertyType.Texture && tex == null)
                    {
                        if (lname.Contains("normal") || lname.Contains("bump") || lname.Contains("mask") || lname.Contains("noise")
                            || lname.Contains("flow") || lname.Contains("height") || lname.Contains("detail")) continue;
                        try { var t = mat.GetTexture(name); if (t != null && t.TryCast<Texture2D>() != null) tex = t; } catch { }
                    }
                }
                c.a = 1f;
            }
            catch { }
        }

        // any texture to PNG bytes, by drawing it into a texture we can read
        internal static byte[] Png(Texture src, Rect? uv = null, int maxSize = 4096)
        {
            if (src == null) return null;
            RenderTexture rt = null;
            var prev = RenderTexture.active;
            Texture2D t = null;
            try
            {
                var r = uv ?? new Rect(0, 0, 1, 1);
                int w = Math.Max(1, (int)(r.width * src.width)), h = Math.Max(1, (int)(r.height * src.height));
                float k = Math.Min(1f, (float)maxSize / Math.Max(w, h));
                w = Math.Max(1, (int)(w * k)); h = Math.Max(1, (int)(h * k));
                rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Graphics.Blit(src, rt, new Vector2(r.width, r.height), new Vector2(r.x, r.y));
                RenderTexture.active = rt;
                t = new Texture2D(w, h, TextureFormat.RGBA32, false);
                t.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                t.Apply();
                return ImageConversion.EncodeToPNG(t);
            }
            catch (Exception e) { Plugin.Log.LogWarning("PNG copy failed for " + src.name + ": " + e.Message); return null; }
            finally
            {
                RenderTexture.active = prev;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (t != null) UnityEngine.Object.Destroy(t);
            }
        }

        internal static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "unnamed";
            var sb = new StringBuilder();
            foreach (var ch in s) sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.' ? ch : '_');
            return sb.ToString();
        }
    }
}
