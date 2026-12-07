using System.Collections.Generic;
using UnityEngine;

public class TrackManager : MonoBehaviour
{
    [Header("核心引用")]
    public Transform player;            // 玩家角色（用来判断跑到了哪一段）
    public GameObject[] trackPrefabs;   // 放入 5 段跑道预制体（第 0 号务必放新手安全段 Track_01）

    [Header("无限循环参数")]
    [Min(2)] public int activeTrackCount = 3; // 同时显示在场景里的跑道段数（推荐 3 段）
    public float recycleBuffer = 12f;         // 玩家跑过终点多远后才回收（防止背后摄像机看到跑道突然消失）

    // 用来打包记录每一段跑道实例的信息，避免每帧重复查找子物体
    private class TrackUnit
    {
        public GameObject gameObject;
        public Transform endPoint;
        public List<GameObject> coins = new List<GameObject>();
    }

    // 正在场上的跑道（队列：先进先出，队头永远是最老、最靠后的那一段）
    private Queue<TrackUnit> activeTracks = new Queue<TrackUnit>();

    // 在后台隐藏待机的跑道（列表：方便按索引随机抽取）
    private List<TrackUnit> standbyTracks = new List<TrackUnit>();

    // 记录当前最前方那段跑道的终点，下一段就精准贴在这里
    private Transform currentFrontEndPoint;

    private void Start()
    {
        if (player == null || trackPrefabs == null || trackPrefabs.Length == 0)
        {
            Debug.LogError("TrackManager：请先在 Inspector 中拖入 Player 和 5 段跑道预制体！");
            return;
        }

        // 1. 开局先把所有跑道预制体各生成 1 份，并缓存它们的 EndPoint 和所有金币
        List<TrackUnit> allTracks = new List<TrackUnit>();
        for (int i = 0; i < trackPrefabs.Length; i++)
        {
            if (trackPrefabs[i] == null) continue;

            GameObject obj = Instantiate(trackPrefabs[i], Vector3.zero, Quaternion.identity, transform);
            obj.SetActive(false); // 先全部隐藏

            TrackUnit unit = BuildTrackUnit(obj);
            allTracks.Add(unit);
        }

        if (allTracks.Count == 0) return;

        // 2. 固定把第 0 段（Track_01_CommercialStreet）摆在起点 (0, 0, 0)，保证开局前 15 米安全
        TrackUnit firstTrack = allTracks[0];
        ActivateTrackAt(firstTrack, Vector3.zero);

        // 3. 其余 4 段全部先放进待机池
        for (int i = 1; i < allTracks.Count; i++)
        {
            standbyTracks.Add(allTracks[i]);
        }

        // 4. 从待机池再随机抽 2 段拼到前方（凑齐“3 段在场 + 2 段待机”）
        int needMore = Mathf.Min(activeTrackCount - 1, standbyTracks.Count);
        for (int i = 0; i < needMore; i++)
        {
            SpawnRandomFromStandby();
        }
    }

    private void Update()
    {
        // 游戏结束或暂停时不再检测回收
        if (GameManager.Instance != null && (GameManager.Instance.isGameOver || GameManager.Instance.isPaused))
        {
            return;
        }

        if (activeTracks.Count == 0 || player == null) return;

        // 查看队头（最靠后）的那段跑道
        TrackUnit oldestTrack = activeTracks.Peek();

        // 当玩家已经跑过最老跑道的 EndPoint，并且多跑出了 recycleBuffer（12米）后，执行回收与拼接
        if (player.position.z > oldestTrack.endPoint.position.z + recycleBuffer)
        {
            RecycleOldestTrack();
        }
    }

    // 打包缓存一段跑道的 EndPoint 和内部所有金币
    private TrackUnit BuildTrackUnit(GameObject trackObj)
    {
        TrackUnit unit = new TrackUnit();
        unit.gameObject = trackObj;

        // 寻找你在预制体里建好的 EndPoint
        Transform ep = trackObj.transform.Find("EndPoint");
        if (ep == null)
        {
            // 防呆兜底：万一某段漏建了 EndPoint，代码自动在 (0, 0, 40) 补一个
            GameObject fallback = new GameObject("EndPoint");
            fallback.transform.SetParent(trackObj.transform);
            fallback.transform.localPosition = new Vector3(0f, 0f, 40f);
            ep = fallback.transform;
            Debug.LogWarning(trackObj.name + " 缺少 EndPoint，已自动在 (0, 0, 40) 补建。");
        }
        unit.endPoint = ep;

        // 扫描这段跑道里的所有子物体，把 Tag 为 "Enemy" 的金币全部登记进列表（true 表示连隐藏物体也扫）
        Transform[] allChildren = trackObj.GetComponentsInChildren<Transform>(true);
        foreach (Transform child in allChildren)
        {
            if (child.CompareTag("Enemy"))
            {
                unit.coins.Add(child.gameObject);
            }
        }

        return unit;
    }

    // 把指定跑道挪到目标坐标、激活显示，并复活里面的全部金币
    private void ActivateTrackAt(TrackUnit unit, Vector3 spawnPosition)
    {
        unit.gameObject.transform.position = spawnPosition;
        unit.gameObject.transform.rotation = Quaternion.identity;

        // 复活这段跑道上之前被吃掉（隐藏）的所有金币
        for (int i = 0; i < unit.coins.Count; i++)
        {
            if (unit.coins[i] != null)
            {
                unit.coins[i].SetActive(true);
            }
        }

        unit.gameObject.SetActive(true);
        activeTracks.Enqueue(unit); // 入队（排到在场队列的最末尾）
        currentFrontEndPoint = unit.endPoint; // 更新最前方的拼接点
    }

    // 从待机池随机抽一段拼到当前最前方
    private void SpawnRandomFromStandby()
    {
        if (standbyTracks.Count == 0) return;

        int randomIndex = Random.Range(0, standbyTracks.Count);
        TrackUnit chosen = standbyTracks[randomIndex];
        standbyTracks.RemoveAt(randomIndex); // 从待机池移出

        ActivateTrackAt(chosen, currentFrontEndPoint.position);
    }

    // 回收最老的跑道，并在前方补上新的一段
    private void RecycleOldestTrack()
    {
        TrackUnit oldest = activeTracks.Dequeue(); // 队头出队
        oldest.gameObject.SetActive(false);        // 隐藏退场

        if (standbyTracks.Count > 0)
        {
            // 先从原来的待机池抽新段，再把刚退场的塞回去（保证刚跑完的路段至少休息一轮）
            SpawnRandomFromStandby();
            standbyTracks.Add(oldest);
        }
        else
        {
            // 兜底：如果只配了刚好等于 activeTrackCount 的段数，直接循环复用刚退场的那段
            standbyTracks.Add(oldest);
            SpawnRandomFromStandby();
        }
    }
}