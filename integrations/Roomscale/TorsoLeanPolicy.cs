using System;
using System.Numerics;
namespace AKVRRoomscale;

internal static class TorsoLeanPolicy
{
    internal static Vector3 BackwardHipShift(Vector3 lean,float heading)
    {
        if(!float.IsFinite(lean.X) || !float.IsFinite(lean.Y) || !float.IsFinite(heading)) return default;
        var forward=new Vector3(MathF.Cos(heading),MathF.Sin(heading),0);
        float backward=-Vector3.Dot(lean,forward);
        // Share rearward translation through the hips instead of putting the
        // entire displacement across one waist joint. No lateral or Z shift.
        float distance=Math.Clamp((backward-2f)*.35f,0f,6f);
        return -forward*distance;
    }
    internal static Vector3 StepHipShift(Vector3 current,Vector3 target,float dt)
    {
        float blend=1f-MathF.Exp(-Math.Clamp(dt,0f,.05f)/.06f);
        var next=Vector3.Lerp(current,target,blend);
        return target==Vector3.Zero && next.LengthSquared()<.0001f ? Vector3.Zero : next;
    }
}
