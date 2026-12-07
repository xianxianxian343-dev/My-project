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

public static partial class MondstadtTrackBuilder
{
    private const string SourceFolder = "Assets/Prefabs";
    private const string Destination = SourceFolder + "/TrackSegments";
    private const string MenuPath = "Tools/Build 5 Mondstadt Track Segments";
    private static readonly string[] SegmentNames = {
        "Track_01_CommercialStreet", "Track_02_WindmillPlaza", "Track_03_CiderLakeBridge",
        "Track_04_DawnWinery", "Track_05_CityWallDefense"
    };
    private static readonly Dictionary<Mesh, Vector3[]> Vertices = new Dictionary<Mesh, Vector3[]>();

    [MenuItem(MenuPath, true)]
    private static bool CanBuild() => !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;

    [MenuItem(MenuPath)]
    public static void Build()
    {
        if (!CanBuild()) throw new InvalidOperationException("Build the tracks in Edit Mode after compilation finishes.");
        if (!AssetDatabase.IsValidFolder(Destination)) throw new DirectoryNotFoundException(Destination);
        var original = SceneManager.GetActiveScene();
        var temp = EditorSceneManager.NewPreviewScene();
        var touched = new Dictionary<string, byte[]>();
        var summary = new StringBuilder();
        try
        {
            var sources = Scan(temp);
            for (int i = 0; i < SegmentNames.Length; ++i)
            {
                string path = Destination + "/" + SegmentNames[i] + ".prefab";
                var root = new GameObject(SegmentNames[i]);
                SceneManager.MoveGameObjectToScene(root, temp);
                try
                {
                    var segment = new Segment(root.transform, sources);
                    Layout(i + 1, segment);
                    ValidateSaved(root, i + 1, sources);
                    // Save over the same asset on rebuild to retain its meta GUID.
                    touched.Add(path, File.Exists(path) ? File.ReadAllBytes(path) : null);
                    PrefabUtility.SaveAsPrefabAsset(root, path, out bool saved);
                    if (!saved) throw new IOException("Failed to save " + path);
                }
                finally { Object.DestroyImmediate(root); }

                var disk = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    ValidateSaved(disk, i + 1, sources);
                    summary.AppendLine(path + "\t" + disk.transform.Find("Obstacles").childCount
                        + "\t" + disk.transform.Find("Coins").childCount);
                }
                finally { PrefabUtility.UnloadPrefabContents(disk); }
            }
            File.WriteAllText("Library/MondstadtTrackBuild.tsv", "Prefab\tObstacles\tCoins\n" + summary);
            Debug.Log("[Mondstadt Tracks] Built and verified five nested prefabs.\n" + summary);
        }
        catch
        {
            foreach (var item in touched)
            {
                if (item.Value == null) AssetDatabase.DeleteAsset(item.Key);
                else
                {
                    File.WriteAllBytes(item.Key, item.Value);
                    AssetDatabase.ImportAsset(item.Key, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                }
            }
            throw;
        }
        finally
        {
            Vertices.Clear();
            EditorSceneManager.ClosePreviewScene(temp);
            if (original.IsValid() && original.isLoaded && SceneManager.GetActiveScene()!=original)
                SceneManager.SetActiveScene(original);
        }
    }

