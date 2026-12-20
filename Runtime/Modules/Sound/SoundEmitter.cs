using System;
using System.Collections;
using System.Collections.Generic;
using DG.Tweening;
using UnityEngine;
using Random = UnityEngine.Random;

namespace KFramework
{
[RequireComponent(typeof(AudioSource))]
public class SoundEmitter : MonoBehaviour, IPoolable
{
    public SoundData Data { get; private set; }
    public SoundCategory Category { get; set; }
    public LinkedListNode<SoundEmitter> Node { get; set; }

    /// <summary>
    /// 当此 Emitter 播放完毕或被 Stop 时，通知管理器回收
    /// </summary>
    public Action<SoundEmitter> OnFinished { get; set; }

    public AudioSource audioSource;
    private Coroutine playingCoroutine;
    private float _baseVolume = 1f;
    private bool _usePlanarSpatial;
    private SpatialAudioProfile2D _spatialProfile;
    private Transform _followTarget;
    private SpatialAudioSample2D _lastSpatialSample;
#if !UNITY_WEBGL || UNITY_EDITOR
    private AudioLowPassFilter _lowPassFilter;
#endif

    /// <summary>当前是否采用 2D 平面感知空间化（桌面与 WebGL 一致）。</summary>
    public bool IsPlanarSpatial => _usePlanarSpatial;

    /// <summary>最近一次 2D 空间采样结果（供调试面板观测）。</summary>
    public SpatialAudioSample2D LastSpatialSample => _lastSpatialSample;

    /// <summary>声源当前世界平面坐标。</summary>
    public Vector2 SpatialWorldPosition => _followTarget != null ? (Vector2)_followTarget.position : (Vector2)transform.position;

    private void Awake()
    {
        audioSource = gameObject.GetOrAdd<AudioSource>();
        audioSource.playOnAwake = false;
    }

    // ─── IPoolable ───

    public void OnGetFromPool()
    {
        stopped = false;
        playingCoroutine = null;
        _usePlanarSpatial = false;
        _followTarget = null;
        _baseVolume = 1f;
        _lastSpatialSample = default;
        if (audioSource != null)
            audioSource.playOnAwake = false;
    }

    public void OnReturnToPool()
    {
        if (playingCoroutine != null)
        {
            StopCoroutine(playingCoroutine);
            playingCoroutine = null;
        }
        audioSource.Stop();
        audioSource.playOnAwake = false;
        audioSource.clip = null;
        audioSource.panStereo = 0f;
        SetLowPassEnabled(false, 22000f);
        _usePlanarSpatial = false;
        _followTarget = null;
        _baseVolume = 1f;
        _lastSpatialSample = default;
        Category = null;
        Node = null;
        OnFinished = null;
        Data = null;
    }

    /// <summary>
    /// 用 SoundData 模板初始化 AudioSource 参数（不含 clip 和 mixerGroup）
    /// </summary>
    public void Initialize(SoundData data)
    {
        stopped = false;
        Data = data;

        audioSource.loop = data.loop;
        // 池化 SoundEmitter 由 SoundBuilder.Play 显式播放，必须关闭 playOnAwake 避免复用激活时对空 clip 自动播放触发引擎告警。
        audioSource.playOnAwake = false;

        audioSource.mute = data.mute;
        audioSource.bypassEffects = data.bypassEffects;
        audioSource.bypassListenerEffects = data.bypassListenerEffects;
        audioSource.bypassReverbZones = data.bypassReverbZones;

        audioSource.priority = data.priority;
        audioSource.volume = data.volume;
        audioSource.pitch = data.pitch;
        audioSource.panStereo = data.panStereo;
        audioSource.spatialBlend = data.spatialBlend;
        audioSource.reverbZoneMix = data.reverbZoneMix;
        audioSource.dopplerLevel = data.dopplerLevel;
        audioSource.spread = data.spread;

        audioSource.minDistance = data.minDistance;
        audioSource.maxDistance = data.maxDistance;

        audioSource.ignoreListenerVolume = data.ignoreListenerVolume;
        audioSource.ignoreListenerPause = data.ignoreListenerPause;

        audioSource.rolloffMode = data.rolloffMode;
    }

