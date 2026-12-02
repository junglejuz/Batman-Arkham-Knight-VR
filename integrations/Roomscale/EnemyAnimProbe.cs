#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Read-only research probe for real custom enemy reactions (docs/ENEMY_CUSTOM_ANIMATION.md).
// When combat starts, records each enemy type's animation sets + sequence names/lengths, slot nodes,
// skeletal-control setup, physics asset and bone naming to Binaries\Win64\akvr_enemy_anim_dump.json.
// Changes nothing in the game. Only active while akvr_motion_combat.enabled exists.
[Script]
public sealed class EnemyAnimProbe : Script
{
    private const int MaxTypes = 8;
    private readonly HashSet<string> _seen = new();
    private readonly List<string> _entries = new();
    private long _nextScan;
    private bool _fault;

    public override void OnTick()
    {
        if (_fault || !MotionCombat.Enabled || _seen.Count >= MaxTypes) return;
        long now = Environment.TickCount64;
        if (now < _nextScan) return;
        _nextScan = now + 2000;
        try { Scan(); }
        catch (Exception error)
        {
            _fault = true;
            Debug.Log($"AKVR enemy anim probe stopped: {error.GetType().Name}: {error.Message}");
        }
    }

    private void Scan()
    {
        if (Game.GetPlayerController(0) is not { IsValid: true } pc || pc.Pawn is not RPawnPlayerBm { IsValid: true } player ||
            player.CombatManager is not { IsValid: true } manager) return;
        var list = manager.UniqueCombatantList;
        bool added = false;
        for (int i = 0; i < list.Count && _seen.Count < MaxTypes; ++i)
        {
            if (list[i].Pawn is not RPawnVillain { IsValid: true, bDeleteMe: false } villain ||
                villain.Mesh is not { IsValid: true } mesh) continue;
            string template = mesh.AnimTreeTemplate?.GetPathName() ?? "(none)";
            string key = villain.Class?.Name.ToString() + "|" + template;
            if (!_seen.Add(key)) continue;
            try { _entries.Add(Describe(villain, mesh, template)); }
            catch (Exception error) { _entries.Add(JsonSerializer.Serialize(new { key, error = error.Message })); }
            added = true;
        }
        if (!added) return;
        string path = Path.Combine(GameBin(), "akvr_enemy_anim_dump.json");
        File.WriteAllText(path, "[\n" + string.Join(",\n", _entries) + "\n]\n", new UTF8Encoding(false));
        Debug.Log($"AKVR enemy anim probe: {_seen.Count} enemy type(s) recorded in {path}");
    }

    private static string GameBin()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory;
    }

    private static string Describe(RPawnVillain villain, SkeletalMeshComponent mesh, string template)
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("pawnClass", villain.Class?.Name.ToString());
            w.WriteString("skeletalMesh", mesh.SkeletalMesh?.GetPathName());
            w.WriteString("animTreeTemplate", template);
            w.WriteString("physicsAsset", mesh.PhysicsAsset?.GetPathName());
            w.WriteNumber("boneCount", mesh.SpaceBases.Count);
            w.WriteBoolean("skelControlsEnabled", mesh.bEnableSkeletalMeshSkelControls);
            w.WriteNumber("skelControlInstances", mesh.SkelControlInstances.Count);
            w.WriteNumber("skelControlTicks", mesh.SkelControlTickArray.Count);
            w.WriteNumber("physicsWeight", mesh.PhysicsWeight);

            // Which bone spelling resolves on enemies (MotionCombat uses the hyphen form for hit bones).
            w.WriteStartObject("bones");
            foreach (string bone in new[] { "Bip01_Head", "Bip01-Head", "Bip01_Spine2", "Bip01-Spine2", "Bip01_Spine",
                         "Bip01_Pelvis", "Bip01_Neck", "Bip01_L_Clavicle", "Bip01_R_Clavicle", "Bip01_L_UpperArm",
                         "Bip01_R_UpperArm", "Bip01_L_Forearm", "Bip01_R_Forearm", "Bip01_L_Thigh", "Bip01_R_Thigh",
                         "Bip01_L_Calf", "Bip01_R_Calf" })
                w.WriteNumber(bone, mesh.MatchRefBone(new FName(bone)));
            w.WriteEndObject();

            // Slot nodes are where AnimNodeSlot.PlayCustomAnim can play any sequence from the sets below.
            w.WriteStartArray("slotNodes");
            var slots = villain.SlotNodes;
            for (int i = 0; i < slots.Count && i < 64; ++i)
                if (slots[i] is { IsValid: true } slot)
                    w.WriteStringValue($"{slot.NodeName} ({slot.Class?.Name})");
            w.WriteEndArray();

            var treeSlots = new List<string>();
            int treeNodes = 0;
            if (mesh.Animations is AnimNode root)
            {
                var pending = new Stack<AnimNode>();
                var visited = new HashSet<nint>();
                pending.Push(root);
                while (pending.TryPop(out var node) && visited.Count < 4096)
                {
                    if (!node.IsValid || !visited.Add(node.Ptr)) continue;
                    if (node is AnimNodeSlot or AnimNodePlayCustomAnim)
                        treeSlots.Add($"{node.NodeName} ({node.Class?.Name})");
                    if (node is not AnimNodeBlendBase parent) continue;
                    var children = parent.Children;
                    for (int c = 0; c < children.Count && c < 64; ++c)
                        if (children[c].Anim is { } child) pending.Push(child);
                }
                treeNodes = visited.Count;
            }
            w.WriteNumber("treeNodeCount", treeNodes);
            w.WriteStartArray("treeSlots");
            foreach (string slot in treeSlots) w.WriteStringValue(slot);
            w.WriteEndArray();

            w.WriteStartArray("animSets");
            var sets = mesh.AnimSets;
            for (int s = 0; s < sets.Count; ++s)
            {
                if (sets[s] is not { IsValid: true } set) continue;
                w.WriteStartObject();
                w.WriteString("name", set.GetPathName());
                w.WriteStartArray("sequences");
                var seqs = set.Sequences;
                for (int q = 0; q < seqs.Count && q < 4000; ++q)
                    if (seqs[q] is { IsValid: true } seq)
                        w.WriteStringValue($"{seq.SequenceName}|{seq.SequenceLength:F2}");
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
