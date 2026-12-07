using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

public static class MondstadtTrackDetailEnhancer
{
    private const string Menu = "Tools/Enhance 5 Mondstadt Tracks (Non-Destructive)";
    private const string DetailGroup = "Details_Batch8";
    private const string TrackFolder = "Assets/Prefabs/TrackSegments/";
    private const string ReportPath = "Library/MondstadtTrackDetailEnhancer.txt";
    private const float Margin = .30f;
    private static readonly string[] TrackNames = {
        "Track_01_CommercialStreet", "Track_02_WindmillPlaza", "Track_03_CiderLakeBridge",
        "Track_04_DawnWinery", "Track_05_CityWallDefense"
    };
    private static readonly string[] DetailNames = {
        "Prop_LakeRockCluster", "Prop_WoodenBoat", "Prop_GrassFlowerPatch", "Prop_WoodenBench", "Prop_StandingBanner"
    };

    [MenuItem(Menu, true)]
    private static bool CanEnhance() => !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;

    [MenuItem(Menu)]
    public static void Enhance()
    {
        if (!CanEnhance()) throw new InvalidOperationException("Run the enhancer in Edit Mode after compilation.");
        var sources = DetailNames.ToDictionary(n => n, FindDetail);
        var paths = TrackNames.Select(n => TrackFolder + n + ".prefab").ToArray();
        var stage = PrefabStageUtility.GetCurrentPrefabStage();
        if (stage != null && stage.scene.isDirty &&
            (paths.Contains(stage.assetPath) || sources.Values.Any(s => AssetDatabase.GetAssetPath(s) == stage.assetPath)))
            throw new InvalidOperationException("Save your current Prefab Mode edits before running the enhancer.");

        var originals = paths.ToDictionary(p => p, File.ReadAllBytes);
        var started = new List<string>();
        var log = new StringBuilder();
        var summary = new StringBuilder();
        foreach (var s in sources) log.AppendLine(s.Key + "  " + AssetDatabase.GetAssetPath(s.Value));
        try
        {
            for (int i = 0; i < paths.Length; ++i)
            {
                string path = paths[i];
                if (!originals[path].SequenceEqual(File.ReadAllBytes(path)))
                    throw new IOException("Track changed since preflight: " + path);
                var root = PrefabUtility.LoadPrefabContents(path);
                int expected;
                try
                {
                    var env = Direct(root.transform, "Environment", true);
                    var floor = Direct(root.transform, "Base", true);
                    var water = i == 2 ? WaterSurface.Read(root.transform, floor) : null;
                    var details = Direct(env, DetailGroup, false);
                    if (details == null)
                    {
                        var group = new GameObject(DetailGroup);
                        SceneManager.MoveGameObjectToScene(group, root.scene);
                        group.transform.SetParent(env, false);
                        details = group.transform;
                    }
                    else
                    {
                        // Only the children of this dedicated node belong to this tool.
                        for (int j = details.childCount - 1; j >= 0; --j)
                            Object.DestroyImmediate(details.GetChild(j).gameObject);
                    }

                    var context = new Layout(root.transform, floor, details, sources, water, log);
                    log.AppendLine("\n" + TrackNames[i]);
                    if (water != null)
                        log.AppendLine("Water Y (track space): left=" + F(water.HeightAt(-14, 20)) +
                                       ", right=" + F(water.HeightAt(14, 20)));
                    PlaceTheme(i + 1, context);
                    expected = context.Finish(summary);
                    if (!originals[path].SequenceEqual(File.ReadAllBytes(path)))
                        throw new IOException("Track changed during planning: " + path);
                    started.Add(path);
                    PrefabUtility.SaveAsPrefabAsset(root, path, out bool ok);
                    if (!ok) throw new IOException("Could not save " + path);
                }
                finally { PrefabUtility.UnloadPrefabContents(root); }

                // Check the serialized nested sources, geometry and clearance again on disk.
                var saved = PrefabUtility.LoadPrefabContents(path);
                try { CheckSaved(saved.transform, sources, expected); }
                finally { PrefabUtility.UnloadPrefabContents(saved); }
            }
            File.WriteAllText(ReportPath, summary.ToString() + "\n" + log, new UTF8Encoding(false));
            Debug.Log("[Mondstadt Batch 8] Saved and checked five tracks.\n" + summary + "\n" + ReportPath);
        }
        catch
        {
            // The menu runs synchronously on the editor thread. Restore the captured bytes
            // and retain .meta GUIDs if a later save/validation fails.
            foreach (string path in started)
            {
                File.WriteAllBytes(path, originals[path]);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            }
            throw;
        }
    }