    public void Play()
    {
        if (playingCoroutine != null)
        {
            StopCoroutine(playingCoroutine);
            playingCoroutine = null;
        }

        if (audioSource == null || audioSource.clip == null)
        {
            stopped = true;
            OnFinished?.Invoke(this);
            return;
        }

        audioSource.Play();
        if (!audioSource.loop)
        {
            playingCoroutine = StartCoroutine(WaitForSoundToEnd());
        }
    }

    private IEnumerator WaitForSoundToEnd()
    {
        // 不依赖 AudioSource.isPlaying：池复用后它在部分音频后端会在首帧抖动为 false，
        // 导致音效刚出声就被判停。改为按 clip 时长（含 pitch 缩放）计时。
        float duration = 0.5f;
        if (audioSource.clip != null)
            duration = audioSource.clip.length / Mathf.Max(0.05f, Mathf.Abs(audioSource.pitch));

        float start = Time.unscaledTime;
        while (!stopped && Time.unscaledTime - start < duration)
            yield return null;

        Stop();
    }

    private bool stopped;

    public void Stop(float duration = 0.2f)
    {
        if (stopped) return;

        if (playingCoroutine != null)
        {
            StopCoroutine(playingCoroutine);
            playingCoroutine = null;
        }

        stopped = true;
        audioSource.DOFade(0, duration).OnComplete(() =>
        {
            audioSource.Stop();
            OnFinished?.Invoke(this);
        });
    }

    public void WithRandomPitch(float range)
    {
        if (range > 0f)
            audioSource.pitch += Random.Range(-range, range);
    }

    /// <summary>配置为纯 2D 播放（无距离衰减与低通）。</summary>
    public void Configure2D(float baseVolume, float busVolume)
    {
        _usePlanarSpatial = false;
        _followTarget = null;
        _baseVolume = Mathf.Max(0f, baseVolume);
        _lastSpatialSample = default;
        audioSource.spatialBlend = 0f;
        audioSource.volume = _baseVolume * Mathf.Clamp01(busVolume);
        SetLowPassEnabled(false, 22000f);
    }

    /// <summary>
    /// 配置为 2D 俯视角感知空间化播放：关闭引擎 3D 混合，改由统一 dB 衰减、近场居中声像与距离低通驱动。
    /// </summary>
    public void ConfigurePlanarSpatial(
        Vector3 position,
        in SpatialAudioProfile2D profile,
        float baseVolume,
        Vector2 listenerPos,
        float busVolume,
        Transform followTarget = null)
    {
        _usePlanarSpatial = true;
        _spatialProfile = profile;
        _baseVolume = Mathf.Max(0f, baseVolume);
        _followTarget = followTarget;
        transform.position = followTarget != null ? followTarget.position : position;
        audioSource.spatialBlend = 0f;
        ApplyPlanarSpatial(listenerPos, busVolume);
    }

    /// <summary>每帧随听者/声源移动刷新空间衰减、声像、低通与总线音量。</summary>
    public void UpdateSpatial(Vector2 listenerPos, float busVolume)
    {
        if (stopped || audioSource == null) return;

        if (_usePlanarSpatial)
        {
            if (_followTarget != null)
                transform.position = _followTarget.position;
            ApplyPlanarSpatial(listenerPos, busVolume);
        }
        else
        {
            audioSource.volume = _baseVolume * Mathf.Clamp01(busVolume);
        }
    }

    private void ApplyPlanarSpatial(Vector2 listenerPos, float busVolume)
    {
        var sample = SpatialAudio2D.Evaluate(listenerPos, SpatialWorldPosition, _spatialProfile);
        _lastSpatialSample = sample;
        audioSource.volume = _baseVolume * sample.Gain * Mathf.Clamp01(busVolume);
        audioSource.panStereo = sample.PanStereo;
        bool useLpf = _spatialProfile.UsesLowPass && sample.NormalizedDistance > 0.001f;
        SetLowPassEnabled(useLpf, sample.LowPassCutoffHz);
    }

    private void SetLowPassEnabled(bool enabled, float cutoffHz)
    {
#if !UNITY_WEBGL || UNITY_EDITOR
        if (!enabled)
        {
            if (_lowPassFilter != null)
                _lowPassFilter.enabled = false;
            return;
        }

        if (_lowPassFilter == null)
            _lowPassFilter = gameObject.GetOrAdd<AudioLowPassFilter>();

        _lowPassFilter.enabled = true;
        _lowPassFilter.cutoffFrequency = Mathf.Clamp(cutoffHz, 100f, 22000f);
#endif
    }
}
}
