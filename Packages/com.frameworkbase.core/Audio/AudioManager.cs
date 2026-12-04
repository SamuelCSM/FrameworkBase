using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Framework.Performance;
using UnityEngine;

namespace Framework
{
    internal interface IAudioAssetLeaseProvider
    {
        UniTask<AssetLease<AudioClip>> LoadAsync(string address, CancellationToken cancellationToken);
    }

    internal sealed class ResourceAudioAssetLeaseProvider : IAudioAssetLeaseProvider
    {
        public UniTask<AssetLease<AudioClip>> LoadAsync(string address, CancellationToken cancellationToken)
        {
            ResourceManager resources = Core.GameEntry.Resource;
            if (resources == null)
                throw new InvalidOperationException("ResourceManager 尚未初始化。");
            return resources.LoadLeaseAsync<AudioClip>(address, cancellationToken);
        }
    }

    internal interface IAudioPlaybackProbe
    {
        bool IsPlaying(AudioSource source);
    }

    internal sealed class UnityAudioPlaybackProbe : IAudioPlaybackProbe
    {
        public bool IsPlaying(AudioSource source) => source != null && source.isPlaying;
    }

    /// <summary>
    /// 音频管理器（L1，见 ADR-018）。所有 AudioClip 要么由 AssetLease 显式持有，要么是常驻资源的一份引用；
    /// 自然结束、主动停止、被挤占、StopAll、Shutdown、加载取消和失败全部汇入同一个幂等完成路径。
    /// <para>
    /// 音效经 <see cref="SoundVoiceScheduler"/> 准入（同地址间隔 / 并发、总声道按设备档位），参数由 <see cref="SoundProfile"/>
    /// 给出；常驻资源可同步播放（<see cref="TryPlaySound"/>）。音量与静音经 <see cref="IAudioSettingsStore"/> 持久化。
    /// </para>
    /// </summary>
    public class AudioManager : Core.FrameworkComponent<AudioManager>
    {
        private sealed class PlaybackRecord
        {
            public long Id;
            public AudioSource Source;
            public AssetLease<AudioClip> Lease;      // 按需加载或经异步接口播放常驻资源时持有
            public string ResidentAddress;           // 同步播放常驻资源时持有一份常驻引用
            public CancellationTokenSource Lifetime; // 只有异步播放有
            public AudioPlaybackState State;
            public float VolumeScale;

            /// <summary>回池前清空引用，避免池中记录拖住资源与 AudioSource。</summary>
            public void Reset()
            {
                Id = 0;
                Source = null;
                Lease = null;
                ResidentAddress = null;
                Lifetime = null;
                State = AudioPlaybackState.Invalid;
                VolumeScale = 1f;
            }
        }

        private enum CompletionReason
        {
            Natural,
            Stopped,
            Stolen,
            StopAll,
            Shutdown
        }

        /// <summary>音量修改后多久落盘（秒，真实时间）；拖动滑条期间只在停手后写一次。</summary>
        private const double SettingsSaveDelay = 0.5d;

        private static readonly SoundProfile DefaultProfile = new SoundProfile();

        private readonly IAudioAssetLeaseProvider _assetProvider;
        private readonly IAudioPlaybackProbe _playbackProbe;
        private readonly IAudioSettingsStore _settingsStore;
        private readonly IAudioRandom _random;
        private readonly Func<double> _clock;
        private readonly Dictionary<long, PlaybackRecord> _activeSounds = new Dictionary<long, PlaybackRecord>();
        private readonly Dictionary<long, CancellationTokenSource> _pendingSounds = new Dictionary<long, CancellationTokenSource>();
        private readonly List<long> _completionBuffer = new List<long>();
        private readonly Stack<PlaybackRecord> _recordPool = new Stack<PlaybackRecord>();
        private readonly ResidentAudioClips _residents = new ResidentAudioClips();
        private readonly SoundVoiceScheduler _voices = new SoundVoiceScheduler(0);
        private readonly Action<string> _releaseResidentRef;

        private AudioSourcePool _audioSourcePool;
        private AudioSource _musicSource;
        private AssetLease<AudioClip> _musicLease;
        private CancellationTokenSource _musicOperationCts;
        private CancellationTokenSource _lifetimeCts;
        private string _currentMusicAddress;
        private long _nextPlaybackId;
        private bool _isShuttingDown;
        private bool _maxVoicesFixed;