    private static Dictionary<string, GameObject> Scan(Scene temp)
    {
        var result = new Dictionary<string, GameObject>(StringComparer.Ordinal);
        var log = new StringBuilder("Source path\tMin XYZ (local axes, m)\tMax XYZ (local axes, m)\tAuthored yaw\n");
        var paths = AssetDatabase.FindAssets("t:Prefab", new[] { SourceFolder })
            .Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p, StringComparer.Ordinal);
        foreach (string path in paths)
        {
            if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(Destination + "/", StringComparison.Ordinal)) continue;
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            result.Add(Path.GetFileNameWithoutExtension(path), asset);
            var probe = (GameObject)PrefabUtility.InstantiatePrefab(asset, temp);
            try
            {
                float yaw = probe.transform.localEulerAngles.y;
                probe.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                Bounds b = GeometryBounds(probe);
                log.AppendLine(path + "\t" + b.min.ToString("F4") + "\t" + b.max.ToString("F4")
                    + "\t" + yaw.ToString("F2",CultureInfo.InvariantCulture));
            }
            finally { Object.DestroyImmediate(probe); }
        }
        File.WriteAllText("Library/MondstadtTrackSourceBounds.tsv", log.ToString());
        return result;
    }

    // Measure visible meshes, including child transforms. Ignore MeshFilters used
    // only as dummy roots (Coin has one). Animated/EFFECT bounds use the renderer.
    private static Bounds GeometryBounds(GameObject root)
    {
        Bounds b = default;
        bool found = false;
        void Point(Vector3 p)
        {
            if (found) b.Encapsulate(p); else { b = new Bounds(p, Vector3.zero); found = true; }
        }
        foreach (var r in root.GetComponentsInChildren<Renderer>(true))
        {
            if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
            var filter = r.GetComponent<MeshFilter>();
            if (r is MeshRenderer && filter && filter.sharedMesh)
            {
                Mesh mesh = filter.sharedMesh;
                if (!Vertices.TryGetValue(mesh, out var points)) Vertices.Add(mesh, points = mesh.vertices);
                var matrix = r.localToWorldMatrix;
                foreach (var p in points) Point(matrix.MultiplyPoint3x4(p));
            }
            else { Point(r.bounds.min); Point(r.bounds.max); }
        }
        return found ? b : new Bounds(root.transform.position, Vector3.zero);
    }

    private sealed class Segment
    {
        private readonly Dictionary<string, GameObject> sources;
        private readonly Transform floor, scenery, hazards, pickups;
        private readonly Dictionary<string, int> serial = new Dictionary<string, int>();
        private GameObject road;

        public Segment(Transform root, Dictionary<string, GameObject> sourcePrefabs)
        {
            sources = sourcePrefabs;
            floor = Group(root,"Base");
            scenery = Group(root,"Environment");
            hazards = Group(root,"Obstacles");
            pickups = Group(root,"Coins");
            Group(root,"EndPoint").localPosition = Vector3.forward * 40f;
        }

        private static Transform Group(Transform parent,string name)
        {
            var child = new GameObject(name);
            SceneManager.MoveGameObjectToScene(child,parent.gameObject.scene);
            child.transform.SetParent(parent,false);
            return child.transform;
        }

        private GameObject Place(Transform parent,string key,float x,float y,float z,float yaw,float scale)
        {
            if (!sources.TryGetValue(key,out var source)) throw new FileNotFoundException("Missing prefab: " + key);
            var go = (GameObject)PrefabUtility.InstantiatePrefab(source,parent);
            string id = parent.name+"/"+key;
            serial.TryGetValue(id,out int number);
            serial[id] = ++number;
            go.name = key + "_" + number.ToString("D2");
            var t=go.transform;
            t.localPosition = new Vector3(x,y,z);
            t.localRotation = Quaternion.Euler(0,yaw,0);
            t.localScale = source.transform.localScale * scale;
            PrefabUtility.RecordPrefabInstancePropertyModifications(t);
            PrefabUtility.RecordPrefabInstancePropertyModifications(go);
            return go;
        }

        public void Base(string key)
        {
            road = Place(floor,key,0,0,0,0,1);
            Bounds b = GeometryBounds(road);
            if (Mathf.Abs(40f-b.size.z)>.005f) throw new InvalidOperationException(key+" is not 40 m long");
            road.transform.localPosition = new Vector3(0,0,-b.min.z);
            PrefabUtility.RecordPrefabInstancePropertyModifications(road.transform);
        }
        public void Env(string name,float x,float y,float z,float yaw=0,float scale=1)
            => Place(scenery,name,x,y,z,yaw,scale);
        public void Obstacle(string key,int lane,float z) => Place(hazards,key,2*lane,0,z,0,1);
        public void Coin(float x,float y,float z) => Place(pickups,"Coin",x,y,z,0,1);
        public void Jump(int lane,float station)
        {
            for (int i=-2;i<=2;i++)
            {
                float t=i*.5f;
                Coin(lane*2,2.1f-1.1f*t*t,station+2.25f*t);
            }
        }
        // Absolute Unity yaw: audited door faces +Z, lamp arm and wall flag +X.
        // The one-ended vineyard FBXs span negative local Z.
        public float FaceRoad(string name,int side) => -90f*side;
        public float LampYaw(int side) => side<0 ? 0 : 180;
        public float WallYaw(int side) => LampYaw(side);
        public float Forward(string name,int direction) => direction>0 ? 180 : 0;

        public void Bank(int side,bool farEnd)
        {
            var materials = road.GetComponentsInChildren<Renderer>(true).SelectMany(r=>r.sharedMaterials);
            var stone = materials.FirstOrDefault(m=>m && (m.name=="Mat_Curb_Stone" || m.name=="Mat_Foundation_Stone"));
            if (!stone) throw new InvalidOperationException("Missing bridge stone material for the bank.");
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            SceneManager.MoveGameObjectToScene(cube,scenery.gameObject.scene);
            cube.name="Bank_"+(farEnd ? "Exit_" : "Entry_")+(side<0?"Left":"Right");
            cube.transform.SetParent(scenery,false);
            cube.transform.localPosition = new Vector3(side*13.5f,-1.375f,farEnd?39.5f:.5f);
            cube.transform.localScale = new Vector3(12f,3.25f,1f);
            cube.GetComponent<Renderer>().sharedMaterial = stone;
        }
    }
}


