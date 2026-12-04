using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using Framework.Performance;
using UnityEngine;

namespace Framework
{
    /// <summary>
    /// 特效调度纯核（不依赖 UnityEngine，可 EditMode 单测）：只管"预算准入 + 按时长过期"的账本，
    /// 不碰 GameObject/粒子。id ↔ 实例的映射与实际取还由 <see cref="VfxManager"/> 负责。
    /// <para>
    /// 预算超限即丢弃（返回 0）——表现降级优先于低端机卡顿/OOM，是 <see cref="DeviceTier"/> 削峰的落点。
    /// </para>
    /// <para>
    /// 类别（见 ADR-018）：业务用整数给特效分类并配置类别上限、预留名额与优先级。准入顺序为
    /// 类别上限 → 总预算扣除其他类别未用满的预留 → 预算满时挤掉优先级严格更低、且不动用其预留的最早一项；
    /// 本类别预留未用满时保证准入。未配置的类别（含默认的 0）上限不限、无预留、优先级 0。
    /// </para>
    /// </summary>
    public sealed class VfxScheduler
    {
        private struct Entry
        {
            public int Id;
            public float Remaining; // 剩余存活秒；Manual 项忽略
            public bool Manual;     // duration<0：手动特效，Stop 前不过期
            public int Category;
        }

        private struct CategoryRule
        {
            public int Category;
            public int Cap;
            public int Reserve;
            public int Priority;
        }

        // 按登记顺序排列：下标越小越早，挤占"最早"即取同优先级里下标最小的。
        private readonly List<Entry> _active = new List<Entry>();
        // 类别数很少（个位数），线性表比字典更省且遍历序固定。
        private readonly List<CategoryRule> _rules = new List<CategoryRule>();
        private int _nextId = 1;

        /// <summary>并发上限；&lt;=0 表示不限。</summary>
        public int Budget { get; set; }

        /// <summary>当前存活特效数。</summary>
        public int ActiveCount => _active.Count;

        /// <summary>构造调度器。</summary>
        /// <param name="budget">并发上限（&lt;=0 不限）。</param>
        public VfxScheduler(int budget)
        {
            Budget = budget;
        }

        /// <summary>
        /// 配置（或改写）一个类别的预算规则。已在播的特效不受影响，之后的准入按新规则判定。
        /// </summary>
        /// <param name="category">业务定义的类别号。</param>
        /// <param name="cap">本类别同时存活上限；&lt;=0 不限。</param>
        /// <param name="reserve">预留名额：本类别未用满时，其他类别不能占用这些名额；本类别在预留内保证准入。</param>
        /// <param name="priority">优先级，越大越重要；预算满时只挤掉严格更低的。</param>
        /// <exception cref="ArgumentOutOfRangeException">预留为负，或上限不为 0 时预留超过上限。</exception>
        public void ConfigureCategory(int category, int cap, int reserve, int priority)
        {
            if (reserve < 0 || (cap > 0 && reserve > cap))
                throw new ArgumentOutOfRangeException(nameof(reserve), "预留须 ≥0 且不超过类别上限。");

            var rule = new CategoryRule { Category = category, Cap = cap, Reserve = reserve, Priority = priority };
            for (int i = 0; i < _rules.Count; i++)
            {
                if (_rules[i].Category == category)
                {
                    _rules[i] = rule;
                    return;
                }
            }
            _rules.Add(rule);
        }

        /// <summary>某类别当前存活数。</summary>
        public int CountOf(int category)
        {
            int count = 0;
            for (int i = 0; i < _active.Count; i++)
                if (_active[i].Category == category) count++;
            return count;
        }

        /// <summary>
        /// 尝试登记一个默认类别（0）的特效。超预算返回 0（应丢弃）；否则返回 &gt;0 的 id。
        /// <paramref name="duration"/> &lt;0 视为手动特效（Stop 前不自动过期）。
        /// </summary>
        public int TryRegister(float duration) => TryRegister(duration, 0, out _);

