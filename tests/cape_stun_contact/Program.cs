using System.Numerics;
using AKVRRoomscale;

var center = new Vector3(120f, 0f, 0f);
var middle = Cloth(0f);
var left = Cloth(-60f);
var right = Cloth(60f);
Check(CapeStunContact.Swept(left, right, center, center, 10f, 50f), "left to right");
Check(CapeStunContact.Swept(right, left, center, center, 10f, 50f), "right to left");
Check(CapeStunContact.Swept(middle, middle, center - Vector3.UnitX * 30f,
    center + Vector3.UnitX * 30f, 10f, 50f), "enemy crosses between frames");
Check(CapeStunContact.Swept([], middle, center + Vector3.UnitY * 27f,
    center + Vector3.UnitY * 27f, 10f, 50f), "outer rim touches the cylinder");
Check(!CapeStunContact.Swept(left, right, center + Vector3.UnitZ * 100f,
    center + Vector3.UnitZ * 100f, 10f, 50f), "miss below elevated enemy");
Check(!CapeStunContact.Swept([], middle, center + Vector3.UnitY * 32f,
    center + Vector3.UnitY * 32f, 10f, 50f), "miss outside hem");
Check(!CapeStunContact.Swept([], Cloth(0f, 120f, 45f), center,
    center, 10f, 30f), "projected mesh edge above enemy");

float clearance = CapeStunContact.Clearance(middle, center, Vector3.UnitX, 10f, 50f);
var displaced = center + Vector3.UnitX * clearance;
Check(clearance > 10f && clearance <= CapeStunContact.MaxPush, "bounded clearance");
Check(!CapeStunContact.Swept([], middle, displaced, displaced, 10f, 50f), "cleared fabric");
Check(CapeStunContact.Clearance(left, center, Vector3.UnitX, 10f, 50f) == 4f,
    "already-clear swept contact gets only a nudge");
Console.WriteLine("Cape contact replay passed (10 cases).");

static Vector3[] Cloth(float lateral, float depth = 120f, float height = -20f)
{
    var points = new Vector3[CapeStunContact.PointCount];
    for (int chain = 0; chain < 7; ++chain)
        for (int row = 0; row < 3; ++row)
            points[chain * 3 + row] = new(depth, lateral + (chain - 3) * (20f / 3f), height + 20f * row);
    return points;
}

static void Check(bool pass, string name)
{
    if (!pass) throw new InvalidOperationException(name);
}
