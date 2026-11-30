using System;
using System.IO;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

[Script]
public sealed class MotionCombat : Script
{
    internal static readonly bool Enabled = ReadEnabled();
    private readonly CombatHandMotion[] hands = new CombatHandMotion[2];
    private nint owner;
    private bool fault, announced;
    private string? lastCombatStatus;

    private static bool ReadEnabled()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        string directory = Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory;
        return File.Exists(Path.Combine(directory, "akvr_motion_combat.enabled"));
    }

    public override void OnEnterMenu() => Reset();
    public override void OnEnterGame()
    {
        fault = false; Reset();
    }
    private void Reset() { owner = 0; Array.Clear(hands); }
    private long nextStatus;

    private void Report(string status)
    {
        long now = Environment.TickCount64;
        if (status == lastCombatStatus || now < nextStatus) return;
        lastCombatStatus = status;
        nextStatus = now + 1000;
        Debug.Log($"AKVR motion combat: {status}");
    }

    public override void OnTick()
    {
        if (!announced)
        {
            announced = true;
            Debug.Log($"AKVR motion combat script loaded, enabled={Enabled}");
        }
        if (!Enabled || fault) return;
        try
        {
            if (Game.GetPlayerController(0) is not RPlayerControllerCombat pc || !pc.IsValid ||
                pc.bCinematicMode || pc.IsPaused() || pc.Pawn is not RPawnPlayerBm player || !player.IsValid ||
                player.Health <= 0 || player.Physics != Actor.EPhysics.PHYS_Walking)
            { Report("waiting for on-foot Batman"); Reset(); return; }
            if (player.CombatManager is not { IsValid: true } manager)
            { Report("waiting for combat manager"); Reset(); return; }
            // The controller's combat flag can lag an encounter with enemies already in range.
            if (!pc.IsInCombat() && !manager.IsOtherCombatantInCombatRange(player))
            { Report("waiting for a nearby combatant"); Reset(); return; }
            if (!HeadsetGaze.TryReadView(out var eye, out _))
            { Report("waiting for headset pose"); Reset(); return; }
            if (owner != player.Ptr) { Reset(); owner = player.Ptr; }
            long now = Environment.TickCount64;
            bool acted = false;
            int trackedHands = 0;
            for (uint side = 0; side < 2; ++side)
            {
                if (!BatarangHandThrow.TryReadCombatHand(side, player, out var hand, out var grip,
                    out var index, out var generation)) { hands[side] = default; continue; }
                ++trackedHands;
                var stroke = hands[side].Sample(now, generation, hand, grip, index);
                if (acted || stroke == CombatStroke.None) continue;
                if (stroke == CombatStroke.Strike)
                {
                    pc.TriggerQuickStrike();
                    pc.QuickStrikeReleased();
                    Debug.Log($"AKVR combat strike requested hand={side}");
                }
                else
                {
                    if (!player.bCanDoCounter) continue;
                    RPawnVillain? target = null;
                    bool ambiguous = false;
                    var list = manager.UniqueCombatantList;
                    for (int i = 0; i < list.Count; ++i)
                    {
                        var enemy = list[i].Pawn;
                        if (enemy is not { IsValid: true } || enemy.Health <= 0 ||
                            !CounterIndicators.Eligible(enemy, player)) continue;
                        if (target != null && target.Ptr != enemy.Ptr) { ambiguous = true; break; }
                        target = enemy;
                    }
                    // TriggerCounter delegates selection to the game. Only submit an unambiguous window.
                    if (ambiguous || target == null || !CombatHandMotion.PointsAt(hand, target.Location-eye)) continue;
                    var result = pc.TriggerCounter(false);
                    Debug.Log($"AKVR combat counter hand={side} target={target.Ptr} result={result}");
                }
                acted = true;
            }
            Report($"tracked free hands={trackedHands}/2");
        }
        catch (Exception error)
        {
            Reset(); fault = true;
            Debug.Log($"AKVR motion combat suspended until next game entry: {error.Message}");
        }
    }
}