public static partial class MondstadtTrackBuilder
{
    private const float LayoutTurf = 0.19f;
    private const float LayoutPaving = 0.24f;
    private const float LayoutCoinY = 0.8f;

    private static void Layout(int index, Segment s)
    {
        switch (index)
        {
            case 1: CommercialStreetLayout(s); break;
            case 2: WindmillPlazaLayout(s); break;
            case 3: CiderLakeBridgeLayout(s); break;
            case 4: DawnWineryLayout(s); break;
            case 5: CityWallDefenseLayout(s); break;
            default: throw new System.ArgumentOutOfRangeException(nameof(index));
        }
    }

    // The 2 m sampling interval leaves a 2 m seam between neighbouring segments.
    // A 1 m lateral step makes a diagonal link 2.24 m long.
    private static void GroundTrail(Segment s, params int[] offsets)
    {
        for (int station = 0; station < offsets.Length; station++)
            s.Coin(offsets[station], LayoutCoinY, 1f + 2f * station);
    }

    private static void Frontage(Segment s, string asset, int side, float distance, float floor, float z)
    {
        s.Env(asset, side * distance, floor, z, s.FaceRoad(asset, side));
    }

    private static void Lamps(Segment s, int side, float distance, params float[] stations)
    {
        foreach (float z in stations)
            s.Env("Prop_StreetLamp", side * distance, LayoutPaving, z, s.LampYaw(side));
    }

    private static void Flowers(Segment s, int side, float distance, float floor, params float[] stations)
    {
        foreach (float z in stations)
            s.Env("Prop_Bush_Flower", side * distance, floor, z);
    }

    private static void CommercialStreetLayout(Segment s)
    {
        s.Base("Track_Base_Road");
        Frontage(s, "Mondstadt_Tavern", -1, 11.0f, LayoutTurf, 6.2f);
        Frontage(s, "Mondstadt_House_Teal", -1, 10.9f, LayoutTurf, 19.1f);
        Frontage(s, "Mondstadt_House_Red", -1, 10.7f, LayoutTurf, 32.1f);
        Frontage(s, "Mondstadt_House_Red", 1, 10.8f, LayoutTurf, 5.0f);
        Frontage(s, "Mondstadt_House_Teal", 1, 11.1f, LayoutTurf, 16.4f);
        Frontage(s, "Mondstadt_Tavern", 1, 11.2f, LayoutTurf, 32.8f);

        Frontage(s, "Prop_MarketStall", -1, 6.45f, LayoutPaving, 23.0f);
        Frontage(s, "Prop_MarketStall", 1, 6.45f, LayoutPaving, 10.2f);
        Frontage(s, "Prop_CafeSet", -1, 6.14f, LayoutPaving, 6.8f);
        Frontage(s, "Prop_CafeSet", 1, 6.16f, LayoutPaving, 33.6f);
        Lamps(s, -1, 5.78f, 2.8f, 17.0f, 28.0f, 37.6f);
        Lamps(s, 1, 5.78f, 3.3f, 15.0f, 25.0f, 37.2f);
        Flowers(s, -1, 6.5f, LayoutPaving, 10.2f, 14.4f, 26.2f, 32.7f);
        Flowers(s, 1, 6.5f, LayoutPaving, 6.5f, 18.5f, 22.5f, 28.0f);
        s.Env("Prop_OverheadBunting", 0f, LayoutPaving, 12f);
        s.Env("Prop_OverheadBunting", 0f, LayoutPaving, 30f);

        s.Obstacle("Obstacle_LowBarricade", -1, 20f);
        s.Obstacle("Obstacle_Barrels", 1, 30f);
        GroundTrail(s, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2,
                       2, 1, 0, -1, -2, -2, -1, 0, 0, 0);
        s.Jump(-1, 20f);
    }

