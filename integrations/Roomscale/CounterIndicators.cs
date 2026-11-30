using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

[Script]
public sealed unsafe class CounterIndicators : Script
{
    // Staged headset experiment. Environment is sampled once when the script loads.
    private readonly bool _enabled = MotionCombat.Enabled || Environment.GetEnvironmentVariable("AKVR_COUNTER_INDICATORS") == "1";
    private RPlayerController? _controller;
    private bool _fault, _hadCue;
    private delegate* unmanaged<float*, uint, void> _publish;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    public override void Main()
    {
        if (!_enabled) return;
        nint module = GetModuleHandleW("dinput8Hooked.dll");
        if (module == 0) module = GetModuleHandleW("dinput8.dll");
        if (module != 0)
            _publish = (delegate* unmanaged<float*, uint, void>)GetProcAddress(module, "akvr_publish_counter_cues");
        Debug.Log($"AKVR counter stereo cue bridge ready={_publish != null}");
    }

    public override void OnEnterMenu() { Clear(); _controller = null; }
    public override void OnEnterGame() { _hadCue = false; _fault = false; _controller = null; }
    public override void OnUnload() => Clear();

    private void Clear()
    {
        if (_publish != null && _hadCue) _publish(null, 0);
        _hadCue = false;
    }

    public override void OnTick()
    {
        if (_publish == null || _fault || !HeadsetGaze.TryReadView(out var eye, out _, out var forward))
        { Clear(); return; }
        if (_controller is not { IsValid: true })
        {
            try { _controller = Game.GetPlayerController(0); }
            catch (Exception) { return; }
        }
        try
        {
            if (_controller is not { IsValid: true, bCinematicMode: false, Pawn: RPawnPlayerBm player } ||
                _controller.IsPaused() || !player.IsValid || player.Health <= 0 ||
                player.Physics != Actor.EPhysics.PHYS_Walking ||
                player.CombatManager is not { IsValid: true } manager)
            { Clear(); return; }
            var combatants = manager.UniqueCombatantList;
            float* corners = stackalloc float[24];
            uint count = 0;
            for (int i = 0; i < combatants.Count && count < 2; ++i)
            {
                var enemy = combatants[i].Pawn;
                if (enemy is not { IsValid: true } || enemy.Health <= 0 || !Eligible(enemy, player)) continue;
                Vector3 aboveHead = enemy.Location + Vector3.UnitZ * (enemy.BaseEyeHeight + 24);
                if (CounterCueGeometry.TryPlace(eye, forward, aboveHead, out var center,
                    out var across, out var axis, out var size))
                {
                    WriteQuad(corners + count * 12, center, across, axis, size);
                    ++count;
                }
            }
            if (count == 0) Clear();
            else
            {
                _publish(corners, count);
                if (!_hadCue) Debug.Log("AKVR counter cue queued for stereo");
                _hadCue = true;
            }
        }
        catch (Exception error)
        {
            Clear();
            _fault = true;
            Debug.Log($"AKVR counter indicators suspended until next game entry: {error.Message}");
        }
    }

    internal static bool Eligible(RPawnVillain enemy, RPawnPlayerBm player)
    {
        var move = enemy.CombatMove;
        if (move is not { IsValid: true }) return false;
        if (move is RCombatMove_VillainSimultaneousAttack group)
        {
            if (group.Target != player || !group.bCounterPromptOn) return false;
            var villains = group.VillainList;
            for (int i = 0; i < villains.Count; ++i)
            {
                var entry = villains[i];
                if (entry.Pawn == enemy) return entry.bCanCounter && !entry.bCountered;
            }
            return false;
        }
        return move is RCombatMove_VillainAttack attack && attack.Target == player &&
            attack.bCanCounter && (attack.bCounterIconOn || attack.bCounterPromptOn);
    }

    private static void WriteQuad(float* vertices, Vector3 center, Vector3 across, Vector3 axis, float size)
    {
        for (int corner = 0; corner < 4; ++corner)
        {
            Vector3 point = center + across * ((corner & 1) == 0 ? -size : size) +
                axis * (corner < 2 ? size : -size);
            vertices[corner * 3] = point.X;
            vertices[corner * 3 + 1] = point.Y;
            vertices[corner * 3 + 2] = point.Z;
        }
    }
}
