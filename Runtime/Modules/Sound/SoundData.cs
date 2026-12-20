using System;
using UnityEngine;

namespace KFramework
{
/// <summary>
/// AudioSource 参数模板（纯数据，无身份）
/// 用于初始化 SoundEmitter 的 AudioSource 属性。
/// 不含 clip（调用时传入）、不含 mixerGroup（由 SoundCategory 提供）、不含并发策略。
/// </summary>
[Serializable]
public class SoundData
{
    public bool loop;
    public bool playOnAwake = false;

    [Header("AudioSource Settings")]
    public bool mute;
    public bool bypassEffects;
    public bool bypassListenerEffects;
    public bool bypassReverbZones;

    public int priority = 128;
    // 音量
    public float volume = 1f;
    // 音调
    public float pitch = 1f;
    // 左右声道平衡 
    public float panStereo;
    // 空间混响
    public float spatialBlend = 1f;
    // 混响区混合比例
    public float reverbZoneMix = 1f;
    // 多普勒效应强度
    public float dopplerLevel = 0.0f;
    public float spread;

    public float minDistance = 4f;
    public float maxDistance = 30f;

    [Header("2D Perceptual Spatialization")]
    [Tooltip("核心半径到最大半径的主衰减深度（dB），<=0 时使用默认 24 dB")]
    public float rolloffDb = 24f;
    [Tooltip("dB 衰减曲线指数（<1 偏对数：近处柔和退让、中远距保留长尾），<=0 时使用默认 0.68")]
    public float rolloffCurveExponent = 0.68f;
    [Tooltip("末端归零淡出起点（0.5~0.99），<=0 时使用默认 0.82")]
    public float fadeOutStartFraction = 0.82f;
    [Tooltip("水平偏移达到此距离时声像满偏，<=0 时使用默认 13")]
    public float panDistance = 13f;
    [Tooltip("近场居中融合半径，避免跨过声源中线左右耳跳变；<=0 时使用默认 2")]
    public float panDeadzone = 2f;
    [Tooltip("最大立体声声像偏移（0~1），<=0 时使用默认 0.6")]
    public float maxPan = 0.6f;
    [Tooltip("最远距离低通截止频率（Hz），<=0 时使用默认 3600 Hz")]
    public float farLowPassHz = 3600f;
    [Tooltip("勾选后关闭该分类的距离低通滤波")]
    public bool disableDistanceLowPass;

    public bool ignoreListenerVolume;
    public bool ignoreListenerPause;

    public AudioRolloffMode rolloffMode = AudioRolloffMode.Linear;

    /// <summary>
    /// 转换为 2D 感知空间声学配置；存量资产未序列化新字段（为 0）时自动回落业内默认参数。
    /// </summary>
    public SpatialAudioProfile2D ToSpatialProfile()
    {
        var fallback = SpatialAudioProfile2D.DefaultSfx;
        float minDist = minDistance >= 0f ? minDistance : fallback.minDistance;
        float maxDist = maxDistance > minDist + 0.1f ? maxDistance : Mathf.Max(minDist + 1f, fallback.maxDistance);
        return new SpatialAudioProfile2D
        {
            minDistance = minDist,
            maxDistance = maxDist,
            rolloffDb = rolloffDb > 0f ? rolloffDb : fallback.rolloffDb,
            curveExponent = rolloffCurveExponent > 0f ? rolloffCurveExponent : fallback.curveExponent,
            fadeOutStartFraction = fadeOutStartFraction > 0f ? fadeOutStartFraction : fallback.fadeOutStartFraction,
            panDistance = panDistance > 0f ? panDistance : fallback.panDistance,
            panDeadzone = panDeadzone > 0f ? panDeadzone : fallback.panDeadzone,
            maxPan = maxPan > 0f ? maxPan : fallback.maxPan,
            nearLowPassHz = fallback.nearLowPassHz,
            farLowPassHz = disableDistanceLowPass ? 0f : (farLowPassHz > 0f ? farLowPassHz : fallback.farLowPassHz),
            lowPassCurveExponent = fallback.lowPassCurveExponent,
        };
    }
}
}
