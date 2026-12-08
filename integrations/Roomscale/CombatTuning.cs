using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace AKVRRoomscale;

// Live-tunable motion combat values. Defaults follow Arkham Shadow build 350961
// (PunchDetector, PlayerCombo timing, PlayerCombatSlomo, haptic clip lengths).
// Edit akvr_combat_tuning.json beside BatmanAK.exe while the game runs; it is re-read every 500 ms.
internal sealed class CombatTuningValues
{
    // Glide kick distances in Knight units (100 per metre), speed in units/second.
    public float KickApproachShort = 0, KickApproachAbove = 0;
    public float KickStandardShort = 75, KickStandardAbove = 50;
    public float KickSteepShort = 50, KickSteepAbove = 125;
    public float KickDropShort = 25, KickDropAbove = 150;
    public float KickApproachRight = 0, KickStandardRight = 0, KickSteepRight = 0, KickDropRight = 0;
    public float KickPrepareRange = 1500, KickImpactRange = 250, KickHomingSpeed = 1500;
    public float KickContactPhase = .5f, KickTimeline = 0;
    // Swing acceptance (PunchDetector: speed 1.0, travel 0.15, cooldown 0.50 s).
    public float FistGrip = 0.50f;
    public float PunchMinSpeed = 2.00f;       // m/s at completion. Real punches log 3-6 m/s; slow pushes 1-1.7 m/s
    public float PunchMinTravel = 0.15f;      // m, straight-line travel from the guard position
    public float SwingMinSpeed = 2.00f;       // m/s peak hand speed reached during the arrow swing
    public float SwingMinTravel = 0.15f;      // m along the arrow direction
    public float SwingAlongMinSpeed = 1.20f;  // m/s the hand must still carry along the arrow when the travel completes
    // Hit indicator location (combo prompts only). Distances in metres.
    public float IndicatorLocationTolerance = 0.40f; // full swings must pass this close to the indicator as seen from the eye (0 = ignore location)
    public float IndicatorPassRadius = 0.22f;        // a fist path through this radius of the indicator is a slide-through hit
    public float PassThroughMinTravel = 0.07f;       // m of travel in the prompt's direction a slide-through still needs
    public float HandCooldownSeconds = 0.50f; // per hand, after a committed strike
    public float BeatdownMinSpeed = 1.80f;    // beatdown punches: slightly lower, they come fast and short
    public float BeatdownMinTravel = 0.15f;
    public float SwingRunMinSpeed = 0.80f;    // m/s; swing travel resets whenever the hand drops below this

    // Combo rhythm (IsGoodPunch minimum time 0.31 s normal, 0.08 s beatdown).
    public float MinMoveSeconds = 0.31f;
    public float BeatdownMinMoveSeconds = 0.08f;
    public float BeatdownTotalHits = 8f;       // Cape-Stun Beatdown punches after opener (Shadow: 8 = 4 fill + 4..1)
    public float BeatdownCountdownStart = 4f;  // Remaining hits where filled ring reveals 4->3->2->1 countdown

    // Contact: the hit lands when the fist decelerates, not the frame the swing is recognised.
    public float ContactDecelRatio = 0.55f;   // contact once speed falls below this share of the stroke's peak
    public float ContactMaxDelaySeconds = 0.12f;

    // Enemy reactions: 1 = imported Shadow clips move the enemy with their root motion (Shadow behaviour),
    // 0 = keep clips flagged inPlace in akvr_enemy_reactions.json pinned where the hit landed.
    public float ImportedClipRootMotion = 1f;
    // Seconds of output smoothing on imported reaction poses (removes per-frame jitter). 0 = off.
    public float ReactionPoseSmoothing = 0.012f;
    // Blend-in duration (seconds) when entering an imported Shadow reaction clip.
    public float ReactionEntranceBlendSeconds = 0.09f;