    private static GameObject FindDetail(string name)
    {
        string preferred = "Assets/Prefabs/" + name + ".prefab";
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(preferred);
        if (prefab) return prefab;
        var paths = AssetDatabase.FindAssets(name + " t:Prefab", new[] { "Assets" })
            .Select(AssetDatabase.GUIDToAssetPath)
            .Where(p => string.Equals(Path.GetFileName(p), name + ".prefab", StringComparison.Ordinal)).ToArray();
        if (paths.Length != 1) throw new InvalidOperationException("Expected one prefab named " + name + ": " + string.Join(", ", paths));
        return AssetDatabase.LoadAssetAtPath<GameObject>(paths[0]);
    }

    private static string F(float n) => n.ToString("0.###", CultureInfo.InvariantCulture);

    private static Transform Direct(Transform parent, string name, bool required)
    {
        Transform match = null;
        foreach (Transform child in parent)
        {
            if (child.name != name) continue;
            if (match != null) throw new InvalidOperationException("Duplicate child " + parent.name + "/" + name);
            match = child;
        }
        if (required && match == null) throw new InvalidOperationException("Missing " + parent.name + "/" + name);
        return match;
    }

    private sealed class Footprint
    {
        public readonly Rect area;
        public readonly string owner;
        public Footprint(Rect area, string owner) { this.area = area; this.owner = owner; }
    }

    private static Rect RendererXZ(Renderer r, Transform track)
    {
        // Include the entire renderer AABB, even for overhangs and inactive decoration.
        Bounds b = r.bounds;
        Vector3 lo = b.min, hi = b.max;
        Vector2 min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
        Vector2 max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
        for (int k = 0; k < 8; ++k)
        {
            Vector3 world = new Vector3((k & 1) == 0 ? lo.x : hi.x, (k & 2) == 0 ? lo.y : hi.y, (k & 4) == 0 ? lo.z : hi.z);
            Vector3 local = track.InverseTransformPoint(world);
            var p = new Vector2(local.x, local.z);
            min = Vector2.Min(min, p);
            max = Vector2.Max(max, p);
        }
        return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
    }

    private static List<Footprint> Occupied(Transform track, Transform floor, Transform details)
    {
        var list = new List<Footprint>();
        foreach (var r in track.GetComponentsInChildren<Renderer>(true))
        {
            if (r.transform.IsChildOf(floor) || r.transform.IsChildOf(details)) continue;
            list.Add(new Footprint(RendererXZ(r, track), r.name));
        }
        return list;
    }

    private static Rect Hull(Transform item, Transform track)
    {
        var rs = item.GetComponentsInChildren<Renderer>(true);
        if (rs.Length == 0) throw new InvalidOperationException("Missing renderer on " + item.name);
        var box = RendererXZ(rs[0], track);
        for (int i = 1; i < rs.Length; ++i)
        {
            var r = RendererXZ(rs[i], track);
            box = Rect.MinMaxRect(Mathf.Min(box.xMin,r.xMin), Mathf.Min(box.yMin,r.yMin),
                                  Mathf.Max(box.xMax,r.xMax), Mathf.Max(box.yMax,r.yMax));
        }
        if (!(box.width > 0 && box.height > 0)) throw new InvalidOperationException("Empty geometry: " + item.name);
        return box;
    }

    private static bool Near(Rect a, Rect b) =>
        a.xMin < b.xMax + Margin && b.xMin < a.xMax + Margin &&
        a.yMin < b.yMax + Margin && b.yMin < a.yMax + Margin;

    private static bool InZone(Rect b, string asset)
    {
        float inner = b.xMin > 0 ? b.xMin : -b.xMax;
        float outer = Mathf.Max(Mathf.Abs(b.xMin), Mathf.Abs(b.xMax));
        if (!(inner > 4.6f && b.yMin >= 1.5f && b.yMax <= 38.5f)) return false;
        if (asset == "Prop_GrassFlowerPatch") return inner >= 7.5f && outer <= 19.5f;
        if (asset == "Prop_LakeRockCluster" || asset == "Prop_WoodenBoat") return inner >= 7.5f && outer <= 26f;
        return true;
    }