    private static void WindmillPlazaLayout(Segment s)
    {
        s.Base("Track_Plaza_Road");
        Frontage(s, "Mondstadt_Windmill", -1, 12f, LayoutPaving, 20f);
        s.Env("Prop_StoneFountain", 12f, LayoutPaving, 20f);
        Frontage(s, "Mondstadt_House_Teal", -1, 15.2f, LayoutPaving, 5.2f);
        Frontage(s, "Mondstadt_House_Red", 1, 15.4f, LayoutPaving, 5.5f);
        Frontage(s, "Mondstadt_House_Red", -1, 15.2f, LayoutPaving, 34.5f);
        Frontage(s, "Mondstadt_House_Teal", 1, 15.4f, LayoutPaving, 34.8f);
        for (int side = -1; side <= 1; side += 2)
        {
            Frontage(s, "Prop_CafeSet", side, 9.1f, LayoutPaving, side < 0 ? 6.7f : 4.6f);
            Frontage(s, "Prop_CafeSet", side, 9.4f, LayoutPaving, side < 0 ? 34.7f : 32.9f);
            Flowers(s, side, 9.2f, LayoutPaving, 9.8f, 29.8f);
            Flowers(s, side, 13.9f, LayoutPaving, 10.5f, 29.0f);
            Lamps(s, side, 5.8f, 4f, 14f, 26f, 36f);
        }

        s.Obstacle("Obstacle_CrateStack", -1, 10f);
        s.Obstacle("Obstacle_Barrels", 0, 20f);
        s.Obstacle("Obstacle_CrateStack", 1, 30f);
        GroundTrail(s, 0, 0, 0, 1, 2, 2, 1, 0, -1, -2,
                      -2, -2, -2, -1, 0, 0, 1, 2, 1, 0);
    }

    private static void CiderLakeBridgeLayout(Segment s)
    {
        s.Base("Track_Bridge_Road");
        s.Env("Mondstadt_StoneArch", 0f, LayoutPaving, 3f, 180f);
        s.Env("Mondstadt_StoneArch", 0f, LayoutPaving, 37f, 180f);
        for (int side = -1; side <= 1; side += 2)
        {
            s.Bank(side, false);
            s.Bank(side, true);
            Lamps(s, side, 5.95f, 5f, 15f, 25f, 35f);
        }

        s.Obstacle("Obstacle_LowBarricade", 0, 12f);
        s.Obstacle("Obstacle_LowBarricade", -1, 22f);
        s.Obstacle("Obstacle_LowBarricade", 1, 22f);
        s.Obstacle("Obstacle_HayBale", 0, 31f);
        GroundTrail(s, 0, 0, 0, -1, -2, -2, -2, -2, -1, 0,
                       0, 0, 0, 1, 2, 2, 2, 2, 1, 0);
        s.Jump(0, 12f);
        s.Jump(-1, 22f);
        s.Jump(1, 22f);
        s.Jump(0, 31f);
    }

