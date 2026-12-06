using System;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Arkham Shadow style impact weight: PlayerCombatSlomo world-time dip plus enveloped controller haptics.
// Slow motion is only taken when nobody else (aerial vault, Batclaw, air tumble) owns WorldInfo.TimeDilation,
// and it is released without restoring if another system changes the dilation while it runs.
internal sealed class ImpactFeedback
{
    private const long HapticRefreshMs = 40;

    private WorldInfo? world;
    private ImpactKind slomoKind;
    private float slomoStrength;
    private float lastDilation = 1f;
    private long slomoStartedAt;

    private uint hapticMask;
    private float hapticAmplitude, hapticFreq, hapticSeconds, hapticFade;
    private long hapticStartedAt, nextHapticRefresh;
    private bool hapticActive;

    internal bool SlomoActive => world != null;

    internal void Start(WorldInfo? worldInfo, ImpactKind kind, float peakSpeed, bool allowSlomo,
        uint handMask, float amplitude, float freqHz, Action<uint, float, float, float> haptic, long now)
    {
        var tuning = CombatTuning.Current;

        // Haptic clip: one call for the full-strength part, then short refreshed pulses for the fade.
        var (seconds, fade) = CombatTuning.Haptic(tuning, kind);
        float speedGain = kind == ImpactKind.Counter ? 1f
            : Math.Clamp(0.85f + 0.15f * (peakSpeed / MathF.Max(0.1f, tuning.SlomoSpeedReference)), 0.85f, 1.15f);
        hapticMask = handMask;
        hapticAmplitude = Math.Clamp(amplitude * speedGain, 0f, 1f);
        hapticFreq = freqHz;
        hapticSeconds = MathF.Max(0.02f, seconds);
        hapticFade = Math.Clamp(fade, 0f, hapticSeconds);
        hapticStartedAt = now;
        float full = hapticSeconds - hapticFade;
        haptic(hapticMask, hapticAmplitude, MathF.Max(0.02f, full), hapticFreq);
        nextHapticRefresh = now + (long)(full * 1000f);
        hapticActive = hapticFade > 0.001f;

        if (!allowSlomo || kind == ImpactKind.Counter) return;
        float strength = CombatTuning.SlomoStrength(tuning, kind, peakSpeed);
        if (strength <= 0.001f || worldInfo is not { IsValid: true }) return;
        try
        {
            float current = worldInfo.TimeDilation;
            bool ownsAlready = world?.Ptr == worldInfo.Ptr && MathF.Abs(current - lastDilation) < 0.002f;
            if (!ownsAlready && MathF.Abs(current - 1f) > 0.02f) return; // someone else owns time dilation
            // A heavier impact replaces a lighter one still running; never weaken a KO dip with a regular hit.
            if (ownsAlready && slomoKind == ImpactKind.Knockout && kind != ImpactKind.Knockout) return;
            world = worldInfo;
            slomoKind = kind;
            slomoStrength = strength;
            slomoStartedAt = now;
            lastDilation = current;
        }
        catch (Exception)
        {
            world = null;
        }
    }

    internal void Tick(long now, Action<uint, float, float, float> haptic)
    {
        if (hapticActive && now >= nextHapticRefresh)
        {
            float elapsed = (now - hapticStartedAt) / 1000f;
            float envelope = CombatTuning.HapticEnvelope(elapsed, hapticSeconds, hapticFade);
            if (envelope <= 0.02f) hapticActive = false;
            else
            {
                haptic(hapticMask, hapticAmplitude * envelope, (HapticRefreshMs + 15) / 1000f, hapticFreq);
                nextHapticRefresh = now + HapticRefreshMs;
            }
        }

        if (world is not { } wi) return;
        try
        {
            if (!wi.IsValid) { world = null; return; }
            if (MathF.Abs(wi.TimeDilation - lastDilation) > 0.002f)
            {
                // Another system took over time dilation; leave it alone.
                world = null;
                return;
            }
            float seconds = (now - slomoStartedAt) / 1000f;
            float dilation = CombatTuning.SlomoDilation(slomoKind, seconds, slomoStrength);
            wi.TimeDilation = dilation;
            lastDilation = dilation;
            if (seconds >= CombatTuning.SlomoDuration(slomoKind))
            {
                wi.TimeDilation = 1f;
                world = null;
            }
        }
        catch (Exception)
        {
            world = null;
        }
    }

    internal void Cancel(bool restoreTime)
    {
        hapticActive = false;
        if (world is { } wi && restoreTime)
        {
            try
            {
                if (wi.IsValid && MathF.Abs(wi.TimeDilation - lastDilation) <= 0.002f) wi.TimeDilation = 1f;
            }
            catch (Exception) { }
        }
        world = null;
        lastDilation = 1f;
    }
}