        private float _masterVolume = 1f;
        private float _musicVolume = 1f;
        private float _soundVolume = 1f;
        private bool _isMuted;
        private bool _settingsDirty;
        private double _settingsDirtyAt;

        /// <summary>运行时入口：Addressables 加载、Unity 播放探测、设备级偏好持久化、UnityEngine.Random、真实时间。</summary>
        public AudioManager() : this(new ResourceAudioAssetLeaseProvider(), new UnityAudioPlaybackProbe(),
            new PrefsAudioSettingsStore(), new UnityAudioRandom(), () => Time.unscaledTimeAsDouble) { }

        /// <summary>测试入口：设置不持久化、时钟恒为 0，其余依赖由测试注入。</summary>
        internal AudioManager(IAudioAssetLeaseProvider assetProvider, IAudioPlaybackProbe playbackProbe)
            : this(assetProvider, playbackProbe, new NullAudioSettingsStore(), new UnityAudioRandom(), () => 0d) { }

        /// <summary>完整注入入口（测试可替换设置存储、随机源与时钟）。</summary>
        internal AudioManager(IAudioAssetLeaseProvider assetProvider, IAudioPlaybackProbe playbackProbe,
            IAudioSettingsStore settingsStore, IAudioRandom random, Func<double> clock)
        {
            _assetProvider = assetProvider ?? throw new ArgumentNullException(nameof(assetProvider));
            _playbackProbe = playbackProbe ?? throw new ArgumentNullException(nameof(playbackProbe));
            _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
            _random = random ?? throw new ArgumentNullException(nameof(random));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _releaseResidentRef = address => _residents.Release(address);
        }

        /// <summary>主音量（0..1）；修改会去抖持久化。</summary>
        public float MasterVolume
        {
            get => _masterVolume;
            set { _masterVolume = Mathf.Clamp01(value); UpdateAllVolumes(); MarkSettingsDirty(); }
        }

        /// <summary>音乐音量（0..1）；修改会去抖持久化。</summary>
        public float MusicVolume
        {
            get => _musicVolume;
            set { _musicVolume = Mathf.Clamp01(value); UpdateMusicVolume(); MarkSettingsDirty(); }
        }

        /// <summary>音效音量（0..1）；修改会去抖持久化，并立即作用于正在播放的音效。</summary>
        public float SoundVolume
        {
            get => _soundVolume;
            set { _soundVolume = Mathf.Clamp01(value); UpdateSoundVolumes(); MarkSettingsDirty(); }
        }

        /// <summary>是否静音；修改会去抖持久化。</summary>
        public bool IsMuted
        {
            get => _isMuted;
            set { _isMuted = value; UpdateAllVolumes(); MarkSettingsDirty(); }
        }

        /// <summary>
        /// 音效总声道上限（不含音乐）。初始化时按设备档位取 <see cref="DeviceTierResourceTuning.MaxConcurrentSounds"/>；
        /// 显式赋值后固定为该值（&lt;=0 不限）。
        /// </summary>
        public int MaxVoices
        {
            get => _voices.MaxVoices;
            set { _voices.MaxVoices = value; _maxVoicesFixed = true; }
        }

        /// <summary>当前正在发声（含暂停）的音效数，供性能探针读取。</summary>
        public int ActiveVoiceCount => _activeSounds.Count;

        internal int ActiveSoundCount => _activeSounds.Count;
        internal int PendingSoundCount => _pendingSounds.Count;
        internal int ResidentRefsOf(string address) => _residents.RefsOf(address);

        /// <summary>框架启动时初始化：读取持久化的音量设置、按设备档位定声道上限并预热同等数量的 AudioSource。</summary>
        public override void OnInit()
        {
            _isShuttingDown = false;
            _lifetimeCts?.Dispose();
            _lifetimeCts = new CancellationTokenSource();
            LoadSettings();
            if (!_maxVoicesFixed)
                _voices.MaxVoices = DeviceTierResourceTuning.MaxConcurrentSounds(DeviceTierService.Tier);
            // 预热到声道上限：调度器保证同时发声不超过上限，播放高峰期不会再新建 AudioSource。
            _audioSourcePool = new AudioSourcePool(_voices.MaxVoices > 0 ? _voices.MaxVoices : 10);
            CreateMusicSource();
            GameLog.Log("AudioManager 初始化");
        }

