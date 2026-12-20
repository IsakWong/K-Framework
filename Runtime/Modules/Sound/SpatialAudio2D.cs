using System;
using UnityEngine;

namespace KFramework
{
    /// <summary>
    /// 2D 俯视角空间声学配置（纯数据，支持序列化与 WebGL 一致计算）。
    /// 使用感知分贝（dB）衰减、对数频率距离低通与近场防跳变声像模型。
    /// </summary>
    [Serializable]
    public struct SpatialAudioProfile2D
    {
        [Tooltip("满音量核心半径（格）：小于此距离不做距离衰减")]
        [Min(0f)] public float minDistance;

        [Tooltip("最大可听半径（格）：超过此距离渐隐至静音并可虚拟化休眠")]
        [Min(0.1f)] public float maxDistance;

        [Tooltip("核心到外缘的主衰减深度（dB），建议 22~32")]
        [Range(6f, 60f)] public float rolloffDb;

        [Tooltip("dB 衰减曲线指数（<1 偏对数：近处柔和退让、中远距保留长尾；=1 为分贝线性）")]
        [Range(0.25f, 2f)] public float curveExponent;

        [Tooltip("末端归零淡出起点（归一化距离 0~1），消除外缘硬切爆音")]
        [Range(0.5f, 0.99f)] public float fadeOutStartFraction;

        [Tooltip("水平偏移达到此距离（格）时声像达到 maxPan")]
        [Min(0.5f)] public float panDistance;

        [Tooltip("近场声像融合半径（格）：贴近声源时平滑回归居中，避免跨过中线左右耳跳变")]
        [Min(0f)] public float panDeadzone;

        [Tooltip("最大立体声声像偏移（0=纯居中，0.55~0.65 适合 2D 俯视角耳机听感）")]
        [Range(0f, 1f)] public float maxPan;

        [Tooltip("近距离低通截止频率（Hz），22000 约等于全频通透")]
        [Range(1000f, 22000f)] public float nearLowPassHz;

        [Tooltip("最远距离低通截止频率（Hz），<=0 或 >=近距离时关闭距离低通")]
        [Range(0f, 22000f)] public float farLowPassHz;

        [Tooltip("距离低通在对数频率空间的滚降指数")]
        [Range(0.25f, 2f)] public float lowPassCurveExponent;

        /// <summary>战斗/交互 3D SFX 通用预设。</summary>
        public static SpatialAudioProfile2D DefaultSfx => new()
        {
            minDistance = 4f,
            maxDistance = 26f,
            rolloffDb = 24f,
            curveExponent = 0.68f,
            fadeOutStartFraction = 0.82f,
            panDistance = 13f,
            panDeadzone = 2f,
            maxPan = 0.6f,
            nearLowPassHz = 22000f,
            farLowPassHz = 3600f,
            lowPassCurveExponent = 0.75f,
        };

        /// <summary>持续局部环境声源（如喷泉、篝火）通用预设。</summary>
        public static SpatialAudioProfile2D DefaultAmbientSpot => new()
        {
            minDistance = 2f,
            maxDistance = 18f,
            rolloffDb = 28f,
            curveExponent = 0.65f,
            fadeOutStartFraction = 0.80f,
            panDistance = 11f,
            panDeadzone = 2.2f,
            maxPan = 0.58f,
            nearLowPassHz = 22000f,
            farLowPassHz = 1800f,
            lowPassCurveExponent = 0.72f,
        };

        public bool UsesLowPass => farLowPassHz > 20f && nearLowPassHz > farLowPassHz + 10f;
    }

    /// <summary>
    /// 单次 2D 空间声学采样结果。
    /// </summary>
    public readonly struct SpatialAudioSample2D
    {
        public readonly float Distance;
        public readonly float NormalizedDistance;
        public readonly float Gain;
        public readonly float AttenuationDb;
        public readonly float PanStereo;
        public readonly float LowPassCutoffHz;
        public readonly bool IsAudible;

        public SpatialAudioSample2D(
            float distance,
            float normalizedDistance,
            float gain,
            float attenuationDb,
            float panStereo,
            float lowPassCutoffHz,
            bool isAudible)
        {
            Distance = distance;
            NormalizedDistance = normalizedDistance;
            Gain = gain;
            AttenuationDb = attenuationDb;
            PanStereo = panStereo;
            LowPassCutoffHz = lowPassCutoffHz;
            IsAudible = isAudible;
        }
    }