    // Impact slow motion (PlayerCombatSlomo curves). Strength 1 follows the curve exactly; 0 disables.
    public float SlomoRegularStrength = 0.45f;
    public float SlomoCriticalStrength = 0.75f;
    public float SlomoKoStrength = 1.00f;
    public float SlomoSpeedReference = 2.20f; // m/s swing that gets strength x1.0; slower/faster scale 0.6..1.3

    // Haptic clips (regular 250 ms, critical 750 ms, KO 1.0 s with 0.35 s fade, counter 0.5 s).
    public float HapticRegularSeconds = 0.25f;
    public float HapticRegularFade = 0.05f;
    public float HapticCriticalSeconds = 0.75f;
    public float HapticCriticalFade = 0.30f;
    public float HapticKoSeconds = 1.00f;
    public float HapticKoFade = 0.35f;
    public float HapticCounterSeconds = 0.50f;
    public float HapticCounterFade = 0.20f;

    // Ground Takedown (Shadow build 350961 BsAI_GroundTakedown_04).
    public float GroundKnockdownStunSeconds = 4.80f;        // Usable stunned-on-floor window after eligible knockdowns
    public float GroundTakedownMinSpeed = 1.35f;            // Named Shadow ground-specific hand-speed literal (m/s)
    public float GroundTakedownMinTravel = 0.11f;           // Minimum punch travel (m) toward downed enemy
    public float GroundTakedownMultiMinMoveSeconds = 0.16f; // Minimum cadence between accepted ground follow-up hits
    public float GroundTakedownHammerMinSpeed = 1.35f;      // Downward hammer speed threshold per hand (m/s)
    public float GroundTakedownHammerMinTravel = 0.12f;     // Downward hammer travel threshold per hand (m)
    public float GroundTakedownHammerPairWindowMs = 380f;   // Tunable pairing tolerance between L & R hammer finishes
    public float GroundTakedownStepTimeoutMs = 2600f;       // Extended timeout per step before clean release
    public float GroundTakedownCrouchDropCm = 66f;          // Floor-level kneeling crouch framing right over enemy chest & face
}

internal enum ImpactKind { Regular, Critical, Knockout, Counter }

internal static class CombatTuning
{
    internal const string FileName = "akvr_combat_tuning.json";
    private static readonly object Gate = new();
    private static CombatTuningValues current = new();
    private static long nextPoll;
    private static DateTime loadedStamp;
    private static string? path;

    internal static CombatTuningValues Current => current;
    internal static string? LastMessage { get; private set; }
    internal static int Generation { get; private set; }

    internal static void Poll(long nowMs)
    {
        if (nowMs < nextPoll) return;
        lock (Gate)
        {
            nextPoll = nowMs + 500;
            try
            {
                path ??= ResolvePath();
                if (!File.Exists(path))
                {
                    if (loadedStamp != default)
                    {
                        loadedStamp = default;
                        current = new CombatTuningValues();
                        ++Generation;
                        LastMessage = $"{FileName} removed; using built-in defaults";
                    }
                    return;
                }
                DateTime stamp = File.GetLastWriteTimeUtc(path);
                if (stamp == loadedStamp) return;
                current = Parse(File.ReadAllText(path), out var warnings);
                loadedStamp = stamp;
                ++Generation;
                LastMessage = warnings.Count == 0
                    ? $"{FileName} loaded"
                    : $"{FileName} loaded with {warnings.Count} warning(s): {string.Join("; ", warnings)}";
            }
            catch (Exception error)
            {
                LastMessage = $"{FileName} not applied ({error.GetType().Name}: {error.Message}); keeping previous values";
            }
        }
    }