        /// <summary>每帧：回收自然播完的音效，到点落盘被修改的音量设置。</summary>
        public override void OnUpdate(float deltaTime)
        {
            _completionBuffer.Clear();
            foreach (KeyValuePair<long, PlaybackRecord> pair in _activeSounds)
            {
                PlaybackRecord record = pair.Value;
                if (record.State == AudioPlaybackState.Playing &&
                    (record.Source == null || !_playbackProbe.IsPlaying(record.Source)))
                {
                    _completionBuffer.Add(pair.Key);
                }
            }

            for (int i = 0; i < _completionBuffer.Count; i++)
                CompleteSound(_completionBuffer[i], CompletionReason.Natural);

            if (_settingsDirty && _clock() - _settingsDirtyAt >= SettingsSaveDelay)
                FlushSettings();
        }

        /// <summary>框架关闭：先落盘未保存的设置，再停止全部声音、释放常驻资源与对象。</summary>
        public override void OnShutdown()
        {
            if (_isShuttingDown)
                return;

            FlushSettings();
            _isShuttingDown = true;
            CancelCurrentMusicOperation();
            try { _lifetimeCts?.Cancel(); } catch { }

            StopMusicImmediate();
            StopAllSounds(CompletionReason.Shutdown);
            _residents.Clear();
            _voices.Clear();
            _audioSourcePool?.Clear();
            _audioSourcePool = null;

            if (_musicSource != null)
            {
                DestroyGameObject(_musicSource.gameObject);
                _musicSource = null;
            }

            _lifetimeCts?.Dispose();
            _lifetimeCts = null;
            GameLog.Log("AudioManager 关闭");
        }

        /// <summary>立即把音量设置写入存储（平时由 OnUpdate 去抖写入，切后台等时机可主动调用）。没有改动时不写。</summary>
        public void FlushSettings()
        {
            if (!_settingsDirty)
                return;

            _settingsDirty = false;
            try
            {
                _settingsStore.Save(new AudioSettingsData
                {
                    Master = _masterVolume,
                    Music = _musicVolume,
                    Sound = _soundVolume,
                    Muted = _isMuted,
                });
            }
            catch (Exception ex)
            {
                GameLog.Warning("AudioManager: 保存音量设置失败：" + ex.Message);
            }
        }

        // ─────────────────────────── 常驻资源 ───────────────────────────

        /// <summary>
        /// 登记一个由调用方持有的常驻 AudioClip（运行期生成、Resources 加载等），之后该地址可同步播放，
        /// 异步播放与音乐也不再经 ResourceManager 加载。
        /// </summary>
        /// <param name="address">播放时使用的地址。</param>
        /// <param name="clip">资源；调用方须保证它活到令牌释放且在播声音结束（在播声音各持一份引用）。</param>
        /// <returns>登记令牌，释放即撤销登记；重复释放无效。</returns>
        /// <exception cref="InvalidOperationException">地址已登记了另一个 clip，或管理器未初始化。</exception>
        public IDisposable RegisterResidentClip(string address, AudioClip clip)
        {
            if (string.IsNullOrWhiteSpace(address))
                throw new ArgumentException("音频地址不能为空。", nameof(address));
            if (clip == null)
                throw new ArgumentNullException(nameof(clip));
            ThrowIfUnavailable();
            return _residents.Register(address, clip, null);
        }