    /// <summary>
    /// 2D 俯视角感知空间声学纯算法模块：
    /// 负责分贝衰减曲线、对数频率低通、近场防跳变声像、听者融合与多源等能量限幅。
    /// 无 Unity 场景依赖，桌面与 WebGL 表现一致，可直接做纯 C# 单元测试。
    /// </summary>
    public static class SpatialAudio2D
    {
        /// <summary>低于此线性增益（约 -54 dB）视为不可听，可进入声音虚拟化休眠。</summary>
        public const float VirtualizeGainThreshold = 0.002f;

        /// <summary>低于此线性值视为静音 -80 dB。</summary>
        public const float SilenceDb = -80f;

        public static float DbToLinear(float db)
        {
            if (db <= SilenceDb) return 0f;
            return Mathf.Pow(10f, db / 20f);
        }

        public static float LinearToDb(float linear)
        {
            if (linear <= 0.0001f) return SilenceDb;
            return 20f * Mathf.Log10(linear);
        }

        /// <summary>
        /// 计算 2D 俯视角听者位置：按权重在角色与相机中心之间插值。
        /// 权重 0 = 纯角色；0.2~0.3 = 角色为主并兼顾视野瞄准偏移。
        /// </summary>
        public static Vector2 ComputeListenerPosition(Vector2 playerPos, Vector2 cameraPos, float cameraWeight)
        {
            float w = Mathf.Clamp01(cameraWeight);
            return Vector2.LerpUnclamped(playerPos, cameraPos, w);
        }

        /// <summary>
        /// 采样声源相对听者的感知增益、立体声声像与距离低通截止频率。
        /// </summary>
        public static SpatialAudioSample2D Evaluate(Vector2 listenerPos, Vector2 sourcePos, in SpatialAudioProfile2D profile)
        {
            Vector2 delta = sourcePos - listenerPos;
            float distance = delta.magnitude;

            float minDist = Mathf.Max(0f, profile.minDistance);
            float maxDist = Mathf.Max(minDist + 0.01f, profile.maxDistance);
            float nearHz = Mathf.Clamp(profile.nearLowPassHz > 0f ? profile.nearLowPassHz : 22000f, 100f, 22000f);

            if (distance >= maxDist)
            {
                float farHzOut = profile.UsesLowPass ? Mathf.Clamp(profile.farLowPassHz, 100f, nearHz) : nearHz;
                return new SpatialAudioSample2D(distance, 1f, 0f, SilenceDb, 0f, farHzOut, false);
            }

            float normalized = distance <= minDist
                ? 0f
                : Mathf.Clamp01((distance - minDist) / (maxDist - minDist));

            float gain;
            float attenDb;
            if (normalized <= 0f)
            {
                gain = 1f;
                attenDb = 0f;
            }
            else
            {
                float exp = Mathf.Clamp(profile.curveExponent > 0f ? profile.curveExponent : 0.68f, 0.25f, 2f);
                float rolloffDb = Mathf.Clamp(profile.rolloffDb > 0f ? profile.rolloffDb : 24f, 6f, 60f);
                float shaped = Mathf.Pow(normalized, exp);
                attenDb = -rolloffDb * shaped;
                gain = DbToLinear(attenDb);

                // 外缘末段做平滑归零窗，确保到达 maxDistance 时增益严格连续归零。
                float fadeStart = Mathf.Clamp(profile.fadeOutStartFraction > 0f ? profile.fadeOutStartFraction : 0.80f, 0.5f, 0.99f);
                if (normalized > fadeStart)
                {
                    float tailT = Mathf.InverseLerp(fadeStart, 1f, normalized);
                    float tailWindow = Mathf.SmoothStep(1f, 0f, tailT);
                    gain *= tailWindow;
                    attenDb = LinearToDb(gain);
                }
            }

            // 近场融合立体声声像：贴近声源时平滑回归居中，中远距离按水平偏移自然偏置。
            float maxPan = Mathf.Clamp01(profile.maxPan);
            float pan = 0f;
            if (maxPan > 0f && distance > 0.0001f)
            {
                float panDist = Mathf.Max(0.5f, profile.panDistance > 0f ? profile.panDistance : maxDist * 0.65f);
                float rawPan = Mathf.Clamp(delta.x / panDist, -1f, 1f);
                float deadzone = Mathf.Max(0f, profile.panDeadzone);
                float nearBlend = deadzone > 0.001f
                    ? Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(distance / deadzone))
                    : 1f;
                pan = rawPan * nearBlend * maxPan;
            }

