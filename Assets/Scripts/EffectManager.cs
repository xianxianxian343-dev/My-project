using System.Collections;
using System.Collections.Generic;
using UnityEngine;

public class EffectManager : MonoBehaviour
{
    public static EffectManager Instance { get; private set; }

    [Header("特效预制体与对象池设置")]
    public GameObject coinEffectPrefab; // 保持原槽位不变，拖入 CoinEffect 预制体
    public int initialPoolSize = 8;     // 开局提前准备的特效数量
    public float recycleDelay = 1.2f;   // 播完后回收的等待时间（需大于粒子持续时间）

    // 存放“空闲特效”的队列（直接存 ParticleSystem 组件，省去每次 GetComponent）
    private Queue<ParticleSystem> effectPool = new Queue<ParticleSystem>();

    private void Awake()
    {
        Instance = this;
    }

    private void Start()
    {
        if (coinEffectPrefab == null) return;

        // 开局预热：一次性生成 8 个特效隐藏待命，避免跑酷途中临时创建//
        for (int i = 0; i < initialPoolSize; i++)
        {
            ParticleSystem ps = CreateNewEffect();
            if (ps != null)
            {
                effectPool.Enqueue(ps);
            }
        }
    }

    // 统一创建新特效的方法（顺便设为当前物体的子物体，保持 Hierarchy 面板整洁）//
    private ParticleSystem CreateNewEffect()
    {
        GameObject obj = Instantiate(coinEffectPrefab, transform);
        obj.SetActive(false);
        return obj.GetComponent<ParticleSystem>();
    }

    // 对外方法名和参数完全不变，GameManager 一行代码都不用改！
    public void PlayCoinEffect(Vector3 position)
    {
        if (coinEffectPrefab == null) return;

        // 1. 池子里有空闲的就直接出队借用；万一连吃太快池子空了，自动临时扩容 1 个
        ParticleSystem ps = effectPool.Count > 0 ? effectPool.Dequeue() : CreateNewEffect();
        if (ps == null) return;

        // 2. 挪到金币消失的位置、显示物体并重新播放粒子
        ps.transform.position = position;
        ps.transform.rotation = Quaternion.identity;
        ps.gameObject.SetActive(true);

        ps.Clear(); // 清掉上次可能残留的粒子
        ps.Play();  // 重新发射金光爆发

        // 3. 启动协程，等播完后自动隐藏并归还给池子
        StartCoroutine(RecycleAfterPlay(ps));
    }

    private IEnumerator RecycleAfterPlay(ParticleSystem ps)
    {
        // 等待粒子播完（如果按了 ESC 暂停游戏，WaitForSeconds 也会跟着暂停，不会提前回收！）
        yield return new WaitForSeconds(recycleDelay);

        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        ps.gameObject.SetActive(false);

        // 归还回空闲队列末尾，等待下一次被召唤
        effectPool.Enqueue(ps);
    }
}