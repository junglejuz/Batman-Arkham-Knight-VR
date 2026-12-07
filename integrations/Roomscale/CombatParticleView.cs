using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BmSDK.Engine;
using BmSDK.Framework;
using Alignment = BmSDK.Engine.ParticleSpriteEmitter.EParticleScreenAlignment;

namespace AKVRRoomscale;

[Script]
public sealed class CombatParticleView : Script
{
    // These are the native HeadPSC attack templates and the melee impact templates.
    private static readonly string[] Templates =
    [
        "FFX_Combat.Particles.Icon.fx_AttackIndicator_p",
        "FFX_Combat.Particles.Icon.fx_AttackIndicatorNoEnd_p",
        "FFX_Combat.Particles.Icon.fx_AttackIndicator_Blade_p",
        "FFX_Combat.Particles.Icon.fx_AttackIndicator_Unblockable_p",
        "FFX_Combat.Particles.Icon.FX_Attack_ThrowCounter_P",
        "FFX_Combat.Particles.Hits.fx_FaceHit1_p",
        "FFX_Combat.Particles.Hits.fx_FaceHit2_p",
        "FFX_Combat.Particles.Hits.fx_FaceHit3_p",
        "FFX_Combat.Particles.Hits.fx_FaceHit4_p",
        "FFX_Combat.Particles.Hits.fx_FaceHit5_p",
        "FFX_Combat.Particles.Hits.fx_FaceHitBlocked_p",
        "FFX_Combat.Particles.Hits.fx_FaceHitKO_p",
        "FFX_Combat.Particles.Hits.fx_CounterWeak_p",
        "FFX_Combat.fx_CounterStrong_p",
        "FFX_Combat.fx_CounterBlock_p",
    ];

    [DllImport("dinput8Hooked.dll", EntryPoint = "akvr_fp_tracked_prompts", ExactSpelling = true)]
    private static extern int TrackedFirstPerson();

    private readonly ParticleSystem?[] _resolved = new ParticleSystem?[Templates.Length];
    private readonly List<(ParticleModuleRequired Module, Alignment Stock)> _patched = [];
    private long _nextResolve;
    private bool _unavailable;

    public override void OnTick()
    {
        if (_unavailable) return;
        try
        {
            if (TrackedFirstPerson() != 1)
            {
                if (_nextResolve != 0) Restore();
                return;
            }

            long now = Environment.TickCount64;
            if (now < _nextResolve) return;
            _nextResolve = now + 1000;
            for (int i = 0; i < Templates.Length; i++)
            {
                if (_resolved[i] is { IsValid: true }) continue;
                var template = Game.FindObject<ParticleSystem>(Templates[i]);
                if (template is not { IsValid: true }) continue;

                int previousCount = _patched.Count;
                UseTrackedView(template);
                _resolved[i] = template;
                if (_patched.Count > previousCount)
                    Debug.Log($"AKVR combat particle view: {Templates[i]} ({_patched.Count - previousCount} sprite modules).");
            }
        }
        catch (Exception ex)
        {
            Restore();
            _unavailable = true;
            Debug.Log($"AKVR combat particle view disabled: {ex.Message}");
        }
    }

    private void UseTrackedView(ParticleSystem template)
    {
        foreach (var emitter in template.Emitters)
        {
            if (emitter is not ParticleSpriteEmitter { IsValid: true } sprite) continue;
            foreach (var lod in sprite.LODLevels)
            {
                if (lod is not { IsValid: true, bEnabled: true } ||
                    lod.TypeDataModule is { IsValid: true } ||
                    lod.RequiredModule is not { IsValid: true } module ||
                    module.Outer != template)
                    continue;

                var stock = module.ScreenAlignment;
                if (stock is not (Alignment.PSA_Square or Alignment.PSA_Rectangle)) continue;

                _patched.Add((module, stock));
                // This native branch uses the rendered view's eye position.
                // Square and rectangle modes use the shared camera right/up rows.
                module.ScreenAlignment = Alignment.PSA_CameraPositionFacing;
            }
        }
    }

    public override void OnEnterMenu() => Restore();
    public override void OnEnterGame() => Restore();
    public override void OnUnload() => Restore();

    private void Restore()
    {
        foreach (var (module, stock) in _patched)
            if (module.IsValid && module.ScreenAlignment == Alignment.PSA_CameraPositionFacing)
                module.ScreenAlignment = stock;
        _patched.Clear();
        Array.Clear(_resolved);
        _nextResolve = 0;
    }
}