        /// <summary>
        /// 经 ResourceManager 预加载一组音频并常驻（已常驻的地址只加一份引用）。加载失败的地址记入
        /// <see cref="AudioPreloadGroup.FailedAddresses"/>，不抛异常；取消时已加载的部分会全部归还。
        /// </summary>
        /// <param name="addresses">地址列表。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>预加载组；释放即退租。</returns>
        public async UniTask<AudioPreloadGroup> PreloadAsync(IReadOnlyList<string> addresses,
            CancellationToken cancellationToken = default)
        {
            if (addresses == null)
                throw new ArgumentNullException(nameof(addresses));
            ThrowIfUnavailable();

            var registrations = new List<IDisposable>(addresses.Count);
            var failed = new List<string>();
            using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                       cancellationToken, _lifetimeCts.Token))
            {
                try
                {
                    for (int i = 0; i < addresses.Count; i++)
                    {
                        string address = addresses[i];
                        if (string.IsNullOrWhiteSpace(address))
                            continue;

                        if (!_residents.Contains(address))
                        {
                            AssetLease<AudioClip> lease = await _assetProvider.LoadAsync(address, linked.Token);
                            if (lease == null)
                            {
                                failed.Add(address);
                                continue;
                            }

                            if (!_residents.Contains(address))
                            {
                                registrations.Add(_residents.Register(address, lease.Asset, lease.Dispose));
                                continue;
                            }

                            // 等待加载期间别处登记了同一地址：沿用已有的常驻条目，归还本次租约。
                            lease.Dispose();
                        }

                        // 已常驻：只为本组加一份登记引用。
                        _residents.TryAcquire(address, out AudioClip existing);
                        registrations.Add(_residents.Register(address, existing, null));
                        _residents.Release(address);
                    }
                }
                catch
                {
                    for (int i = 0; i < registrations.Count; i++)
                        registrations[i].Dispose();
                    throw;
                }
            }