    private static void CheckSaved(Transform root, Dictionary<string, GameObject> sources, int expected)
    {
        var env = Direct(root, "Environment", true);
        var details = Direct(env, DetailGroup, true);
        var used = Occupied(root, Direct(root, "Base", true), details);
        if (details.childCount != expected) throw new InvalidOperationException("Saved detail count mismatch in " + root.name);
        foreach (Transform child in details)
        {
            string path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(child.gameObject);
            string asset = Path.GetFileNameWithoutExtension(path);
            if (!PrefabUtility.IsAnyPrefabInstanceRoot(child.gameObject) || string.IsNullOrEmpty(asset) ||
                !sources.ContainsKey(asset) || AssetDatabase.GetAssetPath(sources[asset]) != path)
                throw new InvalidOperationException("Lost nested prefab link on " + child.name);
            Rect rect = Hull(child, root);
            if (!InZone(rect, asset) || used.Any(p => Near(rect, p.area)))
                throw new InvalidOperationException("Saved detail clearance failed: " + root.name + "/" + child.name);
            used.Add(new Footprint(rect, child.name));
        }
    }



private sealed class Layout
    {
        private readonly Transform root, details;
        private readonly Dictionary<string,GameObject> sources;
        private readonly List<Footprint> used;
        private readonly Dictionary<string,List<Vector3>> anchors = new Dictionary<string,List<Vector3>>();
        private readonly WaterSurface water;
        private readonly StringBuilder log;
        private readonly Dictionary<string,int> counts = DetailNames.ToDictionary(n => n, n => 0);
        private readonly GameObject[] pending = new GameObject[2];
        private string asset, id, firstConflict;
        private float preferredZ;
        private int slots, boundaryTrials, collisionTrials, adjusted, shiftedZ, skipped, collidedSlots;
        private bool open;