    private static void DawnWineryLayout(Segment s)
    {
        s.Base("Track_Base_Road");
        for (int side = -1; side <= 1; side += 2)
        {
            // Scale the four-metre half-post modules to the exact joint spacing.
            const float pitch = 3.85f;
            float fenceYaw = s.Forward("Prop_VineyardFence", 1);
            for (int bay = 0; bay < 10; bay++)
                s.Env("Prop_VineyardFence", side * 7.95f, LayoutTurf, 0.75f + bay * pitch,
                      fenceYaw, pitch / 4f);

            for (int row = 0; row < 2; row++)
            {
                float x = side * (10.05f + 2.85f * row);
                int direction = row == 0 ? 1 : -1;
                float yaw = s.Forward("Prop_GrapeTrellis", direction);
                foreach (float start in new[] { 2f, 6f, 15f, 19f, 28f, 32f })
                    s.Env("Prop_GrapeTrellis", x, LayoutTurf, start + (direction < 0 ? 4f : 0f), yaw);
            }
            float shift = side < 0 ? 0f : 1.1f;
            s.Env("Prop_Tree_Broadleaf", side * 16.6f, LayoutTurf, 4.1f + shift, 18f * side, 1.08f);
            s.Env("Prop_Tree_Cypress", side * 16.5f, LayoutTurf, 10.8f + shift, 34f * side, 1.20f);
            s.Env("Prop_Tree_Broadleaf", side * 16.35f, LayoutTurf, 17.0f + shift, 51f * side, 0.85f);
            s.Env("Prop_Tree_Cypress", side * 16.55f, LayoutTurf, 24.1f + shift, 13f * side, 0.92f);
            s.Env("Prop_Tree_Broadleaf", side * 16.35f, LayoutTurf, 30.0f + shift, 77f * side, 1.15f);
            s.Env("Prop_Tree_Cypress", side * 16.2f, LayoutTurf, 36.5f + shift, 59f * side, 1.04f);
            Flowers(s, side, 9.4f, LayoutTurf, 1.05f, 10.95f, 23.95f, 37.9f);
            s.Env("Obstacle_Barrels", side * 11.6f, LayoutTurf, side < 0 ? 12.3f : 25.9f, 16f * side);
        }

        s.Obstacle("Obstacle_Cart", 1, 12f);
        s.Obstacle("Obstacle_HayBale", -1, 24f);
        s.Obstacle("Obstacle_Barrels", 0, 24f);
        GroundTrail(s, 0, 0, 0, -1, -2, -2, -2, -2, -1, 0,
                       1, 2, 2, 2, 2, 1, 0, 0, 0, 0);
        // From the split at 15 m to the merge at 35 m the hay route offers
        // ten pickups between junctions. The unobstructed route offers nine.
        s.Coin(-2f, LayoutCoinY, 17.25f);
        s.Coin(-2f, LayoutCoinY, 19.5f);
        s.Jump(-1, 24f);
        s.Coin(-2f, LayoutCoinY, 28.4f);
        s.Coin(-2f, LayoutCoinY, 30.5f);
        s.Coin(-1f, LayoutCoinY, 32.75f);
    }

    private static void CityWallDefenseLayout(Segment s)
    {
        s.Base("Track_Base_Road");
        for (int side = -1; side <= 1; side += 2)
        {
            float yaw = s.WallYaw(side);
            bool growsForward = UnityEngine.Mathf.Cos(yaw * UnityEngine.Mathf.Deg2Rad) < 0f;
            for (int bay = 0; bay < 5; bay++)
            {
                float pivotZ = (growsForward ? bay : bay + 1) * 8f;
                s.Env("Prop_CityWall_Segment", side * 8.8f, LayoutTurf, pivotZ, yaw);
            }
            Frontage(s, side < 0 ? "Mondstadt_House_Teal" : "Mondstadt_House_Red",
                     side, 14.4f, LayoutTurf, side < 0 ? 7.0f : 10.0f);
            Frontage(s, side < 0 ? "Mondstadt_House_Red" : "Mondstadt_House_Teal",
                     side, 14.1f, LayoutTurf, side < 0 ? 29.4f : 32.6f);
            s.Env("Prop_Tree_Cypress", side * 11.3f, LayoutTurf, 3.1f, 21f * side, 0.90f);
            s.Env("Prop_Tree_Cypress", side * 11.8f, LayoutTurf, 15.4f, 32f * side, 1.10f);
            s.Env("Prop_Tree_Cypress", side * 12.2f, LayoutTurf, 23.3f, 11f * side, 1.16f);
            s.Env("Prop_Tree_Cypress", side * 11.5f, LayoutTurf, 37.1f, 47f * side, 0.96f);
            Lamps(s, side, 5.9f, 4f, 13.8f, 26.8f, 35.7f);
        }
        s.Env("Mondstadt_StoneArch", 0f, LayoutPaving, 20f, 180f);

        s.Obstacle("Obstacle_CrateStack", -1, 11f);
        s.Obstacle("Obstacle_CrateStack", 1, 11f);
        s.Obstacle("Obstacle_Cart", 0, 21f);
        s.Obstacle("Obstacle_LowBarricade", -1, 21f);
        s.Obstacle("Obstacle_Barrels", 0, 31f);
        s.Obstacle("Obstacle_Barrels", 1, 31f);
        GroundTrail(s, 0, 0, 0, 0, 0, 0, 1, 2, 2, 2,
                       2, 2, 1, 0, -1, -2, -2, -1, 0, 0);
        // Four equal diagonal links lead from the centre gate to the left jump.
        s.Coin(-0.5f, LayoutCoinY, 12.9375f);
        s.Coin(-1f, LayoutCoinY, 14.875f);
        s.Coin(-1.5f, LayoutCoinY, 16.8125f);
        s.Jump(-1, 21f);
        s.Coin(-1f, LayoutCoinY, 25.125f);
    }
}


