using UnityEngine;
using UnityEngine.Audio;

namespace KFramework
{
public class SoundBuilder
{
    private readonly SoundService soundManager;
    private Vector3 position = Vector3.zero;
    private bool use3D;
    private float spatialOverride = -1f;
    private bool hasSpatialProfile;
    private SpatialAudioProfile2D spatialProfile;
    private Transform followTarget;

    public SoundBuilder(SoundService soundManager)
    {
        this.soundManager = soundManager;
    }

    public SoundBuilder With3DPosition(Vector3 position)
    {
        this.position = position;
        use3D = true;
        return this;
    }

    public SoundBuilder WithFollowTarget(Transform target)
    {
        followTarget = target;
        if (target != null)
        {
            position = target.position;
            use3D = true;
        }
        return this;
    }

    public SoundBuilder WithSpatialProfile(in SpatialAudioProfile2D profile)
    {
        spatialProfile = profile;
        hasSpatialProfile = true;
        return this;
    }

    public SoundBuilder WithSpatialBlend(float blend)
    {
        spatialOverride = blend;
        return this;
    }

    private AudioMixerGroup overrideGroup;

    public SoundBuilder OverrideMixerGroup(AudioMixerGroup group)
    {
        overrideGroup = group;
        return this;
    }

    private float overridePitch = -1;

    public SoundBuilder WithPitch(float pitch)
    {
        overridePitch = pitch;
        return this;
    }

    private float overrideVolume = -1;

    public SoundBuilder OverrideVolume(float volume)
    {
        overrideVolume = volume;
        return this;
    }

    private AudioClip overrideClip;

    public SoundBuilder OverrideClip(AudioClip clip)
    {
        overrideClip = clip;
        return this;
    }

    private bool bypassConcurrency;

    /// <summary>
    /// 跳过分类限流（冷却 / 并发上限 / 频繁音效上限）。
    /// 用于玩家关键操作音：并发满时不能被命中、受击等反馈音挤掉。
    /// 调用方自带的 <see cref="Throttle"/> 窗口仍生效。
    /// </summary>
    public SoundBuilder BypassConcurrency()
    {
        bypassConcurrency = true;
        return this;
    }

    private string throttleKey;
    private float throttleCooldown;

    /// <summary>
    /// 同名逻辑音效的最小间隔（秒）：窗口内同 key 只放行一次，被挡下的请求直接丢弃。
    /// 多条目随机变体（受击、打断）共用同一个 key，避免一次事件叠成爆音。
    /// </summary>
    public SoundBuilder Throttle(string key, float cooldown)
    {
        throttleKey = key;
        throttleCooldown = cooldown;
        return this;
    }

    /// <summary>
    /// 播放音效。category 提供 Mixer 路由 + 并发控制 + AudioSource 默认参数。
    /// 为 null 时使用 SoundService.DefaultSoundData 且不限流。
    /// </summary>
    public SoundEmitter Play(SoundCategory category = null)
    {
        if (overrideClip == null)
            return null;

        // Resolve AudioSource parameters: category.defaults → fallback to DefaultSoundData
        SoundData audioParams = category != null ? category.defaults : soundManager.DefaultSoundData;
        bool usePlanarSpatial = use3D && spatialOverride != 0f;
        SpatialAudioProfile2D resolvedProfile = hasSpatialProfile ? spatialProfile : audioParams.ToSpatialProfile();

        // 2D 空间单次音效若已超出最大可听半径，直接虚拟剔除，不占用池与节流窗口。
        if (usePlanarSpatial && !audioParams.loop)
        {
            Vector3 spawnPos = followTarget != null ? followTarget.position : position;
            var preSample = SpatialAudio2D.Evaluate(soundManager.ListenerPosition2D, spawnPos, resolvedProfile);
            if (!preSample.IsAudible)
                return null;
        }

        // 先过分类限流（纯检查），再消耗 throttle 窗口，避免被分类挡下的请求白占冷却。
        // 关键操作音（BypassConcurrency）跳过分类限流，throttle 窗口仍然生效。
        if (!bypassConcurrency && !soundManager.CanPlaySound(category))
            return null;

        if (!soundManager.TryPassThrottle(throttleKey, throttleCooldown))
            return null;

        var soundEmitter = soundManager.Get();
        if (soundEmitter == null) return null;

        soundEmitter.Initialize(audioParams);
        soundEmitter.Category = category;

        // Clip (must be provided via OverrideClip or the emitter has no clip)
        if (overrideClip != null)
            soundEmitter.audioSource.clip = overrideClip;

        // Mixer group: override > category > none
        var mixerGroup = overrideGroup ?? category?.mixerGroup;
        if (mixerGroup != null)
            soundEmitter.audioSource.outputAudioMixerGroup = mixerGroup;

        soundEmitter.transform.parent = soundManager.transform;

        // Volume & Spatialization: 统一 2D 感知空间化（桌面与 WebGL 一致）或纯 2D
        float baseVol = overrideVolume >= 0 ? overrideVolume : audioParams.volume;
        float effectiveBaseVol = soundManager.GetEffectiveVolume(category, baseVol);

        if (usePlanarSpatial)
        {
            soundEmitter.ConfigurePlanarSpatial(
                position,
                resolvedProfile,
                effectiveBaseVol,
                soundManager.ListenerPosition2D,
                soundManager.SFXVolume,
                followTarget);
        }
        else
        {
            soundEmitter.Configure2D(effectiveBaseVol, soundManager.SFXVolume);
        }

        // Random pitch from category config
        if (category != null && category.randomPitchRange > 0f)
            soundEmitter.WithRandomPitch(category.randomPitchRange);

        // Explicit pitch override (takes precedence over default + random)
        if (overridePitch >= 0f)
            soundEmitter.audioSource.pitch = overridePitch;

        // Frequent sound tracking
        if (category != null && category.frequentSound)
            soundEmitter.Node = soundManager.FrequentSoundEmitters.AddLast(soundEmitter);

        // Track concurrency
        soundManager.TrackSoundStart(category);

        soundEmitter.Play();
        return soundEmitter;
    }
}
}