        /// <summary>
        /// 按类别规则尝试登记一个特效。拒绝返回 0；准入返回 &gt;0 的 id，
        /// 若为此挤掉了一项，<paramref name="evictedId"/> 为其 id（已从账本移除，调用方须回收其实例），否则为 0。
        /// </summary>
        /// <param name="duration">存活秒；&lt;0 为手动特效。</param>
        /// <param name="category">类别号。</param>
        /// <param name="evictedId">被挤掉的特效 id，没有为 0。</param>
        public int TryRegister(float duration, int category, out int evictedId)
        {
            evictedId = 0;
            if (!Decide(category, out int victim))
                return 0;

            if (victim >= 0)
            {
                evictedId = _active[victim].Id;
                _active.RemoveAt(victim);
            }

            int id = _nextId++;
            _active.Add(new Entry { Id = id, Remaining = duration, Manual = duration < 0f, Category = category });
            return id;
        }

        /// <summary>
        /// 预检：此刻登记该类别的特效会不会被准入（可能伴随挤占）。不改账本，供加载前削峰。
        /// </summary>
        public bool CanAdmit(int category) => Decide(category, out _);

        /// <summary>
        /// 推进 <paramref name="dt"/> 秒，把到期特效 id 填入 <paramref name="expired"/>（先清空）。手动特效不过期。
        /// </summary>
        public void Tick(float dt, List<int> expired)
        {
            expired.Clear();
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                Entry e = _active[i];
                if (e.Manual)
                    continue;

                e.Remaining -= dt;
                if (e.Remaining <= 0f)
                {
                    expired.Add(e.Id);
                    _active.RemoveAt(i);
                }
                else
                {
                    _active[i] = e;
                }
            }
        }