            if (failed.Count > 0)
                GameLog.Warning("AudioManager.PreloadAsync: 以下音频加载失败：" + string.Join(", ", failed));
            return new AudioPreloadGroup(registrations, failed);
        }

        /// <summary>地址当前是否常驻（可经 <see cref="TryPlaySound"/> 同步播放）。</summary>
        public bool IsResident(string address) => address != null && _residents.Contains(address);

        // ─────────────────────────── 音乐 ───────────────────────────

        /// <summary>播放背景音乐。新调用会取消上一条未完成的音乐加载/淡变操作；常驻地址不再加载。</summary>
        public async UniTask PlayMusicAsync(
            string address,
            bool loop = true,
            float fadeTime = 0f,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(address))
                throw new ArgumentException("音乐地址不能为空。", nameof(address));
            ThrowIfUnavailable();

            if (_currentMusicAddress == address && _musicSource != null && _musicSource.isPlaying)
                return;

            CancellationTokenSource operation = BeginMusicOperation(cancellationToken);
            AssetLease<AudioClip> incomingLease = null;
            try
            {
                await StopMusicCoreAsync(fadeTime, operation.Token);
                incomingLease = await AcquireClipAsync(address, operation.Token);
                if (incomingLease == null)
                {
                    GameLog.Error($"PlayMusicAsync: 加载音乐失败 - {address}");
                    return;
                }

                operation.Token.ThrowIfCancellationRequested();
                _musicLease = incomingLease;
                incomingLease = null; // 所有权转交给 Manager。
                _currentMusicAddress = address;
                _musicSource.clip = _musicLease.Asset;
                _musicSource.loop = loop;

                if (fadeTime > 0f)
                {
                    _musicSource.volume = 0f;
                    _musicSource.Play();
                    await FadeVolumeAsync(_musicSource, GetEffectiveMusicVolume(), fadeTime, operation.Token);
                }
                else
                {
                    _musicSource.volume = GetEffectiveMusicVolume();
                    _musicSource.Play();
                }
            }
            finally
            {
                incomingLease?.Dispose();
                if (ReferenceEquals(_musicOperationCts, operation))
                    _musicOperationCts = null;
                operation.Dispose();
            }
        }

        /// <summary>停止背景音乐（可淡出），并取消在途的音乐加载 / 淡变。</summary>
        public void StopMusic(float fadeTime = 0f)
        {
            if (_musicSource == null)
                return;

            CancellationTokenSource operation = BeginMusicOperation(CancellationToken.None);
            StopMusicOperationAsync(fadeTime, operation).Forget();
        }

        /// <summary>暂停背景音乐。</summary>
        public void PauseMusic()
        {
            if (_musicSource != null && _musicSource.isPlaying)
                _musicSource.Pause();
        }

        /// <summary>恢复被暂停的背景音乐。</summary>
        public void ResumeMusic()
        {
            if (_musicSource != null && _musicSource.clip != null)
                _musicSource.UnPause();
        }

        /// <summary>StopMusic 的异步主体：淡出后释放音乐资源，操作结束时归还自己的取消源。</summary>
        private async UniTaskVoid StopMusicOperationAsync(float fadeTime, CancellationTokenSource operation)
        {
            try { await StopMusicCoreAsync(fadeTime, operation.Token); }
            catch (OperationCanceledException) { }
            finally
            {
                if (ReferenceEquals(_musicOperationCts, operation))
                    _musicOperationCts = null;
                operation.Dispose();
            }
        }

        /// <summary>淡出（可取消）并停止当前音乐，无论是否被取消都释放音乐租约。</summary>
        private async UniTask StopMusicCoreAsync(float fadeTime, CancellationToken cancellationToken)
        {
            AssetLease<AudioClip> leaseToRelease = _musicLease;
            _musicLease = null;
            _currentMusicAddress = null;

            try
            {
                if (_musicSource != null && _musicSource.clip != null && fadeTime > 0f && _musicSource.isPlaying)
                    await FadeVolumeAsync(_musicSource, 0f, fadeTime, cancellationToken);
            }
            finally
            {
                if (_musicSource != null)
                {
                    _musicSource.Stop();
                    _musicSource.clip = null;
                }
                leaseToRelease?.Dispose();
            }
        }

        /// <summary>关闭路径：不淡出，立即停止并释放音乐租约。</summary>
        private void StopMusicImmediate()
        {
            if (_musicSource != null)
            {
                _musicSource.Stop();
                _musicSource.clip = null;
            }
            _musicLease?.Dispose();
            _musicLease = null;
            _currentMusicAddress = null;
        }

        // ─────────────────────────── 音效 ───────────────────────────

        /// <summary>
        /// 以默认参数播放音效并返回代际安全句柄：<paramref name="position"/> 为 null 时 2D，有值时在该点 3D 播放
        /// （原点也是合法坐标）。被限流或声道已满时返回无效句柄。
        /// </summary>
        public UniTask<AudioPlaybackHandle> PlaySoundAsync(
            string address,
            Vector3? position = null,
            CancellationToken cancellationToken = default)
            => PlaySoundAsync(address, DefaultProfile, position, cancellationToken);

        /// <summary>
        /// 按 <paramref name="profile"/> 播放音效并返回代际安全句柄。常驻地址不再加载；否则异步加载，取消会立即结束调用，
        /// 共享资源的迟到加载结果由 AssetLease 自动归还。准入在资源就绪、开始发声的那一刻判定，被限流或声道已满时返回无效句柄。
        /// </summary>
        /// <exception cref="ArgumentException">地址为空，或 profile 强制 3D 却没有给位置。</exception>
        public async UniTask<AudioPlaybackHandle> PlaySoundAsync(
            string address,
            SoundProfile profile,
            Vector3? position = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(address))
                throw new ArgumentException("音效地址不能为空。", nameof(address));
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));
            ThrowIfUnavailable();
            // 加载前先换算，让“强制 3D 缺位置”这类调用错误立刻暴露，而不是等加载完成。
            ResolvedSound resolved = SoundParameterResolver.Resolve(profile, position.HasValue, _random);

            long id = ++_nextPlaybackId;
            CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetimeCts.Token);
            _pendingSounds[id] = lifetime;

            AssetLease<AudioClip> lease = null;
            bool transferred = false;
            try
            {
                lease = await AcquireClipAsync(address, lifetime.Token);
                if (lease == null)
                {
                    GameLog.Error($"PlaySoundAsync: 加载音效失败 - {address}");
                    return default;
                }

                lifetime.Token.ThrowIfCancellationRequested();
                if (!_pendingSounds.Remove(id))
                    throw new OperationCanceledException(lifetime.Token);

                PlaybackRecord record = StartVoice(id, address, lease.Asset, profile, resolved, position);
                if (record == null)
                    return default;

                record.Lease = lease;
                record.Lifetime = lifetime;
                lease = null;
                transferred = true;
                return new AudioPlaybackHandle(this, id);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                GameLog.Error($"PlaySoundAsync: 播放音效异常 [{address}]：{ex.Message}");
                return default;
            }
            finally
            {
                lease?.Dispose();
                if (!transferred)
                {
                    _pendingSounds.Remove(id);
                    lifetime.Dispose();
                }
            }
        }

        /// <summary>
        /// 同步播放一个常驻音效：不加载、不跨帧、稳态不分配，供一帧内大量触发的场景使用。
        /// </summary>
        /// <param name="address">已常驻的地址（见 <see cref="RegisterResidentClip"/> / <see cref="PreloadAsync"/>）。</param>
        /// <param name="profile">播放参数。</param>
        /// <param name="position">null 为 2D，有值为该点 3D。</param>
        /// <param name="handle">成功时的句柄。</param>
        /// <returns>false：地址未常驻、被限流、声道已满或管理器不可用。</returns>
        /// <exception cref="ArgumentException">profile 强制 3D 却没有给位置。</exception>
        public bool TryPlaySound(string address, SoundProfile profile, Vector3? position, out AudioPlaybackHandle handle)
        {
            handle = default;
            if (address == null || profile == null || _isShuttingDown || _audioSourcePool == null)
                return false;
            if (!_residents.TryAcquire(address, out AudioClip clip))
                return false;

            ResolvedSound resolved;
            try
            {
                resolved = SoundParameterResolver.Resolve(profile, position.HasValue, _random);
            }
            catch
            {
                _residents.Release(address);
                throw;
            }

            long id = ++_nextPlaybackId;
            PlaybackRecord record = StartVoice(id, address, clip, profile, resolved, position);
            if (record == null)
            {
                _residents.Release(address);
                return false;
            }

            record.ResidentAddress = address;
            handle = new AudioPlaybackHandle(this, id);
            return true;
        }

        /// <summary>停止一个音效；句柄无效或已结束返回 false。</summary>
        public bool StopSound(AudioPlaybackHandle handle)
        {
            if (!Owns(handle))
                return false;
            return CompleteSound(handle.PlaybackId, CompletionReason.Stopped);
        }

        /// <summary>暂停一个正在播放的音效（暂停中仍占声道）。</summary>
        public bool PauseSound(AudioPlaybackHandle handle)
        {
            if (!Owns(handle) || !_activeSounds.TryGetValue(handle.PlaybackId, out PlaybackRecord record) ||
                record.State != AudioPlaybackState.Playing)
                return false;

            record.Source.Pause();
            record.State = AudioPlaybackState.Paused;
            return true;
        }

        /// <summary>恢复一个被暂停的音效。</summary>
        public bool ResumeSound(AudioPlaybackHandle handle)
        {
            if (!Owns(handle) || !_activeSounds.TryGetValue(handle.PlaybackId, out PlaybackRecord record) ||
                record.State != AudioPlaybackState.Paused)
                return false;

            record.Source.UnPause();
            record.State = AudioPlaybackState.Playing;
            return true;
        }

        /// <summary>停止全部音效并取消在途加载（不影响音乐）。</summary>
        public void StopAllSounds() => StopAllSounds(CompletionReason.StopAll);

        /// <summary>取消全部在途加载并以给定原因完成全部在播音效。</summary>
        private void StopAllSounds(CompletionReason reason)
        {
            if (_pendingSounds.Count > 0)
            {
                var pending = new List<CancellationTokenSource>(_pendingSounds.Values);
                for (int i = 0; i < pending.Count; i++)
                {
                    try { pending[i].Cancel(); } catch { }
                }
            }

            if (_activeSounds.Count == 0)
                return;

            _completionBuffer.Clear();
            _completionBuffer.AddRange(_activeSounds.Keys);
            for (int i = 0; i < _completionBuffer.Count; i++)
                CompleteSound(_completionBuffer[i], reason);
        }

        /// <summary>
        /// 资源就绪后的共同发声路径：经调度器准入（必要时先回收被挤掉的声音以腾出 AudioSource），
        /// 写入换算好的参数并开始播放。未准入返回 null，调用方负责归还资源引用。
        /// </summary>
        private PlaybackRecord StartVoice(long id, string address, AudioClip clip, SoundProfile profile,
            in ResolvedSound resolved, Vector3? position)
        {
            SoundAdmission admission = _voices.TryAdmit(id, address, profile.Priority, profile.MaxInstances,
                profile.MinInterval, _clock());
            if (!admission.Admitted)
                return null;
            if (admission.EvictedId != 0)
                CompleteSound(admission.EvictedId, CompletionReason.Stolen);

            AudioSource source = _audioSourcePool.Get();
            if (source == null)
            {
                _voices.Release(id);
                GameLog.Error("AudioManager: 无法获取 AudioSource");
                return null;
            }

            source.clip = clip;
            source.loop = false;
            source.volume = GetEffectiveSoundVolume() * resolved.VolumeScale;
            source.pitch = resolved.Pitch;
            source.spatialBlend = resolved.SpatialBlend;
            source.dopplerLevel = 0f;
            source.rolloffMode = resolved.Rolloff;
            source.minDistance = resolved.MinDistance;
            source.maxDistance = resolved.MaxDistance;
            source.spread = resolved.Spread;
            source.transform.position = position ?? Vector3.zero;

            PlaybackRecord record = _recordPool.Count > 0 ? _recordPool.Pop() : new PlaybackRecord();
            record.Id = id;
            record.Source = source;
            record.State = AudioPlaybackState.Playing;
            record.VolumeScale = resolved.VolumeScale;
            _activeSounds.Add(id, record);
            source.Play();
            return record;
        }

        /// <summary>
        /// 唯一的完成路径：先从表中摘除（同帧竞态只允许第一个终态释放所有权），归还声道、AudioSource 与资源引用，记录回池。
        /// </summary>
        private bool CompleteSound(long id, CompletionReason reason)
        {
            if (!_activeSounds.TryGetValue(id, out PlaybackRecord record))
                return false;

            _activeSounds.Remove(id);
            _voices.Release(id);
            record.State = AudioPlaybackState.Completed;
            if (record.Lifetime != null)
            {
                try { record.Lifetime.Cancel(); } catch { }
            }

            if (record.Source != null)
            {
                record.Source.Stop();
                record.Source.clip = null;
                _audioSourcePool?.Release(record.Source);
            }

            record.Lease?.Dispose();
            if (record.ResidentAddress != null)
                _residents.Release(record.ResidentAddress);
            record.Lifetime?.Dispose();
            record.Reset();
            _recordPool.Push(record);
            return true;
        }

        internal bool IsSoundActive(long playbackId) => _activeSounds.ContainsKey(playbackId);

        internal AudioPlaybackState GetSoundState(long playbackId) =>
            _activeSounds.TryGetValue(playbackId, out PlaybackRecord record)
                ? record.State
                : playbackId > 0 ? AudioPlaybackState.Completed : AudioPlaybackState.Invalid;

        private bool Owns(AudioPlaybackHandle handle) =>
            handle.IsOwnedBy(this) && handle.PlaybackId > 0 && _activeSounds.ContainsKey(handle.PlaybackId);

        /// <summary>
        /// 取得一份资源租约：常驻地址包一层“归还常驻引用”的租约（不加载），否则经资源提供者加载。
        /// </summary>
        private UniTask<AssetLease<AudioClip>> AcquireClipAsync(string address, CancellationToken cancellationToken)
        {
            if (_residents.TryAcquire(address, out AudioClip clip))
                return UniTask.FromResult(new AssetLease<AudioClip>(address, clip, _releaseResidentRef));
            return _assetProvider.LoadAsync(address, cancellationToken);
        }

        // ─────────────────────────── 设置 ───────────────────────────

        /// <summary>初始化时读取持久化设置；读取失败沿用默认值，不阻断启动。</summary>
        private void LoadSettings()
        {
            _settingsDirty = false;
            try
            {
                if (_settingsStore.TryLoad(out AudioSettingsData data))
                {
                    _masterVolume = Mathf.Clamp01(data.Master);
                    _musicVolume = Mathf.Clamp01(data.Music);
                    _soundVolume = Mathf.Clamp01(data.Sound);
                    _isMuted = data.Muted;
                }
            }
            catch (Exception ex)
            {
                GameLog.Warning("AudioManager: 读取音量设置失败，使用默认值：" + ex.Message);
            }
        }

        /// <summary>记下设置已改动；连续修改只刷新时间点，停手 <see cref="SettingsSaveDelay"/> 秒后由 OnUpdate 落盘。</summary>
        private void MarkSettingsDirty()
        {
            _settingsDirty = true;
            _settingsDirtyAt = _clock();
        }

        private CancellationTokenSource BeginMusicOperation(CancellationToken callerToken)
        {
            CancelCurrentMusicOperation();
            CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(
                callerToken,
                _lifetimeCts?.Token ?? CancellationToken.None);
            _musicOperationCts = operation;
            return operation;
        }

        private void ThrowIfUnavailable()
        {
            if (_isShuttingDown || _lifetimeCts == null || _audioSourcePool == null)
                throw new InvalidOperationException("AudioManager 尚未初始化或已经关闭。");
        }

        private void CreateMusicSource()
        {
            var musicObject = new GameObject("MusicSource");
            if (Application.isPlaying)
                UnityEngine.Object.DontDestroyOnLoad(musicObject);
            _musicSource = musicObject.AddComponent<AudioSource>();
            _musicSource.playOnAwake = false;
            _musicSource.loop = true;
            _musicSource.spatialBlend = 0f;
            _musicSource.volume = GetEffectiveMusicVolume();
        }

        private static async UniTask FadeVolumeAsync(
            AudioSource source,
            float targetVolume,
            float duration,
            CancellationToken cancellationToken)
        {
            if (source == null || duration <= 0f)
                return;

            float startVolume = source.volume;
            float elapsed = 0f;
            while (elapsed < duration)
            {
                cancellationToken.ThrowIfCancellationRequested();
                elapsed += Time.unscaledDeltaTime;
                source.volume = Mathf.Lerp(startVolume, targetVolume, Mathf.Clamp01(elapsed / duration));
                await UniTask.Yield(PlayerLoopTiming.Update, cancellationToken);
            }
            source.volume = targetVolume;
        }

        private void UpdateAllVolumes()
        {
            UpdateMusicVolume();
            UpdateSoundVolumes();
        }

        private void UpdateMusicVolume()
        {
            if (_musicSource != null)
                _musicSource.volume = GetEffectiveMusicVolume();
        }

        /// <summary>总音量变化时按各声音自己的音量系数重算，保留逐声音的音量差异。</summary>
        private void UpdateSoundVolumes()
        {
            float volume = GetEffectiveSoundVolume();
            foreach (PlaybackRecord record in _activeSounds.Values)
                if (record.Source != null) record.Source.volume = volume * record.VolumeScale;
        }

        private float GetEffectiveMusicVolume() => _isMuted ? 0f : _masterVolume * _musicVolume;
        private float GetEffectiveSoundVolume() => _isMuted ? 0f : _masterVolume * _soundVolume;

        private void CancelCurrentMusicOperation()
        {
            CancellationTokenSource current = _musicOperationCts;
            _musicOperationCts = null;
            if (current == null) return;
            try { current.Cancel(); } catch { }
            // 所有权属于创建该 CTS 的异步操作；对应 finally 负责 Dispose，避免
            // 新操作在旧操作仍从 Token 退栈时提前释放其注册表。
        }

        private static void DestroyGameObject(GameObject gameObject)
        {
            if (gameObject == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(gameObject);
            else UnityEngine.Object.DestroyImmediate(gameObject);
        }

        /// <summary>音效 AudioSource 池：预热到声道上限，同时发声数由 <see cref="SoundVoiceScheduler"/> 封顶。</summary>
        internal sealed class AudioSourcePool
        {
            private readonly Queue<AudioSource> _pool = new Queue<AudioSource>();
            private readonly GameObject _poolRoot;

            public AudioSourcePool(int initialSize)
            {
                _poolRoot = new GameObject("AudioSourcePool");
                if (Application.isPlaying)
                    UnityEngine.Object.DontDestroyOnLoad(_poolRoot);
                for (int i = 0; i < initialSize; i++)
                    _pool.Enqueue(CreateAudioSource());
            }

            public AudioSource Get()
            {
                AudioSource source = _pool.Count > 0 ? _pool.Dequeue() : CreateAudioSource();
                source.gameObject.SetActive(true);
                return source;
            }

            /// <summary>归还并复位全部逐次参数，下一个声音从干净状态开始。</summary>
            public void Release(AudioSource source)
            {
                if (source == null) return;
                source.Stop();
                source.clip = null;
                source.loop = false;
                source.spatialBlend = 0f;
                source.volume = 1f;
                source.pitch = 1f;
                source.spread = 0f;
                source.transform.localPosition = Vector3.zero;
                source.gameObject.SetActive(false);
                _pool.Enqueue(source);
            }

            public void Clear()
            {
                _pool.Clear();
                DestroyGameObject(_poolRoot);
            }

            private AudioSource CreateAudioSource()
            {
                var go = new GameObject("PooledAudioSource");
                go.transform.SetParent(_poolRoot.transform, false);
                var source = go.AddComponent<AudioSource>();
                source.playOnAwake = false;
                source.dopplerLevel = 0f;
                go.SetActive(false);
                return source;
            }
        }
    }
}