public static partial class MondstadtTrackBuilder
{
    private const float SavedTolerance = .006f;

    private sealed class SavedObstacle
    {
        public readonly string key;
        public readonly float x, z;
        public Bounds visual, trigger;
        public bool found;
        public readonly bool[] arcFound = new bool[5];
        public bool Low { get { return key == "Obstacle_LowBarricade" || key == "Obstacle_HayBale"; } }

        public SavedObstacle(string asset, int lane, int station)
        {
            key = "Obstacle_" + asset;
            x = lane * 2f;
            z = station;
        }
    }

    private static SavedObstacle[] SavedLayout(int index)
    {
        switch (index)
        {
            case 1: return new[] { new SavedObstacle("LowBarricade",-1,20), new SavedObstacle("Barrels",1,30) };
            case 2: return new[] { new SavedObstacle("CrateStack",-1,10), new SavedObstacle("Barrels",0,20), new SavedObstacle("CrateStack",1,30) };
            case 3: return new[] { new SavedObstacle("LowBarricade",0,12), new SavedObstacle("LowBarricade",-1,22), new SavedObstacle("LowBarricade",1,22), new SavedObstacle("HayBale",0,31) };
            case 4: return new[] { new SavedObstacle("Cart",1,12), new SavedObstacle("HayBale",-1,24), new SavedObstacle("Barrels",0,24) };
            case 5: return new[] { new SavedObstacle("CrateStack",-1,11), new SavedObstacle("CrateStack",1,11), new SavedObstacle("Cart",0,21),
                                   new SavedObstacle("LowBarricade",-1,21), new SavedObstacle("Barrels",0,31), new SavedObstacle("Barrels",1,31) };
            default: throw new System.ArgumentOutOfRangeException(nameof(index));
        }
    }

    private static void SavedCheck(bool condition, string message)
    {
        if (!condition) throw new System.InvalidOperationException("Saved track validation: " + message);
    }

    private static bool SavedNear(float a, float b)
    {
        return Mathf.Abs(a - b) <= SavedTolerance;
    }

    private static void SavedIdentity(Transform t, Vector3 at)
    {
        SavedCheck(Vector3.Distance(t.localPosition, at) < SavedTolerance &&
                   Quaternion.Angle(t.localRotation, Quaternion.identity) < .01f &&
                   Vector3.Distance(t.localScale, Vector3.one) < .001f, t.name + " transform");
    }

