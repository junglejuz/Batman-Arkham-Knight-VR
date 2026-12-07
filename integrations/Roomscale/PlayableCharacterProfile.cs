using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

[Script]
public sealed unsafe class PlayableCharacterProfile : Script
{
    internal static readonly string[] Names = ["Batman","Catwoman","Robin","Nightwing","Batgirl","HarleyQuinn",
        "RedHood","Azrael","BruceWayne","Gordon","Joker","Cop"];
    internal static int Family { get; private set; }
    internal static bool SettingsReady { get; private set; }
    private nint _pawn;
    private delegate* unmanaged<int,int> _select;
    private bool _driverView;
    private int _goldId = -2;
    private long _nextScan, _nextResolve;
    private SkeletalMesh? _asset;
    private readonly Dictionary<SkeletalMesh, int> _ids = new();
    private readonly uint[] _active = new uint[64];
    private delegate* unmanaged<byte*, int> _meshId;
    private delegate* unmanaged<uint*, uint, void> _setIds;
    private bool _published;
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32", ExactSpelling = true)] private static extern nint GetProcAddress(nint module, string name);

    private static int Identify(RPawnPlayerAnim pawn)
    {
        for (var cls = (BmSDK.Struct)pawn.Class; cls != null; cls = cls.SuperStruct)
        {
            string name = cls.Name.ToString();
            for (int i = 1; i < Names.Length; ++i)
                if (name.Contains(Names[i], StringComparison.OrdinalIgnoreCase)) return i;
            if (name == "RPawnPlayerBm") break;
        }
        return 0;
    }

    public override void OnTick()
    {
        long now = Environment.TickCount64;
        if ((_select == null || _setIds == null) && now >= _nextResolve)
        {
            _nextResolve = now + 1000;
            var module = GetModuleHandleW("dinput8Hooked.dll");
            if (module == 0) module = GetModuleHandleW("dinput8.dll");
            _select = (delegate* unmanaged<int,int>)GetProcAddress(module,"akvr_character_family");
            var stereo = GetModuleHandleW("XINPUT9_1_0.dll");
            _meshId = (delegate* unmanaged<byte*,int>)GetProcAddress(stereo, "akvr_eye_head_mesh");
            _setIds = (delegate* unmanaged<uint*,uint,void>)GetProcAddress(stereo, "akvr_eye_head_set");
        }
        var pc = Game.GetPlayerController(0);
        var controlled = pc is { IsValid: true } ? pc.Pawn : null;
        var car = controlled as RVehicleBatmobileBase;
        var pawn = car is { IsValid: true }
            ? car.Driver as RPawnPlayerAnim ?? pc.CombatPawn as RPawnPlayerAnim
            : controlled as RPawnPlayerAnim;
        if (pawn is not { IsValid: true }) { Restore(); _pawn = 0; SettingsReady = false; return; }
        if (pawn.Ptr != _pawn)
        {
            Restore();
            _pawn = pawn.Ptr;
            Family = Identify(pawn);
            Debug.Log($"AKVR character settings: {Names[Family]} ({pawn.Class.GetPathName()})");
        }
        SettingsReady = _select != null && _select(Family) == Family;
        // Publish mesh identity independently of visibility. The renderer decides for
        // each eye pass, including the pause, on-foot and cockpit camera transitions.
        if (pawn.Mesh is not { IsValid: true } mesh) { Restore(); return; }
        bool driverView = car != null || BatmobileCameraNative.DriverHeadView;
        if (_setIds == null || _meshId == null || (driverView == _driverView && mesh.SkeletalMesh == _asset && now < _nextScan)) return;
        _driverView = driverView;
        _nextScan = now + 350;
        _asset = mesh.SkeletalMesh;
        int count = 0;
        AddMesh(mesh, ref count);
        if (driverView && pawn is BmSDK.BmScript.RPawnPlayerBm driver)
        {
            var extra = driver.ExtraMeshes;
            if (extra.Count is >= 0 and <= 64)
                for (int i = 0; i < extra.Count; ++i)
                    if (extra[i] is SkeletalMeshComponent { IsValid: true } part) AddMesh(part, ref count);
        }
        var components = pawn.AllComponents;
        for (int i = 0; i < components.Count; ++i)
            if (components[i] is SkeletalMeshComponent { IsValid: true } part && part != mesh && part.Owner == pawn)
                AddMesh(part, ref count);
        fixed (uint* ids = _active) _setIds(ids, (uint)count);
        _published = true;

    }

    private void AddMesh(SkeletalMeshComponent mesh, ref int count)
    {
        if (mesh.SkeletalMesh is not { IsValid: true } asset || count == _active.Length) return;
        if (!_ids.TryGetValue(asset, out int id))
        {
            string name = asset.Name.ToString();
            var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
            fixed (byte* text = bytes) id = _meshId(text);
            if (name.Equals("Batman_BM3_V2_Skin_Head_Gold_Symbol", StringComparison.OrdinalIgnoreCase)) _goldId = id;
            _ids[asset] = id;
        }
        if (id >= 0 && (id != _goldId || _driverView) && Array.IndexOf(_active, (uint)id, 0, count) < 0) _active[count++] = (uint)id;
    }

    private void Restore()
    {
        if (_published && _setIds != null) _setIds(null, 0);
        _published = false;
        _asset = null;
        _nextScan = 0;
    }

    public override void OnEnterMenu() => Restore();
    public override void OnUnload() { Restore(); if (_select != null) _select(0); Family = 0; SettingsReady = false; }
}
