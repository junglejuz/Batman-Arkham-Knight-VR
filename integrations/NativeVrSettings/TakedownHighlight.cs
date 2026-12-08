using System;
using System.Collections.Generic;
using System.IO;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;
using Debug = BmSDK.Framework.Debug;

namespace AKVRNativeSettings;

internal static class TakedownHighlight
{
    private static readonly FName Alpha = new("Alpha");
    private readonly record struct HiddenAura(MaterialInstanceConstant Material, nint Parent, float Alpha);
    private static readonly List<HiddenAura> Hidden = new();
    private static string? _settingFile;
    private static long _nextSample;
    private static RBMCombatManager? _carManager;
    private static nint _requestedCarTarget;
    private static bool _applyingMenuChange;
    private static bool _reportedSuppression;
    internal static int Setting { get; private set; }

    internal static void Load(string directory)
    {
        _settingFile = Path.Combine(directory, "akvr_show_blue_takedown_highlight.enable");
        Setting = File.Exists(_settingFile) ? 1 : 0;
        Debug.Log($"AKVR blue takedown highlight: loaded setting={Setting} (0=hidden)");
    }

    // The native target setter issues Off for the old target and On for the new one.
    // Only intercept the visual request. The manager still owns target selection and cleanup.
    [Redirect(typeof(RBMCombatManager), nameof(RBMCombatManager.SetCurrBatmobileTakedownTargetHighlight))]
    private static void ShowCarTarget(RBMCombatManager self, bool bOn)
    {
        if (_settingFile != null && !_applyingMenuChange)
        {
            if (bOn && self.CurrBatmobileTakedownTarget is { IsValid: true } target)
            {
                _carManager = self;
                _requestedCarTarget = target.Ptr;
                if (Setting == 0)
                {
                    if (!_reportedSuppression)
                    {
                        _reportedSuppression = true;
                        Debug.Log("AKVR blue takedown highlight: suppressed native Batmobile target highlight");
                    }
                    return;
                }
            }
            else if (_carManager?.Ptr == self.Ptr)
            {
                _carManager = null;
                _requestedCarTarget = 0;
            }
        }
        self.SetCurrBatmobileTakedownTargetHighlight(bOn);
    }

    private static void ApplyCurrentCarHighlight(bool enabled)
    {
        if (_carManager is not { IsValid: true } manager ||
            manager.CurrBatmobileTakedownTarget is not { IsValid: true } current ||
            current.Ptr != _requestedCarTarget) return;
        _applyingMenuChange = true;
        try { manager.SetCurrBatmobileTakedownTargetHighlight(enabled); }
        finally { _applyingMenuChange = false; }
    }

    internal static void Unload()
    {
        if (_settingFile != null && Setting == 0) ApplyCurrentCarHighlight(true);
        _carManager = null;
        _requestedCarTarget = 0;
        _settingFile = null;
    }

    internal static void SetEnabled(bool enabled)
    {
        if (_settingFile == null || enabled == (Setting == 1)) return;
        try
        {
            if (enabled) File.WriteAllText(_settingFile, "1");
            else File.Delete(_settingFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.Log($"AKVR blue takedown highlight: unable to save setting ({error.Message})");
            return;
        }
        Setting = enabled ? 1 : 0;
        if (enabled) Restore();
        ApplyCurrentCarHighlight(enabled);
        _nextSample = 0;
    }

    internal static void Restore()
    {
        for (int i = Hidden.Count - 1; i >= 0; --i)
            Restore(Hidden[i]);
        Hidden.Clear();
    }

    private static void Restore(HiddenAura entry)
    {
        var material = entry.Material;
        if (material.IsValid && material.Parent?.Ptr == entry.Parent &&
            material.GetScalarParameterValue(Alpha, out float current) && current == 0f)
            material.SetScalarParameterValue(Alpha, entry.Alpha);
    }

    internal static void Update(RPawnPlayer player)
    {
        long now = Environment.TickCount64;
        if (Setting == 1 || now < _nextSample) return;
        _nextSample = now + 32;
        if (player.CombatManager is not { IsValid: true } manager)
        {
            Restore();
            return;
        }

        var carTarget = manager.CurrBatmobileTakedownTarget;
        var partner = (player.WorldInfo?.Game as RGameInfo)?.GetDualPlayPawn();
        bool partnerPresent = partner is { IsValid: true };
        if (!partnerPresent && carTarget is not { IsValid: true })
        {
            Restore();
            return;
        }
        nint car = manager.BatmobileTakedownHighlight?.Ptr ?? 0;
        nint own = partnerPresent ? player.DualPlayTargetAura?.Ptr ?? 0 : 0;
        nint buddy = partnerPresent ? partner!.DualPlayTargetAura?.Ptr ?? 0 : 0;
        for (int i = Hidden.Count - 1; i >= 0; --i)
        {
            var entry = Hidden[i];
            if (!entry.Material.IsValid || entry.Material.Parent?.Ptr != entry.Parent)
                Hidden.RemoveAt(i);
            else if (entry.Parent != car && entry.Parent != own && entry.Parent != buddy)
            {
                Restore(entry);
                Hidden.RemoveAt(i);
            }
        }
        Suppress(carTarget, car, own, buddy);
        if (!partnerPresent) return;
        var roster = manager.UniqueCombatantList;
        for (int i = 0; i < roster.Count; ++i)
            Suppress(roster[i].Pawn, 0, own, buddy);
    }

    private static void Suppress(RPawnVillain? enemy, nint car, nint own, nint buddy)
    {
        if (enemy is not { IsValid: true, bDeleteMe: false } ||
            enemy.MultiplayerAuraMIC is not { IsValid: true } material) return;
        nint parent = material.Parent?.Ptr ?? 0;
        if (parent == 0 || (parent != car && parent != own && parent != buddy) ||
            !material.GetScalarParameterValue(Alpha, out float current) || current == 0f) return;
        var entry = new HiddenAura(material, parent, current);
        for (int i = 0; i < Hidden.Count; ++i)
        {
            if (Hidden[i].Material.Ptr != material.Ptr) continue;
            Hidden[i] = entry;
            material.SetScalarParameterValue(Alpha, 0f);
            return;
        }
        Hidden.Add(entry);
        material.SetScalarParameterValue(Alpha, 0f);
    }
}