            // 对数频率空间插值距离低通：更符合人耳八度音高感知。
            float cutoffHz = nearHz;
            if (profile.UsesLowPass && normalized > 0f)
            {
                float farHz = Mathf.Clamp(profile.farLowPassHz, 100f, nearHz);
                float lpfExp = Mathf.Clamp(profile.lowPassCurveExponent > 0f ? profile.lowPassCurveExponent : 0.75f, 0.25f, 2f);
                float lpfT = Mathf.Pow(normalized, lpfExp);
                cutoffHz = nearHz * Mathf.Pow(farHz / nearHz, lpfT);
            }

            bool audible = gain > VirtualizeGainThreshold;
            if (!audible)
                gain = 0f;

            return new SpatialAudioSample2D(distance, normalized, gain, attenDb, pan, cutoffHz, audible);
        }

        /// <summary>
        /// 多声源 RMS 等能量限幅系数：当多个环境声重叠超过预算时整体柔和压低，单源时不放大。
        /// </summary>
        public static float ComputeEnergyScale(float sumSquaredGains, float maxTotalEnergy)
        {
            if (maxTotalEnergy <= 0f || sumSquaredGains <= 0f)
                return 1f;

            float rmsEnergy = Mathf.Sqrt(sumSquaredGains);
            return rmsEnergy > maxTotalEnergy ? maxTotalEnergy / rmsEnergy : 1f;
        }

        /// <summary>
        /// 非对称指数平滑（趋近目标值且帧率无关）：用于消除快速移动时的拉链噪音与淡出硬切。
        /// </summary>
        public static float SmoothGain(float current, float target, float dt, float fadeInSeconds, float fadeOutSeconds)
        {
            if (dt <= 0f) return current;
            float tau = target >= current ? fadeInSeconds : fadeOutSeconds;
            if (tau <= 0.0001f) return target;

            // 使用 3 * tau 约等于 95% 收敛时间，手感更符合「淡入/淡出时长」直觉。
            float alpha = 1f - Mathf.Exp(-3f * dt / tau);
            float next = Mathf.Lerp(current, target, alpha);
            if (Mathf.Abs(next - target) < 0.0005f)
                return target;
            return next;
        }

        /// <summary>
        /// 计算林带树冠密度因子（0~1）：统计听者周围半径内树的柔和加权和，避免单棵树边界突变。
        /// </summary>
        public static float ComputeCanopyDensity(Vector2 listenerPos, System.Collections.Generic.IReadOnlyList<Vector2> treePositions, float radius, float saturationCount)
        {
            if (treePositions == null || treePositions.Count == 0 || radius <= 0.01f || saturationCount <= 0.01f)
                return 0f;

            float radiusSq = radius * radius;
            float weightedCount = 0f;
            for (int i = 0; i < treePositions.Count; i++)
            {
                float distSq = (treePositions[i] - listenerPos).sqrMagnitude;
                if (distSq >= radiusSq) continue;
                float dist = Mathf.Sqrt(distSq);
                float t = 1f - dist / radius;
                weightedCount += t * t;
            }

            return Mathf.Clamp01(weightedCount / saturationCount);
        }
    }
}