        /// <summary>手动移除（Stop）；返回该 id 是否存在。</summary>
        public bool Remove(int id)
        {
            for (int i = 0; i < _active.Count; i++)
            {
                if (_active[i].Id == id)
                {
                    _active.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        /// <summary>清空全部（Shutdown）。类别规则保留。</summary>
        public void Clear() => _active.Clear();

        /// <summary>
        /// 准入判定（不改账本）。返回是否准入；<paramref name="victim"/> 为需要先挤掉的项在 _active 中的下标，-1 表示无需挤占。
        /// </summary>
        private bool Decide(int category, out int victim)
        {
            victim = -1;
            CategoryRule rule = RuleOf(category);
            int own = CountOf(category);
            if (rule.Cap > 0 && own >= rule.Cap)
                return false;
            if (Budget <= 0)
                return true;

            if (own < rule.Reserve)
            {
                // 预留内保证准入：名额本就为本类别留着，没空位时挤掉别处超出其预留的最低优先级项。
                if (_active.Count < Budget)
                    return true;
                victim = FindVictim(int.MaxValue);
                return victim >= 0;
            }

            if (_active.Count + UnusedReserveExcept(category) < Budget)
                return true;

            victim = FindVictim(rule.Priority);
            return victim >= 0;
        }

        /// <summary>
        /// 找可挤掉的项：优先级严格低于 <paramref name="belowPriority"/>、所在类别当前超出其预留（不动用别人的预留），
        /// 取优先级最低者，同优先级取最早的。没有返回 -1。
        /// </summary>
        private int FindVictim(int belowPriority)
        {
            int victim = -1;
            int victimPriority = int.MaxValue;
            for (int i = 0; i < _active.Count; i++)
            {
                CategoryRule r = RuleOf(_active[i].Category);
                if (r.Priority >= belowPriority || r.Priority >= victimPriority)
                    continue;
                if (r.Reserve > 0 && CountOf(r.Category) <= r.Reserve)
                    continue;
                victim = i;
                victimPriority = r.Priority;
            }
            return victim;
        }

        /// <summary>除指定类别外，所有已配置类别尚未用满的预留名额之和。</summary>
        private int UnusedReserveExcept(int category)
        {
            int sum = 0;
            for (int i = 0; i < _rules.Count; i++)
            {
                CategoryRule r = _rules[i];
                if (r.Category == category || r.Reserve <= 0)
                    continue;
                int unused = r.Reserve - CountOf(r.Category);
                if (unused > 0) sum += unused;
            }
            return sum;
        }

        /// <summary>取类别规则；未配置的类别不限上限、无预留、优先级 0。</summary>
        private CategoryRule RuleOf(int category)
        {
            for (int i = 0; i < _rules.Count; i++)
                if (_rules[i].Category == category) return _rules[i];
            return new CategoryRule { Category = category };
        }
    }

    /// <summary>特效播放选项。</summary>
    public struct VfxPlayOptions
    {
        /// <summary>存活时长：&gt;0 固定秒；0 自动（取粒子系统时长）；&lt;0 手动（Stop 前不回收，用于持续光环等）。</summary>
        public float Duration;

        /// <summary>跟随目标（可空）；非空时每帧把特效位置贴到目标 + <see cref="FollowOffset"/>。</summary>
        public Transform Follow;

        /// <summary>跟随偏移。</summary>
        public Vector3 FollowOffset;

        /// <summary>预算类别（业务定义，见 <see cref="VfxManager.ConfigureCategory"/>）；默认 0 为未分类。</summary>
        public int Category;
    }

    /// <summary>
    /// 特效管理器（opt-in）：架在框架既有 <see cref="IGameObjectProvider"/>（池化取还）之上，补四件缺口——
    /// ① 按时长/粒子自动回收；② 跟随目标；③ 按 <see cref="DeviceTier"/> 的同屏并发上限削峰；
    /// ④ 按类别分配预算并按优先级挤占（ADR-018），低价值特效不会挤掉关键特效。
    /// <para>
    /// 刻意<b>不</b>做成 <c>FrameworkComponent</c> 进 GameEntry 管理清单——特效偏表现、按需接入，
    /// 由业务经 <see cref="Create"/> 创建（或直接挂组件）。访问点 <see cref="Manager"/>，未创建时为 null。
    /// 表现细节（特效资源怎么配、播不播由谁决定）仍属业务。
    /// </para>
    /// </summary>
    public sealed class VfxManager : MonoBehaviour
    {
        private struct ActiveVfx
        {
            public GameObject Go;
            public Transform Follow;
            public Vector3 Offset;
        }

        private IGameObjectProvider _provider;
        private bool _ownsProvider;

        /// <summary>已销毁标记，OnDestroy 最先置位，供在途 PlayAsync 判断迟到实例无处安放。</summary>
        private bool _destroyed;
        private VfxScheduler _scheduler;
        // 档位派生的预算（玩家改档可变）；显式设 Budget 后转为固定，不再跟档位。
        private bool _autoBudgetFromTier = true;

        private readonly Dictionary<int, ActiveVfx> _instances = new Dictionary<int, ActiveVfx>();
        private readonly List<int> _expiredBuffer = new List<int>();

        /// <summary>当前特效管理器；未创建时为 null（特效功能未接入）。</summary>
        public static VfxManager Manager { get; private set; }

        /// <summary>同屏并发上限；读为当前值，写则固定为该值（不再跟设备档位）。</summary>
        public int Budget
        {
            get => _scheduler.Budget;
            set { _scheduler.Budget = value; _autoBudgetFromTier = false; }
        }

        /// <summary>当前存活特效数。</summary>
        public int ActiveCount => _scheduler != null ? _scheduler.ActiveCount : 0;

        /// <summary>某类别当前存活特效数。</summary>
        public int ActiveCountOf(int category) => _scheduler != null ? _scheduler.CountOf(category) : 0;

        /// <summary>
        /// 配置一个预算类别（见 <see cref="VfxScheduler.ConfigureCategory"/>）。通常在创建后、首次播放前配置。
        /// </summary>
        /// <param name="category">业务定义的类别号，播放时经 <see cref="VfxPlayOptions.Category"/> 指定。</param>
        /// <param name="cap">类别上限；&lt;=0 不限。</param>
        /// <param name="reserve">预留名额。</param>
        /// <param name="priority">优先级，越大越重要。</param>
        public void ConfigureCategory(int category, int cap, int reserve, int priority)
            => _scheduler.ConfigureCategory(category, cap, reserve, priority);

        /// <summary>
        /// 取句柄对应的特效实例，供播放后做一次性调整（染色、缩放）。句柄无效或已回收返回 null；
        /// 实例回收后会被复用，不要长期持有。
        /// </summary>
        public GameObject GetInstance(int handle)
            => handle > 0 && _instances.TryGetValue(handle, out ActiveVfx v) ? v.Go : null;

        /// <summary>
        /// 创建特效管理器（挂在新建的常驻 GameObject 上）。
        /// </summary>
        /// <param name="provider">实例提供者；null 则内部建一个池化 provider（本管理器持有并在销毁时释放）。</param>
        /// <param name="root">挂载父节点（可空，通常传跨场景常驻根）。</param>
        public static VfxManager Create(IGameObjectProvider provider = null, Transform root = null)
        {
            var go = new GameObject("[VfxManager]");
            // 先置为未激活再挂组件，防止 AddComponent 同步触发 Awake 抢先用默认 provider 完成初始化。
            go.SetActive(false);
            if (root != null)
                go.transform.SetParent(root, false);
            var manager = go.AddComponent<VfxManager>();
            manager.EnsureInitialized(provider);
            go.SetActive(true);
            return manager;
        }

        private void Awake()
        {
            // 直接挂组件（未走 Create）时也能自初始化。
            EnsureInitialized(null);
        }

        private void EnsureInitialized(IGameObjectProvider provider)
        {
            if (_scheduler != null)
                return;

            if (provider != null)
            {
                _provider = provider;
                _ownsProvider = false;
            }
            else
            {
                _provider = new PooledGameObjectProvider(transform);
                _ownsProvider = true;
            }
            _scheduler = new VfxScheduler(ResolveBudget());
            Manager = this;
        }

        private int ResolveBudget() => DeviceTierResourceTuning.MaxConcurrentEffects(DeviceTierService.Tier);

        /// <summary>
        /// 播放一个特效并返回句柄（&gt;0）。超并发预算或加载失败返回 0（被丢弃）。
        /// </summary>
        /// <param name="address">特效资源地址（Addressables）。</param>
        /// <param name="position">世界坐标。</param>
        /// <param name="rotation">朝向。</param>
        /// <param name="options">播放选项（时长/跟随）。</param>
        /// <returns>句柄（0 表示未播放）。持续特效（Duration&lt;0）须留句柄以便 <see cref="Stop"/>。</returns>
        public async UniTask<int> PlayAsync(string address, Vector3 position, Quaternion rotation,
            VfxPlayOptions options = default)
        {
            if (string.IsNullOrEmpty(address))
                return 0;

            if (_autoBudgetFromTier)
                _scheduler.Budget = ResolveBudget(); // 档位可能被玩家改，取最新

            // 预算预检：确定会被拒就不加载（低端削峰，省下加载/实例化开销）。
            if (!_scheduler.CanAdmit(options.Category))
                return 0;

            GameObject go = await _provider.GetAsync(address, transform);
            if (go == null)
                return 0;

            // await 期间管理器可能已被销毁：此时 _instances 已清空、自有 provider 已 Dispose，
            // 迟到实例若照常登记就再也没人释放它。销毁前置的 _destroyed 让这条路径可判定。
            if (_destroyed)
            {
                ReleaseOrphan(go);
                return 0;
            }

            go.transform.SetPositionAndRotation(position, rotation);

            float duration = options.Duration;
            if (Mathf.Approximately(duration, 0f))
                duration = DetectDuration(go);

            int id = _scheduler.TryRegister(duration, options.Category, out int evicted);
            if (id <= 0)
            {
                // await 期间并发把预算占满：二次确认失败，归还实例。
                _provider.Release(go);
                return 0;
            }

            // 为高优先级特效腾出的名额：被挤掉的那一项已从账本移除，这里回收它的实例。
            if (evicted > 0 && _instances.TryGetValue(evicted, out ActiveVfx victim))
            {
                _instances.Remove(evicted);
                if (victim.Go != null)
                    _provider.Release(victim.Go);
            }

            if (options.Follow != null)
                go.transform.position = options.Follow.position + options.FollowOffset;

            _instances[id] = new ActiveVfx { Go = go, Follow = options.Follow, Offset = options.FollowOffset };
            return id;
        }

        /// <summary>主动停止并回收一个特效（持续特效必须用它收尾）。无效句柄安全忽略。</summary>
        public void Stop(int handle)
        {
            if (handle <= 0)
                return;

            _scheduler.Remove(handle);
            if (_instances.TryGetValue(handle, out ActiveVfx v))
            {
                _instances.Remove(handle);
                if (v.Go != null)
                    _provider.Release(v.Go);
            }
        }

        private void Update()
        {
            if (_scheduler == null || _instances.Count == 0)
                return;

            // 跟随目标（遍历中不改字典）。
            foreach (KeyValuePair<int, ActiveVfx> kv in _instances)
            {
                ActiveVfx v = kv.Value;
                if (v.Follow != null && v.Go != null)
                    v.Go.transform.position = v.Follow.position + v.Offset;
            }

            // 到期回收（特效随游戏暂停，用缩放时间）。
            _scheduler.Tick(Time.deltaTime, _expiredBuffer);
            for (int i = 0; i < _expiredBuffer.Count; i++)
            {
                int id = _expiredBuffer[i];
                if (_instances.TryGetValue(id, out ActiveVfx v))
                {
                    _instances.Remove(id);
                    if (v.Go != null)
                        _provider.Release(v.Go);
                }
            }
        }

        /// <summary>从粒子系统推导存活时长（取所有子粒子系统 duration+最大生命周期 的最大值）；无粒子兜底 2 秒。</summary>
        private static float DetectDuration(GameObject go)
        {
            float max = 0f;
            ParticleSystem[] systems = go.GetComponentsInChildren<ParticleSystem>();
            for (int i = 0; i < systems.Length; i++)
            {
                ParticleSystem.MainModule main = systems[i].main;
                float d = main.duration + main.startLifetime.constantMax;
                if (d > max)
                    max = d;
            }
            return max > 0f ? max : 2f;
        }

        /// <summary>
        /// 把一个"已经没有归属"的特效实例还掉：provider 由外部持有时正常归还，
        /// 由本管理器持有时它已随销毁 Dispose，只能直接销毁实例，不能再往一个已释放的池里塞。
        /// </summary>
        /// <param name="go">迟到的特效实例。</param>
        private void ReleaseOrphan(GameObject go)
        {
            if (_ownsProvider)
                Destroy(go);
            else
                _provider?.Release(go);
        }

        private void OnDestroy()
        {
            // 置于释放之前：在途的 PlayAsync 回来时据此判断自己已经无处安放。
            _destroyed = true;

            foreach (KeyValuePair<int, ActiveVfx> kv in _instances)
            {
                if (kv.Value.Go != null)
                    _provider?.Release(kv.Value.Go);
            }
            _instances.Clear();
            _scheduler?.Clear();

            if (_ownsProvider)
                (_provider as IDisposable)?.Dispose();

            if (Manager == this)
                Manager = null;
        }
    }
}
