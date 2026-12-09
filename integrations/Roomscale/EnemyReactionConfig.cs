#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AKVRRoomscale;

// Every VR combat interaction whose enemy reaction can be tuned from akvr_enemy_reactions.json
// (edited with tools/EnemyReactionTuner). Order and names are the JSON keys.
internal enum ReactionGesture
{
    Straight,
    FlurryHit,
    FlurryFinisher,
    SwingLeft,
    SwingRight,
    Uppercut,
    HammerDown,
    DiagUpRight,
    DiagUpLeft,
    DiagDownRight,
    DiagDownLeft,
    ParryStagger,
    ParryKnockdown,
    CapeStun,
    BatclawHook,
    BatclawPull,
    BatclawLaunch,
    BatclawSlowMoSlam,
    VaultContact,
    AerialVaultPunch,
    DodgeLeft,
    DodgeRight,
    DodgeBack,
    VaultRunUp,
    GroundTakedownPose,
}

// One gesture's enemy reaction. Units: Unreal units (100 uu = 1 m), uu/s, degrees, milliseconds.
// One real-clip slot: which clip, mirrored or not, the part to play (Start..End seconds, End 0 = to the end),
// how far to turn/tilt the enemy (Turn yaw, Pitch, Roll in deg), and optional 3D position offset (OffsetX/Y/Z in cm/uu).
internal sealed record ClipChoice(
    string Clip,
    bool Mirror = false,
    float Start = 0f,
    float End = 0f,
    float Turn = 0f,
    float Pitch = 0f,
    float Roll = 0f,
    float OffsetX = 0f,
    float OffsetY = 0f,
    float OffsetZ = 0f,
    bool InPlace = false)
{
    internal static readonly ClipChoice None = new("");
    internal bool IsSet => Clip.Length > 0;
    internal bool HasTransform => Pitch != 0f || Roll != 0f || OffsetX != 0f || OffsetY != 0f || OffsetZ != 0f;
    internal bool IsSimple => Start == 0f && End == 0f && Turn == 0f && !HasTransform && !InPlace;
    internal string Spec => Clip + (Mirror ? ":M" : "");
    public override string ToString() => IsSimple ? Spec : $"{Spec} [{Start:0.##}-{(End > 0 ? End.ToString("0.##") : "end")}s turn {Turn:0}]";
}

internal sealed class ReactionProfile
{
    public string BatmanAnimation = "";
    public BatmanAnimationMask BatmanMask = BatmanAnimationMask.Legs;
    public bool AdaptiveEnabled;
    public ReactionVariant[] ReactionVariants = [];
    public string Reaction = "RDmgType_BeatDown";        // hit-reaction class played while the enemy survives
    public string KoReaction = "RDmgType_BeatDownEnd";   // class used when the hit knocks the enemy out
    public string TargetBone = "Auto";                   // Auto | Head | Chest
    public ClipChoice StartAnimation = ClipChoice.None;   // optional pose/clip played BEFORE the hit while the indicator is up
    public ClipChoice Animation = ClipChoice.None;        // real Arkham Knight clip played on the enemy (None = native)
    public ClipChoice EndAnimation = ClipChoice.None;     // optional follow-up clip played right AFTER Animation finishes
    public ClipChoice AnimationToLeft = ClipChoice.None;  // clip when the hit pushes toward Batman's left (None = Animation)
    public ClipChoice AnimationToRight = ClipChoice.None; // clip when the hit pushes toward Batman's right (None = Animation)
    internal string Gesture = "";                        // JSON key, for logs (not serialized)
    public float Damage = 4.5f;
    public float PushPower;                              // launch speed along the swing direction (uu/s)
    public float SideThrow;                              // launch speed to the right of the swing (- = left)
    public float LiftPower;                              // launch speed up (+) or slammed down (-)
    public float ImpulseHorizontal;                      // ragdoll impulse along the swing (heavy impact only)
    public float ImpulseVertical;                        // ragdoll impulse up (heavy impact only)
    public float LiftHeight;                             // extra float height of the body while airborne (uu)
    public float FloatMs;                                // how long the body floats / slow-mo lasts
    public float SlowMo = 1f;                            // world time scale while floating (1 = off)
    public float FlipPitch;                              // body tilt while airborne (deg)
    public float FlipRoll;                               // body roll while airborne (deg, 165 = upside-down)
    public float FlipMs = 240f;                          // time to reach the flip angle
    public float StunSeconds;                            // stun time (Cape Stun)
    public bool KeepStanding;                            // never launched and never knocked out
    public bool AllowKo = true;                          // may finish the enemy when health runs out
    public bool HeavyImpact;                             // heavy/critical hit flags + ragdoll impulse + knocks others over
    public bool DeferOthers;                             // other enemies hold their attacks briefly