        public Layout(Transform root, Transform floor, Transform details, Dictionary<string,GameObject> sources,
                      WaterSurface water, StringBuilder log)
        {
            this.root = root;
            this.details = details;
            this.sources = sources;
            this.water = water;
            this.log = log;
            used = Occupied(root, floor, details);
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t.IsChildOf(details) || !PrefabUtility.IsAnyPrefabInstanceRoot(t.gameObject)) continue;
                string path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(t.gameObject);
                if (string.IsNullOrEmpty(path)) continue;
                string name = Path.GetFileNameWithoutExtension(path);
                if (!anchors.TryGetValue(name,out var list)) anchors[name] = list = new List<Vector3>();
                list.Add(root.InverseTransformPoint(t.position));
            }
        }

        public Vector3 Anchor(string name, Vector3 fallback)
        {
            if (!anchors.TryGetValue(name,out var points)) return fallback;
            return points.OrderBy(p => (p-fallback).sqrMagnitude).First();
        }

        public float WaterAt(float x,float z) => water.HeightAt(x,z);
        public IEnumerable<Rect> Rectangles => used.Select(p => p.area);

        public void Request(string name, string label, float z)
        {
            if (open) throw new InvalidOperationException("Unfinished slot " + id);
            asset = name;
            id = label;
            preferredZ = z;
            firstConflict = "";
            slots = 1;
            boundaryTrials = collisionTrials = 0;
            open = true;
        }

        private GameObject Candidate(int i, string name, float x,float y,float z,float yaw,float scale)
        {
            if (!open || asset != name) throw new InvalidOperationException("Unexpected placement " + name);
            if (!pending[i]) pending[i] = (GameObject)PrefabUtility.InstantiatePrefab(sources[name],details);
            Transform t = pending[i].transform;
            var orientation = Quaternion.Euler(0, yaw, 0);
            t.SetPositionAndRotation(root.TransformPoint(new Vector3(x,y,z)), root.rotation * orientation);
            // Match scale in track units, including a transformed Environment/Details node.
            var basis = root.worldToLocalMatrix * details.localToWorldMatrix * Matrix4x4.Rotate(t.localRotation);
            var target = sources[name].transform.localScale * scale;
            t.localScale = new Vector3(target.x/basis.MultiplyVector(Vector3.right).magnitude,
                                       target.y/basis.MultiplyVector(Vector3.up).magnitude,
                                       target.z/basis.MultiplyVector(Vector3.forward).magnitude);
            return pending[i];
        }

        private bool Clear(Rect rect)
        {
            if (!InZone(rect, asset)) { ++boundaryTrials; return false; }
            foreach (var p in used)
                if (Near(rect,p.area))
                {
                    if (collisionTrials++ == 0) firstConflict = p.owner;
                    return false;
                }
            return true;
        }

        public bool Try(string name,float x,float y,float z,float yaw,float scale)
        {
            Rect rect = Hull(Candidate(0,name,x,y,z,yaw,scale).transform,root);
            if (!Clear(rect)) return false;
            Accept(0,rect,"");
            EndSlot(z);
            return true;
        }

        public bool Pair(string name,float absX,float y,float z,float leftYaw,float rightYaw)
        {
            slots = 2;
            Rect left = Hull(Candidate(0,name,-absX,y,z,leftYaw,1).transform,root);
            Rect right = Hull(Candidate(1,name,absX,y,z,rightYaw,1).transform,root);
            if (!Clear(left) || !Clear(right) || Near(left,right)) return false;
            Accept(0,left,"_L");
            Accept(1,right,"_R");
            EndSlot(z);
            return true;
        }

        private void Accept(int i, Rect rect, string suffix)
        {
            GameObject go = pending[i];
            go.name = asset + "_" + id + suffix;
            PrefabUtility.RecordPrefabInstancePropertyModifications(go.transform);
            PrefabUtility.RecordPrefabInstancePropertyModifications(go);
            var p = root.InverseTransformPoint(go.transform.position);
            log.AppendLine("  placed " + go.name + "  XYZ " + F(p.x) + ", " + F(p.y) + ", " + F(p.z));
            used.Add(new Footprint(rect, go.name));
            ++counts[asset];
            pending[i] = null;
        }

        private void EndSlot(float z)
        {
            if (collisionTrials > 0) collidedSlots += slots;
            if (boundaryTrials + collisionTrials > 0) adjusted += slots;
            if (Mathf.Abs(z-preferredZ) > .005f) shiftedZ += slots;
            if (boundaryTrials + collisionTrials > 0 || Mathf.Abs(z-preferredZ) > .005f)
                log.AppendLine("    preferredZ=" + F(preferredZ) + ", actualZ=" + F(z) +
                    ", overlapTrials=" + collisionTrials + ", boundaryTrials=" + boundaryTrials + ", firstOverlap=" + firstConflict);
            open = false;
        }

        public void Skip(string name,string label)
        {
            if (!open || name != asset || label != id) throw new InvalidOperationException("Unexpected skip " + label);
            for (int i=0;i<pending.Length;++i)
                if (pending[i]) { Object.DestroyImmediate(pending[i]); pending[i] = null; }
            skipped += slots;
            if (collisionTrials > 0) collidedSlots += slots;
            log.AppendLine("  SKIPPED " + label + " x" + slots + " overlapTrials=" + collisionTrials +
                           ", boundaryTrials=" + boundaryTrials + ", firstOverlap=" + firstConflict);
            open = false;
        }

        public int Finish(StringBuilder summary)
        {
            if (open) throw new InvalidOperationException("Unfinished placement " + id);
            int n = counts.Values.Sum();
            if (n != details.childCount) throw new InvalidOperationException("Unaccounted detail in " + root.name);
            summary.AppendLine(root.name + "  " + string.Join(", ", counts.Where(k => k.Value>0).Select(k => k.Key+"="+k.Value)) +
                "  total=" + n + ", overlapAffected=" + collidedSlots + ", resited=" + adjusted +
                ", changedZ=" + shiftedZ + ", skipped=" + skipped);
            return n;
        }
    }


    // Sample the lake submesh itself. The bridge renderer also contains the deck, walls
    // and white foam. Its overall bounds and its BoxCollider cannot locate the waterline.
    private sealed class WaterSurface
    {
        private readonly System.Collections.Generic.List<Vector3> faces =
            new System.Collections.Generic.List<Vector3>();

        public static WaterSurface Read(Transform root, Transform baseGroup)
        {
            var water = new WaterSurface();
            foreach (var filter in baseGroup.GetComponentsInChildren<MeshFilter>(true))
            {
                var renderer = filter.GetComponent<MeshRenderer>();
                var mesh = filter.sharedMesh;
                if (!renderer || !mesh) continue;
                var materials = renderer.sharedMaterials;
                var toTrack = root.worldToLocalMatrix * filter.transform.localToWorldMatrix;
                for (int slot = 0; slot < Mathf.Min(materials.Length, mesh.subMeshCount); slot++)
                {
                    if (!IsLake(materials[slot])) continue;
                    // The model importer has Read/Write disabled. The editor-only API
                    // provides read access without altering its import settings.
                    using (var snapshot = UnityEditor.MeshUtility.AcquireReadOnlyMeshData(mesh))
                    {
                        var data = snapshot[0];
                        var section = data.GetSubMesh(slot);
                        if (section.topology != MeshTopology.Triangles) continue;
                        using (var vertices = new Unity.Collections.NativeArray<Vector3>(data.vertexCount, Unity.Collections.Allocator.Temp))
                        using (var indices = new Unity.Collections.NativeArray<int>(section.indexCount, Unity.Collections.Allocator.Temp))
                        {
                            data.GetVertices(vertices);
                            data.GetIndices(indices, slot, true);
                            for (int i = 0; i + 2 < indices.Length; i += 3)
                            {
                                var a = toTrack.MultiplyPoint3x4(vertices[indices[i]]);
                                var b = toTrack.MultiplyPoint3x4(vertices[indices[i + 1]]);
                                var c = toTrack.MultiplyPoint3x4(vertices[indices[i + 2]]);
                                var normal = Vector3.Cross(b - a, c - a);
                                if (Mathf.Abs(normal.y) < 1e-6f || normal.y * normal.y < .95f * normal.sqrMagnitude)
                                    continue;
                                water.faces.Add(a);
                                water.faces.Add(b);
                                water.faces.Add(c);
                            }
                        }
                    }
                }
            }
            if (water.faces.Count == 0)
                throw new System.InvalidOperationException("No water polygons with Mat_Lake_Water or lake palette color #59B8D9 under " + baseGroup.name);
            return water;
        }

        private static bool IsLake(Material mat)
        {
            if (!mat) return false;
            if (string.Equals(mat.name, "Mat_Lake_Water", System.StringComparison.OrdinalIgnoreCase)) return true;
            // Also support a project remap to a differently named URP Lit/Standard
            // material with the same lake color.
            string property = mat.HasProperty("_BaseColor") ? "_BaseColor" : "_Color";
            if (!mat.HasProperty(property)) return false;
            var c = mat.GetColor(property);
            var target = new Color(89f/255, 184f/255, 217f/255);
            return ColorMatches(c, target) || ColorMatches(c, target.linear);
        }

        private static bool ColorMatches(Color a, Color b)
        {
            return Mathf.Abs(a.r-b.r) < .012f && Mathf.Abs(a.g-b.g) < .012f && Mathf.Abs(a.b-b.b) < .012f;
        }

        public float HeightAt(float x, float z)
        {
            float highest = float.NegativeInfinity;
            for (int i = 0; i < faces.Count; i += 3)
            {
                var a = faces[i];
                var ab = faces[i+1] - a;
                var ac = faces[i+2] - a;
                float den = ab.x * ac.z - ac.x * ab.z;
                float u = ((x-a.x) * ac.z - ac.x * (z-a.z)) / den;
                float v = (ab.x * (z-a.z) - (x-a.x) * ab.z) / den;
                if (u >= -1e-5f && v >= -1e-5f && u+v <= 1.00001f)
                    highest = Mathf.Max(highest, a.y + u*ab.y + v*ac.y);
            }
            // The closed lake slabs have two caps. The topmost cap is the waterline.
            if (float.IsNegativeInfinity(highest))
                throw new System.InvalidOperationException($"No lake surface at track position ({x:F2}, {z:F2}).");
            return highest;
        }
    }


    // Source prefabs have identity rotation. Their imported front is +Z: the bench
    // backrest and the banner mast sit on the -Z side of their respective meshes.
    private const string Flowers8 = "Prop_GrassFlowerPatch", Bench8 = "Prop_WoodenBench",
                         Banner8 = "Prop_StandingBanner", Rock8 = "Prop_LakeRockCluster", Boat8 = "Prop_WoodenBoat";

    private static IEnumerable<float> Stations8(float preferred, float step, int steps, float low, float high)
    {
        for (int i = 0; i <= 2 * steps; i++)
        {
            int offset = (i + 1) / 2 * (i % 2 == 1 ? 1 : -1);
            float z = preferred + offset * step;
            if (z >= low && z <= high) yield return z;
        }
    }

    private static void Flags8(Layout c, string slot, float x, float preferred, bool faceStreet = false)
    {
        c.Request(Banner8, slot, preferred);
        foreach (float z in Stations8(preferred, .35f, 12, 1.8f, 38.2f))
            if (c.Pair(Banner8, x, .25f, z, faceStreet ? 105 : 180, faceStreet ? -105 : 180)) return;
        c.Skip(Banner8, slot);
    }

    private static float Face8(Vector2 from, Vector2 target)
    {
        Vector2 d = target - from;
        return Mathf.Atan2(d.x, d.y) * Mathf.Rad2Deg;
    }

    private static void Seat8(Layout c, string slot, float x, float preferred, Vector3? focus = null,
                              float? alternateX = null)
    {
        c.Request(Bench8, slot, preferred);
        foreach (float seatX in alternateX.HasValue ? new[] { x, alternateX.Value } : new[] { x })
        {
            foreach (float z in Stations8(preferred, .45f, 11, 2.5f, 37.5f))
            {
                float yaw = focus.HasValue
                    ? Face8(new Vector2(seatX, z), new Vector2(focus.Value.x, focus.Value.z))
                    : (seatX < 0 ? 90f : -90f);
                if (c.Try(Bench8, seatX, .25f, z, yaw, 1)) return;
            }
        }
        c.Skip(Bench8, slot);
    }

    private static float Between8(System.Random random, float min, float max)
    {
        return Mathf.Lerp(min, max, (float)random.NextDouble());
    }

    // Transforming the 1.80 x 1.50 m flower prefab's local AABB by a yaw gives
    // these projected half-extents. Try checks the actual instance again before accepting it.
    private static bool MeadowGap8(Layout c, int side, Vector2 desired, float innerX, float outerX,
                                   float yaw, float scale, float padding)
    {
        float sin = Mathf.Abs(Mathf.Sin(yaw * Mathf.Deg2Rad));
        float cos = Mathf.Abs(Mathf.Cos(yaw * Mathf.Deg2Rad));
        float hx = (.90f * cos + .75f * sin) * scale;
        float hz = (.90f * sin + .75f * cos) * scale;
        float lowX = Mathf.Max(innerX, 7.5f + hx + .001f);
        float highX = Mathf.Min(outerX, 19.5f - hx - .001f);
        float lowZ = 1.5f + hz + .001f, highZ = 38.5f - hz - .001f;
        if (lowX > highX) return false;

        float wantedX = Mathf.Abs(desired.x);
        var cuts = new List<float> {lowX, highX, Mathf.Clamp(wantedX, lowX, highX)};
        var blocked = new List<Rect>();
        foreach (Rect b in c.Rectangles)
        {
            // Mirror the left side into positive coordinates; expand the original
            // footprint once by half the new model and by the requested clearance.
            float a = (side > 0 ? b.xMin : -b.xMax) - hx - padding;
            float d = (side > 0 ? b.xMax : -b.xMin) + hx + padding;
            if (d < lowX || a > highX) continue;
            blocked.Add(Rect.MinMaxRect(a, b.yMin - hz - padding, d, b.yMax + hz + padding));
            if (a > lowX && a < highX) cuts.Add(a);
            if (d > lowX && d < highX) cuts.Add(d);
        }
        // Feasibility changes only at an obstacle edge. At each X slice merge its
        // blocked Z intervals, then choose the nearest position in each open gap.
        blocked.Sort((a,b) => a.yMin.CompareTo(b.yMin));
        var positions = new List<Vector2>();
        foreach (float x in cuts.Distinct())
        {
            float last = lowZ;
            foreach (Rect b in blocked)
            {
                if (x <= b.xMin || x >= b.xMax || b.yMax <= last) continue;
                float end = Mathf.Min(highZ, b.yMin);
                if (last <= end)
                    positions.Add(new Vector2(side * x, Mathf.Clamp(desired.y, last, end)));
                last = Mathf.Max(last, b.yMax);
                if (last > highZ) break;
            }
            if (last <= highZ)
                positions.Add(new Vector2(side * x, Mathf.Clamp(desired.y, last, highZ)));
        }
        var target = new Vector2(side * wantedX, desired.y);
        foreach (var pos in positions.OrderBy(p => (p-target).sqrMagnitude))
            if (c.Try(Flowers8, pos.x, .21f, pos.y, yaw, scale)) return true;
        return false;
    }

    private static void Meadow8(Layout c, int theme, float minX, float maxX, float minScale,
                                float maxScale, params Vector2[] sites)
    {
        var random = new System.Random(80329 + theme);
        for (int i = 0; i < sites.Length; i++)
        {
            var initial = sites[i];
            int side = initial.x < 0 ? -1 : 1;
            string slot = "Meadow" + (i + 1).ToString("00");
            c.Request(Flowers8, slot, initial.y);
            float yaw = Between8(random, 0, 360), scale = Between8(random, minScale, maxScale);
            bool placed = false;
            foreach (float z in Stations8(initial.y, .46f, 6, 2.2f, 37.8f))
                if (c.Try(Flowers8, initial.x, .21f, z, yaw, scale)) { placed = true; break; }

            int quadrant = random.Next(4);
            foreach (int bank in new[] {side, -side})
            {
                if (placed) break;
                placed = MeadowGap8(c, bank, initial, minX, maxX, yaw, scale, Margin + .02f);
                // Tight gaps: either of the two orthogonal directions gives the smallest
                // possible rectangle. The full size/rotation range was tried first.
                for (int turn = 0; turn < 2 && !placed; turn++)
                    placed = MeadowGap8(c, bank, initial, minX, maxX,
                                        (quadrant + turn) * 90f, minScale, Margin + .001f);
            }
            if (!placed) c.Skip(Flowers8, slot);
        }
    }

    private static void WaterDetail8(Layout c, string asset, string slot, float x, float z,
                                     float yaw, float scale)
    {
        bool isBoat = asset == Boat8;
        c.Request(asset, slot, z);
        foreach (float trial in Stations8(z, .65f, 9, isBoat ? 10f : 7f, isBoat ? 30f : 33f))
        {
            float waterY = c.WaterAt(x, trial);
            if (c.Try(asset, x, waterY - (isBoat ? .08f : .15f), trial, yaw, scale)) return;
        }
        c.Skip(asset, slot);
    }

    private static void PlaceTheme(int index, Layout c)
    {
        switch (index)
        {
            case 1:
                Flags8(c, "Entry", 5.6f, 3.5f);
                Seat8(c, "TavernSide", -6.55f, 19.4f);
                Seat8(c, "ShopSide", 6.45f, 12.9f);
                Seat8(c, "CafeSide", 6.65f, 30.2f);
                Meadow8(c, 1, 7.8f, 16.5f, .85f, 1.2f,
                    new Vector2(-16.3f, 37.1f), new Vector2(9.3f, 9.5f),
                    new Vector2(-12.8f, 14.3f), new Vector2(10.0f, 20.3f),
                    new Vector2(-15.2f, 25.5f), new Vector2(16.4f, 10.3f),
                    new Vector2(-8.5f, 28.1f), new Vector2(8.6f, 21.4f),
                    new Vector2(-12.0f, 2.9f), new Vector2(15.2f, 30.4f),
                    new Vector2(-14.4f, 11.2f), new Vector2(13.5f, 36.6f));
                break;
            case 2:
                Flags8(c, "Entry", 5.8f, 3.5f);
                Flags8(c, "Exit", 5.8f, 36.5f);
                var mill = c.Anchor("Mondstadt_Windmill", new Vector3(-12, .25f, 20));
                var fountain = c.Anchor("Prop_StoneFountain", new Vector3(12, .25f, 20));
                Seat8(c, "MillApproach", -6.8f, mill.z - 3.8f);
                Seat8(c, "MillTerrace", -7.1f, mill.z + 3.9f);
                Seat8(c, "FountainNear", Mathf.Clamp(fountain.x - 3.6f, 7f, 15f), fountain.z - 2.4f, fountain, 6.8f);
                Seat8(c, "FountainFar", Mathf.Clamp(fountain.x + 3.6f, 9f, 17.8f), fountain.z + 1.8f, fountain, 7.1f);
                break;
            case 3:
                var firstArch = c.Anchor("Mondstadt_StoneArch", new Vector3(0, .25f, 3));
                var lastArch = c.Anchor("Mondstadt_StoneArch", new Vector3(0, .25f, 37));
                Flags8(c, "EntryArch", 5.3f, firstArch.z + 1.9f);
                Flags8(c, "ExitArch", 5.3f, lastArch.z - 1.9f);
                WaterDetail8(c, Boat8, "WestSkiff", -16.0f, 12.6f, 27f, 1);
                WaterDetail8(c, Boat8, "WestTender", -12.4f, 27.6f, -34f, 1);
                WaterDetail8(c, Boat8, "EastSkiff", 17.8f, 22.1f, 151f, 1);
                var lakeRandom = new System.Random(8303);
                var reefs = new[] {new Vector2(-11.8f, 8.4f), new Vector2(15.2f, 8.9f),
                    new Vector2(-20.8f, 17.6f), new Vector2(12.3f, 16.3f),
                    new Vector2(-16.4f, 23.7f), new Vector2(21.2f, 27.5f), new Vector2(-20.5f, 31.3f),
                    new Vector2(14.1f, 32.1f)};
                for (int i = 0; i < reefs.Length; i++)
                    WaterDetail8(c, Rock8, "Reef" + (i + 1).ToString("00"), reefs[i].x, reefs[i].y,
                                 Between8(lakeRandom, 0, 360), Between8(lakeRandom, .85f, 1.35f));
                break;
            case 4:
                Flags8(c, "Entry", 5.5f, 3.5f);
                var manor = c.Anchor("Mondstadt_Tavern", new Vector3(13, .21f, 20));
                float porchSide = manor.x < 0 ? -1 : 1;
                Seat8(c, "ManorApproach", porchSide * 6.65f, manor.z - 3.3f);
                Seat8(c, "ManorGate", porchSide * 6.65f, manor.z + 3.4f);
                Meadow8(c, 4, 7.8f, 17.5f, .8f, 1.25f,
                    new Vector2(-9.6f, 26.5f), new Vector2(17.4f, 22.7f),
                    new Vector2(-14.7f, 13.8f), new Vector2(9.5f, 26.8f),
                    new Vector2(-16.9f, 13.9f), new Vector2(11.47f, 8.4f),
                    new Vector2(-13.4f, 11.5f), new Vector2(13.65f, 15.0f),
                    new Vector2(-9.45f, 13.6f), new Vector2(11.48f, 29.7f),
                    new Vector2(-11.46f, 5.0f), new Vector2(9.4f, 11.9f),
                    new Vector2(-11.47f, 31.7f), new Vector2(14.75f, 36.5f),
                    new Vector2(-14.9f, 24.6f), new Vector2(16.9f, 3.3f));
                break;
            case 5:
                foreach (float z in new[] {4.5f, 14.5f, 25.5f, 35.5f})
                    Flags8(c, "Wall" + Mathf.FloorToInt(z).ToString("00"), 6.6f, z, true);
                Seat8(c, "WestWatch", -6.8f, 10.9f);
                Seat8(c, "EastWatch", 6.8f, 16.8f);
                Seat8(c, "WestGate", -6.8f, 33.7f);
                Seat8(c, "EastGate", 6.8f, 28.1f);
                Meadow8(c, 5, 11f, 17f, .85f, 1.2f,
                    new Vector2(-13.8f, 3.4f), new Vector2(14.0f, 4.0f),
                    new Vector2(-12.0f, 12.0f), new Vector2(14.4f, 20.8f),
                    new Vector2(-14.1f, 21.6f), new Vector2(12.8f, 27.0f),
                    new Vector2(-15.7f, 35.3f), new Vector2(16.7f, 36.9f));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(index));
        }
    }

}