    private static Bounds SavedBoxBounds(BoxCollider collider)
    {
        Transform t = collider.transform;
        var bounds = new Bounds(t.TransformPoint(collider.center), Vector3.zero);
        for (int i = 0; i < 8; i++)
        {
            var signs = new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1);
            bounds.Encapsulate(t.TransformPoint(collider.center + Vector3.Scale(signs, collider.size) * .5f));
        }
        return bounds;
    }

    private static Bounds SavedTrigger(Transform t, string tag)
    {
        var collider = t.GetComponent<BoxCollider>();
        SavedCheck(collider && collider.enabled && collider.isTrigger && collider.CompareTag(tag),
                   t.name + " requires an active " + tag + " trigger");
        return SavedBoxBounds(collider);
    }

    private static void SavedSpan(Transform t, Bounds b)
    {
        SavedCheck(b.min.z >= -SavedTolerance && b.max.z <= 40 + SavedTolerance && b.size.sqrMagnitude > .00001f,
                   t.name + " has invalid geometry Z range " + b.min.z + ".." + b.max.z);
    }

    private static bool SavedXZ(Bounds a, Bounds b)
    {
        return a.min.x < b.max.x && a.max.x > b.min.x && a.min.z < b.max.z && a.max.z > b.min.z;
    }

    private static bool SavedClearLine(Vector3 from, Vector3 to, SavedObstacle[] hazards)
    {
        float x0 = from.x, x1 = to.x, z0 = from.z, z1 = to.z;
        foreach (var h in hazards)
        {
            Bounds b = h.trigger;
            b.Encapsulate(h.visual);
            float start = Mathf.Max(z0, b.min.z), end = Mathf.Min(z1, b.max.z);
            if (end < start) continue;
            float a = Mathf.Lerp(x0, x1, (start - z0) / (z1 - z0));
            float c = Mathf.Lerp(x0, x1, (end - z0) / (z1 - z0));
            if (Mathf.Min(a, c) <= b.max.x && Mathf.Max(a, c) >= b.min.x) return false;
        }
        return true;
    }

    // End coins are one metre inside their module, two metres apart across a seam.
    private static bool SavedGroundTrail(List<Vector3> coins, SavedObstacle[] hazards)
    {
        coins.Sort((a, b) => a.z.CompareTo(b.z));
        var reached = new bool[coins.Count];
        for (int i = 0; i < coins.Count; i++)
        {
            Vector3 from = coins[i];
            if (SavedNear(from.x, 0) && SavedNear(from.z, 1)) reached[i] = true;
            if (!reached[i]) continue;
            if (SavedNear(from.x, 0) && SavedNear(from.z, 39)) return true;
            for (int j = i + 1; j < coins.Count; j++)
            {
                Vector3 to = coins[j];
                float advance = to.z - from.z;
                if (advance > 2.5f + SavedTolerance) break;
                if (reached[j] || advance <= SavedTolerance) continue;
                float distance = Vector3.Distance(from, to);
                if (distance >= 2f - SavedTolerance && distance <= 2.5f + SavedTolerance && SavedClearLine(from, to, hazards))
                    reached[j] = true;
            }
        }
        return false;
    }

    private static string SavedSource(Transform t, Dictionary<string, GameObject> sources)
    {
        string path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(t.gameObject);
        string key = System.IO.Path.GetFileNameWithoutExtension(path);
        GameObject source;
        SavedCheck(PrefabUtility.IsAnyPrefabInstanceRoot(t.gameObject) && !string.IsNullOrEmpty(key) &&
                   sources.TryGetValue(key, out source) && source && AssetDatabase.GetAssetPath(source) == path,
                   t.name + " has an unexpected prefab source: " + path);
        return key;
    }

    private static void ValidateSaved(GameObject root, int index, Dictionary<string, GameObject> sources)
    {
        SavedIdentity(root.transform, Vector3.zero);
        string[] groups = { "Base", "Environment", "Obstacles", "Coins", "EndPoint" };
        SavedCheck(root.transform.childCount == groups.Length, root.name + " requires five direct children");
        foreach (var group in groups)
        {
            var t = root.transform.Find(group);
            SavedCheck(t && t.gameObject.activeSelf, root.name + " missing " + group);
            SavedIdentity(t, group == "EndPoint" ? Vector3.forward * 40 : Vector3.zero);
        }
        SavedCheck(root.transform.Find("EndPoint").childCount == 0, "EndPoint must be a marker");
        var hazards = SavedLayout(index);
        string road = index == 2 ? "Track_Plaza_Road" : index == 3 ? "Track_Bridge_Road" : "Track_Base_Road";
        var surface = root.transform.Find("Base");
        SavedCheck(surface.childCount == 1, "Base must contain one road");
        int banks = 0, openingCount = 0;
        bool plazaChangesLane = false;
        var seenCoins = new HashSet<Vector3>();
        var trail = new List<Vector3>();
        foreach (var group in new[] {"Base", "Environment", "Obstacles", "Coins"})
        foreach (Transform t in root.transform.Find(group))
        {
            SavedCheck(t.gameObject.activeSelf, t.name + " is inactive");
            var bounds = GeometryBounds(t.gameObject);
            SavedSpan(t, bounds);
            if (group == "Environment" && t.name.StartsWith("Bank_", System.StringComparison.Ordinal))
            {
                var mesh = t.GetComponent<MeshFilter>();
                SavedCheck(index == 3 && !PrefabUtility.IsPartOfPrefabInstance(t.gameObject) && mesh && mesh.sharedMesh &&
                           mesh.sharedMesh.name == "Cube" && t.GetComponent<MeshRenderer>() && t.childCount == 0,
                           "invalid primitive shoreline " + t.name);
                banks++;
                continue;
            }
            string key = SavedSource(t, sources);
            Vector3 p = t.position;
            if (group == "Base")
            {
                SavedCheck(key == road && SavedNear(bounds.min.z, 0) && SavedNear(bounds.max.z, 40) && SavedNear(bounds.center.x, 0),
                           root.name + " road source or longitudinal registration");
                var deck = t.GetComponent<BoxCollider>();
                SavedCheck(deck && deck.enabled && !deck.isTrigger, "missing running floor on " + key);
                var deckBounds = SavedBoxBounds(deck);
                SavedCheck(deckBounds.min.x <= -2.5f && deckBounds.max.x >= 2.5f && SavedNear(deckBounds.min.z, 0) && SavedNear(deckBounds.max.z, 40),
                           "running floor continuity on " + key);
            }
            else if (group == "Obstacles")
            {
                var h = System.Array.Find(hazards, o => o.key == key && SavedNear(o.x, p.x) && SavedNear(o.z, p.z));
                SavedCheck(h != null && !h.found, root.name + " unexpected obstacle " + key + " at " + p);
                h.found = true;
                h.visual = bounds;
                h.trigger = SavedTrigger(t, "Obstacle");
                SavedSpan(t, h.trigger);
                float firstAllowed = index == 1 ? 15f : 5f;
                SavedCheck(SavedNear(p.y,0) && Mathf.Min(bounds.min.z,h.trigger.min.z)>firstAllowed &&
                           Mathf.Max(bounds.max.z,h.trigger.max.z)<35f, key+" crosses a safety buffer");
                SavedCheck(Mathf.Abs(bounds.min.y) < .055f && Mathf.Abs(h.trigger.min.y) < .055f &&
                           p.x >= h.trigger.min.x && p.x <= h.trigger.max.x &&
                           p.z >= h.trigger.min.z && p.z <= h.trigger.max.z &&
                           (h.Low ? h.trigger.max.y < 1.1f : h.trigger.max.y > 1.5f), key + " ground registration or hazard height");
            }
            else if (group == "Coins")
            {
                SavedCheck(key == "Coin" && seenCoins.Add(p), "duplicate or unlinked pickup " + t.name + " at " + p);
                var trigger = SavedTrigger(t, "Enemy");
                SavedSpan(t, trigger);
                if (SavedNear(p.y, .8f))
                {
                    trail.Add(p);
                    if (index == 1 && p.z <= 15 + SavedTolerance)
                    {
                        openingCount++;
                        SavedCheck(SavedNear(p.x, 0), "opening ground trail leaves center at " + p);
                    }
                    plazaChangesLane |= Mathf.Abs(p.x) >= 1.9f;
                    SavedCheck(Mathf.Abs(p.x) <= 2 + SavedTolerance, "ground coin is outside the lanes at " + p);
                    foreach (var h in hazards)
                        SavedCheck(!SavedXZ(bounds, h.visual) && !SavedXZ(trigger, h.trigger),
                                   "ground coin crosses " + h.key + " at " + p);
                }
                else
                {
                    const float halfLength = 2.25f;
                    var h = System.Array.Find(hazards, o => o.Low && SavedNear(p.x, o.x) && Mathf.Abs(p.z - o.z) <= halfLength + SavedTolerance);
                    SavedCheck(h != null, "airborne coin has no matching low obstacle at " + p);
                    float dz = p.z - h.z;
                    int i = Mathf.RoundToInt(dz / (halfLength * .5f)) + 2;
                    float desired = 2.1f - 1.1f * dz * dz / (halfLength * halfLength);
                    SavedCheck(i >= 0 && i < 5 && !h.arcFound[i] && SavedNear(dz, (i - 2) * (halfLength * .5f)) && SavedNear(p.y, desired),
                               "invalid five-coin parabola at " + p);
                    h.arcFound[i] = true;
                    foreach (var other in hazards)
                        SavedCheck(!bounds.Intersects(other.visual) && !trigger.Intersects(other.trigger) &&
                                   (other.Low || !SavedXZ(trigger, other.trigger)), "jump coin intersects " + other.key + " at " + p);
                }
            }
        }
        SavedCheck(banks == (index == 3 ? 4 : 0), "bank count on segment " + index);
        SavedCheck((index != 1 || openingCount >= 2) && (index != 2 || plazaChangesLane), "missing ground trail on " + index);
        foreach (var h in hazards)
        {
            SavedCheck(h.found, "missing " + h.key + " at " + h.x + ", " + h.z);
            if (h.Low)
                SavedCheck(System.Array.TrueForAll(h.arcFound, yes => yes), "incomplete five-coin arc over " + h.key + " at " + h.x + ", " + h.z);
        }
        SavedCheck(SavedGroundTrail(trail, hazards), root.name + " lacks a clear center-to-center ground trail with 2–2.5 m coin spacing");
    }
}