    internal bool HasAirEffect => LiftHeight > 0.5f || FlipPitch != 0f || FlipRoll != 0f || SlowMo < 0.999f;

    internal ReactionProfile Clone() => (ReactionProfile)MemberwiseClone();
}

internal enum ReactionPhase { None, Opener, FollowUp, Finisher, Knockout }
internal enum ReactionSide { Any, Left, Center, Right }
internal enum ReactionZone { Any, Head, Chest }
internal enum BatmanAnimationMask { Legs, Arms, FullBody }
internal sealed record ReactionVariant(ReactionPhase Phase, ReactionSide Side, ReactionZone Zone, ClipChoice Choice);

internal static class EnemyReactionConfig
{
    internal const int SchemaVersion = 1;
    internal const string FileName = "akvr_enemy_reactions.json";
    private const long PollIntervalMs = 500;

    // Which way (from Batman's view) a directional gesture should throw the enemy: -1 left, +1 right, 0 none.
    // SwingLeft is the >> arrow (rightward hook) and SwingRight the << arrow.
    internal static int TravelSideFor(string gesture) => gesture switch
    {
        "SwingLeft" or "DiagUpRight" or "DiagDownRight" => 1,
        "SwingRight" or "DiagUpLeft" or "DiagDownLeft" => -1,
        _ => 0,
    };

    // Minimum sideways angle (deg) a sided knockback keeps, so a diagonal never reads as straight back.
    internal const float MinSideTravelDeg = 15f;

    // Returns the clip turn (deg, + = toward Batman's right) that keeps the tuner's chosen throw angle but puts it
    // on `side`. `lateral`/`back` are the clip's authored root travel relative to the player->enemy axis
    // (+lateral = Batman's right, +back = away from Batman). Unchanged when side is 0 or the clip barely travels.
    internal static float SidedTurn(float lateral, float back, float turnDeg, int side, float minDeg = MinSideTravelDeg)
    {
        if (side == 0 || lateral * lateral + back * back < 20f * 20f) return turnDeg;
        float authored = MathF.Atan2(lateral, back) * (180f / MathF.PI);
        float final = authored + turnDeg;
        if (MathF.Sign(final) == side && MathF.Abs(final) >= minDeg) return turnDeg;
        float wanted = side * MathF.Max(MathF.Abs(final), minDeg);
        return wanted - authored;
    }

    // Reaction classes the tuner offers and the game script can resolve (MotionCombat.ResolveDamageType).
    internal static readonly string[] KnownReactions =
    {
        "RDmgType_BeatDown", "RDmgType_BeatDownStart", "RDmgType_BeatDownEnd",
        "RDmgType_BeatDownCritical", "RDmgType_BeatDownCriticalStart", "RDmgType_BeatDownCriticalEnd",
        "RDmgType_Strike", "RDmgType_QuickStrike", "RDmgType_CriticalStrike", "RDmgType_HeavyStrike",
        "RDmgType_MultiStrike", "RDmgType_Counter", "RDmgType_CounterWeak", "RDmgType_CriticalCounter",
        "RDmgType_SuperStun", "RDmgType_SuperStunFinal", "RDmgType_ShockedStumble",
        "RDmgType_BlockBreaker", "RDmgType_BlockBreakerWeak", "RDmgType_GroupStun",
        "RDmgType_BigHit", "RDmgType_BigZapHit", "RDmgType_KnockBack", "RDmgType_Ragdoll",
        "RDmgType_AirStrike", "RDmgType_AirStrikeEnd", "RDmgType_AirStrikeEndHigh",
        "RDmgType_BatClaw", "RDmgType_BatclawPull", "RDmgType_BatClawSlam", "RDmgType_BatClawSlamSuper",
        "RDmgType_ChargeStrike", "RDmgType_SwingKick", "RDmgType_StrikeFloor",
    };

    private static readonly object Gate = new();
    private static ReactionProfile[] current = CreateDefaults();
    private static string? path;
    private static DateTime loadedStamp;
    private static long nextPoll;

    internal static string? LastMessage { get; private set; }
    internal static int Generation { get; private set; }

    internal static ReactionProfile Get(ReactionGesture gesture)
    {
        Poll(Environment.TickCount64);
        return current[(int)gesture];
    }

    internal static bool IsKnownReaction(string name) => Array.IndexOf(KnownReactions, name) >= 0;