    private static string ResolvePath()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        string directory = Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory;
        return Path.Combine(directory, FileName);
    }

    internal static CombatTuningValues Parse(string json, out List<string> warnings)
    {
        warnings = new List<string>();
        var values = new CombatTuningValues();
        var fields = new Dictionary<string, FieldInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in typeof(CombatTuningValues).GetFields(BindingFlags.Public | BindingFlags.Instance))
            fields[field.Name] = field;
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            warnings.Add("root is not an object");
            return values;
        }
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (property.Name.StartsWith('_')) continue; // comments
            if (!fields.TryGetValue(property.Name, out var field))
            {
                warnings.Add($"unknown key {property.Name}");
                continue;
            }
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetSingle(out float number) ||
                !float.IsFinite(number) || (number < 0f && field.Name is not ("KickApproachRight" or "KickStandardRight" or "KickSteepRight" or "KickDropRight")))
            {
                warnings.Add($"{property.Name} must be a non-negative number");
                continue;
            }
            field.SetValue(values, number);
        }
        return values;
    }

    internal static string ToJson(CombatTuningValues values)
    {
        var map = new SortedDictionary<string, float>(StringComparer.Ordinal);
        foreach (var field in typeof(CombatTuningValues).GetFields(BindingFlags.Public | BindingFlags.Instance))
            map[field.Name] = (float)field.GetValue(values)!;
        return JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true });
    }

    // PlayerCombatSlomo curves: (seconds since impact, time scale).
    private static readonly (float T, float V)[] RegularCurve = { (0f, 1f), (0.10f, 1f), (0.20f, 0.30f), (0.50f, 1f) };
    private static readonly (float T, float V)[] KoCurve = { (0f, 1f), (0.25f, 1f), (0.50f, 0.20f), (1.20f, 1f) };

    internal static float SlomoDuration(ImpactKind kind) => kind == ImpactKind.Knockout ? 1.20f : 0.50f;

    // World time dilation at `seconds` after impact. Returns 1 when finished.
    internal static float SlomoDilation(ImpactKind kind, float seconds, float strength)
    {
        if (strength <= 0f || !float.IsFinite(seconds) || seconds < 0f) return 1f;
        var curve = kind == ImpactKind.Knockout ? KoCurve : RegularCurve;
        if (seconds >= curve[^1].T) return 1f;
        float raw = 1f;
        for (int i = 1; i < curve.Length; ++i)
        {
            if (seconds > curve[i].T) continue;
            var (t0, v0) = curve[i - 1];
            var (t1, v1) = curve[i];
            float u = t1 > t0 ? (seconds - t0) / (t1 - t0) : 1f;
            u = u * u * (3f - 2f * u);
            raw = v0 + (v1 - v0) * u;
            break;
        }
        return Math.Clamp(1f - Math.Min(strength, 1f) * (1f - raw), 0.05f, 1f);
    }

    internal static float SlomoStrength(CombatTuningValues t, ImpactKind kind, float peakSpeed)
    {
        float baseStrength = kind switch
        {
            ImpactKind.Knockout => t.SlomoKoStrength,
            ImpactKind.Critical => t.SlomoCriticalStrength,
            ImpactKind.Regular => t.SlomoRegularStrength,
            _ => 0f,
        };
        float reference = MathF.Max(0.1f, t.SlomoSpeedReference);
        float speedScale = float.IsFinite(peakSpeed) && peakSpeed > 0f ? Math.Clamp(peakSpeed / reference, 0.6f, 1.3f) : 1f;
        return Math.Clamp(baseStrength * speedScale, 0f, 1f);
    }

    internal static (float Seconds, float Fade) Haptic(CombatTuningValues t, ImpactKind kind) => kind switch
    {
        ImpactKind.Knockout => (t.HapticKoSeconds, t.HapticKoFade),
        ImpactKind.Critical => (t.HapticCriticalSeconds, t.HapticCriticalFade),
        ImpactKind.Counter => (t.HapticCounterSeconds, t.HapticCounterFade),
        _ => (t.HapticRegularSeconds, t.HapticRegularFade),
    };

    // Amplitude multiplier of a haptic clip `elapsed` seconds in: full, then linear fade over the last `fade` seconds.
    internal static float HapticEnvelope(float elapsed, float seconds, float fade)
    {
        if (elapsed < 0f || elapsed >= seconds) return 0f;
        float fadeStart = seconds - Math.Clamp(fade, 0f, seconds);
        return elapsed <= fadeStart ? 1f : 1f - (elapsed - fadeStart) / MathF.Max(0.001f, seconds - fadeStart);
    }
}