    // "Clip_Name" or "Clip_Name:M" (played mirrored, i.e. toward the opposite side). Empty = none.
    internal static bool IsValidAnimationName(string name)
    {
        if (name.EndsWith(":M", StringComparison.Ordinal)) name = name[..^2];
        if (name.Length > 96) return false;
        foreach (char c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return false;
        return true;
    }

    // Splits "Clip:M" into the clip name and the mirror flag.
    internal static (string Clip, bool Mirrored) SplitAnimation(string spec) =>
        spec.EndsWith(":M", StringComparison.Ordinal) ? (spec[..^2], true) : (spec, false);

    // Picks the clip for a hit: side < 0 = pushed toward Batman's left, side > 0 = toward his right, 0 = straight.
    internal static ClipChoice AnimationFor(ReactionProfile p, int side)
    {
        var choice = side < 0 && p.AnimationToLeft.IsSet ? p.AnimationToLeft :
            side > 0 && p.AnimationToRight.IsSet ? p.AnimationToRight : p.Animation;
        return p.Gesture == "DiagUpLeft" && choice.Clip == "AKVR_Shadow_BsAi_030_Kdwn"
            ? choice with { Clip = "AKVR_Shadow_BsAi_030_Kdwn_CueLeft" } : choice;
    }

    internal static bool SupportsAdaptive(string gesture) => gesture is
        "Straight" or "FlurryHit" or "FlurryFinisher" or "SwingLeft" or "SwingRight" or
        "Uppercut" or "HammerDown" or "DiagUpLeft" or "DiagUpRight" or "DiagDownLeft" or "DiagDownRight";

    // Filter context and playback availability before drawing from the most specific group.
    internal static ClipChoice? SelectVariant(ReactionVariant[] variants, ReactionPhase phase, ReactionSide side,
        ReactionZone zone, string? previousClip, uint draw, Func<ClipChoice, bool> available)
    {
        var choices = new List<ClipChoice>();
        int best = -1;
        foreach (var variant in variants)
        {
            if (variant.Phase != phase || (variant.Side != ReactionSide.Any && variant.Side != side) ||
                (variant.Zone != ReactionZone.Any && variant.Zone != zone)) continue;
            int specificity = (variant.Side == ReactionSide.Any ? 0 : 1) + (variant.Zone == ReactionZone.Any ? 0 : 1);
            if (specificity < best || !available(variant.Choice)) continue;
            if (specificity > best) { best = specificity; choices.Clear(); }
            if (!choices.Exists(choice => choice.Clip == variant.Choice.Clip && choice.Mirror == variant.Choice.Mirror))
                choices.Add(variant.Choice);
        }
        if (choices.Count == 0) return null;
        if (choices.Exists(choice => choice.Clip != previousClip)) choices.RemoveAll(choice => choice.Clip == previousClip);
        return choices[(int)(draw % (uint)choices.Count)];
    }

    private static ReactionVariant[] ReadVariants(JsonElement value, string gesture, List<string> warnings)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            warnings.Add($"{gesture}.reactionVariants must be an array");
            return [];
        }
        var variants = new List<ReactionVariant>();
        int index = 0;
        foreach (var row in value.EnumerateArray())
        {
            if (index >= 24) { warnings.Add($"{gesture}.reactionVariants accepts up to 24 entries"); break; }
            string field = $"reactionVariants[{index++}]";
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("phase", out var phaseValue) || !ReadVariantEnum(phaseValue, out ReactionPhase phase) ||
                phase == ReactionPhase.None || !row.TryGetProperty("choice", out var choiceValue))
            {
                warnings.Add($"{gesture}.{field} requires a phase and clip choice");
                continue;
            }
            ReactionSide side = ReactionSide.Any;
            ReactionZone zone = ReactionZone.Any;
            if ((row.TryGetProperty("side", out var sideValue) && !ReadVariantEnum(sideValue, out side)) ||
                (row.TryGetProperty("zone", out var zoneValue) && !ReadVariantEnum(zoneValue, out zone)))
            {
                warnings.Add($"{gesture}.{field} has an unknown side or impact zone");
                continue;
            }
            var choice = ReadClip(choiceValue, ClipChoice.None, gesture, field + ".choice", warnings);
            if (choice.IsSet) variants.Add(new(phase, side, zone, choice));
        }
        return variants.ToArray();
    }

    private static bool ReadVariantEnum<T>(JsonElement value, out T result) where T : struct, Enum
    {
        result = default;
        if (value.ValueKind != JsonValueKind.String) return false;
        string? text = value.GetString();
        return Enum.TryParse(text, ignoreCase: true, out result) &&
            string.Equals(result.ToString(), text, StringComparison.OrdinalIgnoreCase);
    }

    private static ClipChoice ReadClip(JsonElement v, ClipChoice fallback, string gesture, string name, List<string> warnings)
    {
        if (v.ValueKind == JsonValueKind.String)
        {
            string value = v.GetString() ?? "";
            if (IsValidAnimationName(value) && value != ":M")
            {
                var (clip, mirror) = SplitAnimation(value);
                return clip.Length == 0 ? ClipChoice.None : new ClipChoice(clip, mirror);
            }
        }
        else if (v.ValueKind == JsonValueKind.Object)
        {
            string clip = "";
            bool mirror = false, inPlace = false, ok = true;
            float start = 0f, end = 0f, turn = 0f, pitch = 0f, roll = 0f, offsetX = 0f, offsetY = 0f, offsetZ = 0f;
            foreach (var f in v.EnumerateObject())
            {
                switch (f.Name.ToLowerInvariant())
                {
                    case "clip": clip = f.Value.ValueKind == JsonValueKind.String ? f.Value.GetString() ?? "" : "\u0001"; break;
                    case "mirror": mirror = ReadBool(f.Value, false, gesture, $"{name}.mirror", warnings); break;
                    case "inplace": inPlace = ReadBool(f.Value, false, gesture, $"{name}.inPlace", warnings); break;
                    case "start": start = ReadFloat(f.Value, 0f, 0f, 30f, gesture, $"{name}.start", warnings); break;
                    case "end": end = ReadFloat(f.Value, 0f, 0f, 30f, gesture, $"{name}.end", warnings); break;
                    case "turn": turn = ReadFloat(f.Value, 0f, -180f, 180f, gesture, $"{name}.turn", warnings); break;
                    case "pitch": pitch = ReadFloat(f.Value, 0f, -180f, 180f, gesture, $"{name}.pitch", warnings); break;
                    case "roll": roll = ReadFloat(f.Value, 0f, -180f, 180f, gesture, $"{name}.roll", warnings); break;
                    case "offsetx": offsetX = ReadFloat(f.Value, 0f, -200f, 200f, gesture, $"{name}.offsetX", warnings); break;
                    case "offsety": offsetY = ReadFloat(f.Value, 0f, -200f, 200f, gesture, $"{name}.offsetY", warnings); break;
                    case "offsetz": offsetZ = ReadFloat(f.Value, 0f, -150f, 200f, gesture, $"{name}.offsetZ", warnings); break;
                    default: warnings.Add($"{gesture}.{name}.{f.Name} is not a known clip setting"); break;
                }
            }
            if (clip.EndsWith(":M", StringComparison.Ordinal)) { clip = clip[..^2]; mirror = true; }
            if (!IsValidAnimationName(clip)) ok = false;
            if (end > 0f && end <= start)
            {
                warnings.Add($"{gesture}.{name}.end must be after start (or 0 = to the end)");
                end = 0f;
            }
            if (ok) return clip.Length == 0 ? ClipChoice.None : new ClipChoice(clip, mirror, start, end, turn, pitch, roll, offsetX, offsetY, offsetZ, inPlace);
        }
        warnings.Add($"{gesture}.{name} must be an animation name (letters, digits, _, optional :M), a clip object, or empty");
        return fallback;
    }

    private static void WriteClip(Utf8JsonWriter w, string name, ClipChoice c)
    {
        if (c.IsSimple) { w.WriteString(name, c.Spec); return; }
        w.WriteStartObject(name);
        w.WriteString("clip", c.Clip);
        w.WriteBoolean("mirror", c.Mirror);
        w.WriteNumber("start", c.Start);
        w.WriteNumber("end", c.End);
        w.WriteNumber("turn", c.Turn);
        if (c.Pitch != 0f) w.WriteNumber("pitch", c.Pitch);
        if (c.Roll != 0f) w.WriteNumber("roll", c.Roll);
        if (c.OffsetX != 0f) w.WriteNumber("offsetX", c.OffsetX);
        if (c.OffsetY != 0f) w.WriteNumber("offsetY", c.OffsetY);
        if (c.OffsetZ != 0f) w.WriteNumber("offsetZ", c.OffsetZ);
        if (c.InPlace) w.WriteBoolean("inPlace", true);
        w.WriteEndObject();
    }

    // Arkham Shadow-matched defaults (identical to the values MotionCombat used before the JSON existed).
    internal static ReactionProfile[] CreateDefaults()
    {
        var all = new ReactionProfile[Enum.GetValues<ReactionGesture>().Length];
        ReactionProfile Arrow(string reaction, float push, float lift, float impulseUp) => new()
        {
            Reaction = reaction, KoReaction = "RDmgType_BeatDownCriticalEnd", TargetBone = "Head",
            Damage = 9f, PushPower = push, LiftPower = lift, ImpulseHorizontal = 580f, ImpulseVertical = impulseUp,
            HeavyImpact = true, AllowKo = true,
        };
        all[(int)ReactionGesture.Straight] = new() { Reaction = "RDmgType_BeatDown", KoReaction = "RDmgType_BeatDownEnd", Damage = 4.5f };
        all[(int)ReactionGesture.FlurryHit] = new() { Reaction = "RDmgType_BeatDown", KoReaction = "RDmgType_BeatDownEnd", Damage = 2.5f };
        all[(int)ReactionGesture.FlurryFinisher] = Arrow("RDmgType_BatClawSlam", 340f, 110f, 180f);
        all[(int)ReactionGesture.FlurryFinisher].TargetBone = "Auto";
        all[(int)ReactionGesture.SwingLeft] = Arrow("RDmgType_BigHit", 340f, 110f, 180f);
        all[(int)ReactionGesture.SwingRight] = Arrow("RDmgType_BigHit", 340f, 110f, 180f);
        all[(int)ReactionGesture.Uppercut] = Arrow("RDmgType_AirStrike", 220f, 240f, 420f);
        all[(int)ReactionGesture.HammerDown] = Arrow("RDmgType_BatClawSlam", 340f, 110f, 180f);
        all[(int)ReactionGesture.DiagUpRight] = Arrow("RDmgType_AirStrike", 220f, 240f, 420f);
        all[(int)ReactionGesture.DiagUpLeft] = Arrow("RDmgType_AirStrike", 220f, 240f, 420f);
        all[(int)ReactionGesture.DiagDownRight] = Arrow("RDmgType_BigHit", 340f, 110f, 180f);
        all[(int)ReactionGesture.DiagDownLeft] = Arrow("RDmgType_BigHit", 340f, 110f, 180f);
        all[(int)ReactionGesture.ParryStagger] = new()
            { Reaction = "RDmgType_BeatDownStart", KoReaction = "RDmgType_Counter", Damage = 6f, AllowKo = false };
        all[(int)ReactionGesture.ParryKnockdown] = new()
            { Reaction = "RDmgType_Counter", KoReaction = "RDmgType_Counter", Damage = 6f, AllowKo = true };
        all[(int)ReactionGesture.CapeStun] = new()
            { Reaction = "RDmgType_BlockBreakerWeak", KoReaction = "RDmgType_BlockBreakerWeak", Damage = 0f, StunSeconds = 3.5f, KeepStanding = true, AllowKo = false };
        all[(int)ReactionGesture.BatclawHook] = new()
            { Reaction = "RDmgType_ShockedStumble", KoReaction = "RDmgType_ShockedStumble", Damage = 1f, KeepStanding = true, AllowKo = false };
        all[(int)ReactionGesture.BatclawPull] = new()
            { Reaction = "RDmgType_SuperStun", KoReaction = "RDmgType_SuperStun", Damage = 2f, PushPower = 440f, LiftPower = 55f, AllowKo = false, DeferOthers = true };
        all[(int)ReactionGesture.BatclawLaunch] = new()
        {
            Reaction = "RDmgType_AirStrike", KoReaction = "RDmgType_BeatDownCriticalEnd", TargetBone = "Head",
            Damage = 4.5f, PushPower = 15f, LiftPower = 165f, ImpulseHorizontal = 580f, ImpulseVertical = 420f,
            LiftHeight = 58f, FloatMs = 1500f, SlowMo = 0.25f, FlipPitch = 22f, FlipRoll = 165f, FlipMs = 240f,
            HeavyImpact = true, AllowKo = false, DeferOthers = true,
        };
        all[(int)ReactionGesture.BatclawSlowMoSlam] = new()
        {
            Reaction = "RDmgType_BatClawSlam", KoReaction = "RDmgType_BeatDownCriticalEnd", TargetBone = "Head",
            Damage = 18f, PushPower = 260f, LiftPower = -460f, ImpulseHorizontal = 580f, ImpulseVertical = 180f,
            HeavyImpact = true, AllowKo = true,
        };
        all[(int)ReactionGesture.VaultContact] = new()
            { Reaction = "RDmgType_ShockedStumble", Damage = 0f, KeepStanding = true, AllowKo = false };
        all[(int)ReactionGesture.AerialVaultPunch] = Arrow("RDmgType_BatClawSlam", 500f, 180f, 180f);
        all[(int)ReactionGesture.AerialVaultPunch].Damage = 12f;
        all[(int)ReactionGesture.AerialVaultPunch].TargetBone = "Chest";
        all[(int)ReactionGesture.GroundTakedownPose] = new()
            { BatmanAnimation = "CH_Btmn_010_GroundTakedownPose", BatmanMask = BatmanAnimationMask.Legs };
        foreach (var gesture in Enum.GetValues<ReactionGesture>())
        {
            all[(int)gesture] ??= new();
            all[(int)gesture].Gesture = gesture.ToString();
        }
        return all;
    }

    // Throttled mtime check of <game>\Binaries\Win64\akvr_enemy_reactions.json; keeps the last good config on errors.
    internal static void Poll(long nowMs)
    {
        if (nowMs < nextPoll) return;
        lock (Gate)
        {
            if (nowMs < nextPoll) return;
            nextPoll = nowMs + PollIntervalMs;
            try
            {
                path ??= DefaultPath();
                if (!File.Exists(path))
                {
                    if (loadedStamp != default)
                    {
                        current = CreateDefaults();
                        loadedStamp = default;
                        ++Generation;
                        LastMessage = $"{FileName} removed; using built-in defaults";
                    }
                    return;
                }
                DateTime stamp = File.GetLastWriteTimeUtc(path);
                if (stamp == loadedStamp) return;
                string text = File.ReadAllText(path);
                var parsed = Parse(text, out var warnings);
                current = parsed;
                loadedStamp = stamp;
                ++Generation;
                LastMessage = warnings.Count == 0
                    ? $"{FileName} loaded"
                    : $"{FileName} loaded with {warnings.Count} warning(s): {string.Join("; ", warnings)}";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                // Mid-write or malformed file: keep the previous profiles and retry on the next poll.
                LastMessage = $"{FileName} not applied ({error.GetType().Name}: {error.Message}); keeping previous values";
            }
        }
    }

    private static string DefaultPath()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        string directory = Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory;
        return Path.Combine(directory, FileName);
    }

    // Missing gestures/fields fall back to defaults; bad values are clamped or ignored and reported in warnings.
    internal static ReactionProfile[] Parse(string json, out List<string> warnings)
    {
        warnings = new List<string>();
        var result = CreateDefaults();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Root must be an object");
        if (root.TryGetProperty("schemaVersion", out var version) && version.ValueKind == JsonValueKind.Number &&
            version.GetInt32() > SchemaVersion)
            warnings.Add($"schemaVersion {version.GetInt32()} is newer than {SchemaVersion}");
        if (!root.TryGetProperty("gestures", out var gestures) || gestures.ValueKind != JsonValueKind.Object)
        {
            warnings.Add("missing \"gestures\" object");
            return result;
        }
        foreach (var entry in gestures.EnumerateObject())
        {
            if (entry.Name.Length == 0 || !char.IsLetter(entry.Name[0]) ||
                !Enum.TryParse<ReactionGesture>(entry.Name, ignoreCase: true, out var gesture) ||
                !Enum.IsDefined(gesture) || entry.Value.ValueKind != JsonValueKind.Object)
            {
                warnings.Add($"unknown gesture '{entry.Name}'");
                continue;
            }
            Overlay(result[(int)gesture], entry.Value, entry.Name, warnings);
        }
        return result;
    }

    private static void Overlay(ReactionProfile p, JsonElement obj, string gesture, List<string> warnings)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            string key = prop.Name.ToLowerInvariant();
            var v = prop.Value;
            switch (key)
            {
                case "reaction": p.Reaction = ReadReaction(v, p.Reaction, gesture, prop.Name, warnings); break;
                case "koreaction": p.KoReaction = ReadReaction(v, p.KoReaction, gesture, prop.Name, warnings); break;
                case "targetbone":
                    string bone = v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    if (bone.Equals("Head", StringComparison.OrdinalIgnoreCase)) p.TargetBone = "Head";
                    else if (bone.Equals("Chest", StringComparison.OrdinalIgnoreCase)) p.TargetBone = "Chest";
                    else if (bone.Equals("Auto", StringComparison.OrdinalIgnoreCase)) p.TargetBone = "Auto";
                    else warnings.Add($"{gesture}.targetBone '{bone}' must be Auto, Head or Chest");
                    break;
                case "damage": p.Damage = ReadFloat(v, p.Damage, 0f, 100f, gesture, prop.Name, warnings); break;
                case "pushpower": p.PushPower = ReadFloat(v, p.PushPower, -1500f, 1500f, gesture, prop.Name, warnings); break;
                case "sidethrow": p.SideThrow = ReadFloat(v, p.SideThrow, -1500f, 1500f, gesture, prop.Name, warnings); break;
                case "liftpower": p.LiftPower = ReadFloat(v, p.LiftPower, -1500f, 1500f, gesture, prop.Name, warnings); break;
                case "impulsehorizontal": p.ImpulseHorizontal = ReadFloat(v, p.ImpulseHorizontal, 0f, 3000f, gesture, prop.Name, warnings); break;
                case "impulsevertical": p.ImpulseVertical = ReadFloat(v, p.ImpulseVertical, -3000f, 3000f, gesture, prop.Name, warnings); break;
                case "liftheight": p.LiftHeight = ReadFloat(v, p.LiftHeight, 0f, 250f, gesture, prop.Name, warnings); break;
                case "floatms": p.FloatMs = ReadFloat(v, p.FloatMs, 0f, 5000f, gesture, prop.Name, warnings); break;
                case "slowmo": p.SlowMo = ReadFloat(v, p.SlowMo, 0.15f, 1f, gesture, prop.Name, warnings); break;
                case "flippitch": p.FlipPitch = ReadFloat(v, p.FlipPitch, -180f, 180f, gesture, prop.Name, warnings); break;
                case "fliproll": p.FlipRoll = ReadFloat(v, p.FlipRoll, -180f, 180f, gesture, prop.Name, warnings); break;
                case "flipms": p.FlipMs = ReadFloat(v, p.FlipMs, 30f, 3000f, gesture, prop.Name, warnings); break;
                case "stunseconds": p.StunSeconds = ReadFloat(v, p.StunSeconds, 0f, 10f, gesture, prop.Name, warnings); break;
                case "keepstanding": p.KeepStanding = ReadBool(v, p.KeepStanding, gesture, prop.Name, warnings); break;
                case "allowko": p.AllowKo = ReadBool(v, p.AllowKo, gesture, prop.Name, warnings); break;
                case "heavyimpact": p.HeavyImpact = ReadBool(v, p.HeavyImpact, gesture, prop.Name, warnings); break;
                case "deferothers": p.DeferOthers = ReadBool(v, p.DeferOthers, gesture, prop.Name, warnings); break;
                case "startanimation": p.StartAnimation = ReadClip(v, p.StartAnimation, gesture, prop.Name, warnings); break;
                case "animation": p.Animation = ReadClip(v, p.Animation, gesture, prop.Name, warnings); break;
                case "endanimation": p.EndAnimation = ReadClip(v, p.EndAnimation, gesture, prop.Name, warnings); break;
                case "animationtoleft": p.AnimationToLeft = ReadClip(v, p.AnimationToLeft, gesture, prop.Name, warnings); break;
                case "animationtoright": p.AnimationToRight = ReadClip(v, p.AnimationToRight, gesture, prop.Name, warnings); break;
                case "adaptiveenabled": p.AdaptiveEnabled = ReadBool(v, false, gesture, prop.Name, warnings); break;
                case "batmananimation":
                    if (v.ValueKind == JsonValueKind.String && IsValidAnimationName(v.GetString() ?? ""))
                        p.BatmanAnimation = v.GetString() ?? "";
                    else warnings.Add($"{gesture}.batmanAnimation must be a clip name");
                    break;
                case "batmanmask":
                    if (ReadVariantEnum(v,out BatmanAnimationMask mask)) p.BatmanMask = mask;
                    else warnings.Add($"{gesture}.batmanMask must be Legs, Arms or FullBody");
                    break;
                case "reactionvariants": p.ReactionVariants = ReadVariants(v, gesture, warnings); break;
                case "label": case "notes": break; // free text written by the tuner
                default: warnings.Add($"{gesture}.{prop.Name} is not a known setting"); break;
            }
        }
    }

    private static string ReadReaction(JsonElement v, string fallback, string gesture, string name, List<string> warnings)
    {
        string? value = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (value != null && IsKnownReaction(value)) return value;
        warnings.Add($"{gesture}.{name} '{value}' is not a supported reaction; kept {fallback}");
        return fallback;
    }

    private static float ReadFloat(JsonElement v, float fallback, float min, float max,
        string gesture, string name, List<string> warnings)
    {
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double d) || !double.IsFinite(d))
        {
            warnings.Add($"{gesture}.{name} must be a number");
            return fallback;
        }
        float f = (float)d;
        if (f < min || f > max)
        {
            warnings.Add($"{gesture}.{name} {f.ToString(CultureInfo.InvariantCulture)} clamped to [{min.ToString(CultureInfo.InvariantCulture)}, {max.ToString(CultureInfo.InvariantCulture)}]");
            f = Math.Clamp(f, min, max);
        }
        return f;
    }

    private static bool ReadBool(JsonElement v, bool fallback, string gesture, string name, List<string> warnings)
    {
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        warnings.Add($"{gesture}.{name} must be true or false");
        return fallback;
    }

    // Canonical writer; the tuner writes the same shape and key order.
    internal static string ToJson(ReactionProfile[] profiles)
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", SchemaVersion);
            w.WriteStartObject("gestures");
            foreach (var gesture in Enum.GetValues<ReactionGesture>())
            {
                var p = profiles[(int)gesture];
                w.WriteStartObject(gesture.ToString());
                w.WriteString("reaction", p.Reaction);
                w.WriteString("koReaction", p.KoReaction);
                w.WriteString("targetBone", p.TargetBone);
                WriteClip(w, "startAnimation", p.StartAnimation);
                WriteClip(w, "animation", p.Animation);
                WriteClip(w, "endAnimation", p.EndAnimation);
                WriteClip(w, "animationToLeft", p.AnimationToLeft);
                WriteClip(w, "animationToRight", p.AnimationToRight);
                if (p.AdaptiveEnabled) w.WriteBoolean("adaptiveEnabled", true);
                if (p.BatmanAnimation.Length > 0) w.WriteString("batmanAnimation",p.BatmanAnimation);
                if (p.BatmanMask != BatmanAnimationMask.Legs) w.WriteString("batmanMask",p.BatmanMask.ToString());
                if (p.ReactionVariants.Length > 0)
                {
                    w.WriteStartArray("reactionVariants");
                    foreach (var variant in p.ReactionVariants)
                    {
                        w.WriteStartObject();
                        w.WriteString("phase", variant.Phase.ToString());
                        if (variant.Side != ReactionSide.Any) w.WriteString("side", variant.Side.ToString());
                        if (variant.Zone != ReactionZone.Any) w.WriteString("zone", variant.Zone.ToString());
                        WriteClip(w, "choice", variant.Choice);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteNumber("damage", p.Damage);
                w.WriteNumber("pushPower", p.PushPower);
                w.WriteNumber("sideThrow", p.SideThrow);
                w.WriteNumber("liftPower", p.LiftPower);
                w.WriteNumber("impulseHorizontal", p.ImpulseHorizontal);
                w.WriteNumber("impulseVertical", p.ImpulseVertical);
                w.WriteNumber("liftHeight", p.LiftHeight);
                w.WriteNumber("floatMs", p.FloatMs);
                w.WriteNumber("slowMo", p.SlowMo);
                w.WriteNumber("flipPitch", p.FlipPitch);
                w.WriteNumber("flipRoll", p.FlipRoll);
                w.WriteNumber("flipMs", p.FlipMs);
                w.WriteNumber("stunSeconds", p.StunSeconds);
                w.WriteBoolean("keepStanding", p.KeepStanding);
                w.WriteBoolean("allowKo", p.AllowKo);
                w.WriteBoolean("heavyImpact", p.HeavyImpact);
                w.WriteBoolean("deferOthers", p.DeferOthers);
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    internal static bool SameValues(ReactionProfile a, ReactionProfile b) =>
        a.Reaction == b.Reaction && a.KoReaction == b.KoReaction && a.TargetBone == b.TargetBone &&
        a.StartAnimation == b.StartAnimation && a.Animation == b.Animation && a.EndAnimation == b.EndAnimation &&
        a.AnimationToLeft == b.AnimationToLeft && a.AnimationToRight == b.AnimationToRight &&
        a.AdaptiveEnabled == b.AdaptiveEnabled && a.ReactionVariants.AsSpan().SequenceEqual(b.ReactionVariants) &&
        a.BatmanAnimation == b.BatmanAnimation && a.BatmanMask == b.BatmanMask &&
        a.Damage == b.Damage && a.PushPower == b.PushPower && a.SideThrow == b.SideThrow &&
        a.LiftPower == b.LiftPower && a.ImpulseHorizontal == b.ImpulseHorizontal &&
        a.ImpulseVertical == b.ImpulseVertical && a.LiftHeight == b.LiftHeight && a.FloatMs == b.FloatMs &&
        a.SlowMo == b.SlowMo && a.FlipPitch == b.FlipPitch && a.FlipRoll == b.FlipRoll && a.FlipMs == b.FlipMs &&
        a.StunSeconds == b.StunSeconds && a.KeepStanding == b.KeepStanding && a.AllowKo == b.AllowKo &&
        a.HeavyImpact == b.HeavyImpact && a.DeferOthers == b.DeferOthers;
}
