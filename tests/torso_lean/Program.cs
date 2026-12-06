using System.Numerics;
using AKVRRoomscale;
static void Check(bool v) { if(!v) throw new Exception("Backward lean invariant failed"); }
for(int degree=-360;degree<=360;degree+=15) {
    float heading=degree*MathF.PI/180;
    var f=new Vector3(MathF.Cos(heading),MathF.Sin(heading),0);
    var r=new Vector3(-f.Y,f.X,0);
    Check(TorsoLeanPolicy.BackwardHipShift(f*20,heading)==Vector3.Zero);
    Check(TorsoLeanPolicy.BackwardHipShift(r*20,heading).Length()<.0001f);
    Check((TorsoLeanPolicy.BackwardHipShift(-f*20,heading)+f*6).Length()<.001f);
    var hips=TorsoLeanPolicy.BackwardHipShift(-f*10+r*10,heading);
    Check(MathF.Abs(Vector3.Dot(hips,r))<.001f && hips.Z==0 && hips.Length()<=6.001f);
}
Vector3 current=default;
for(int i=0;i<120;i++) { current=TorsoLeanPolicy.StepHipShift(current,new(-6,0,0),1f/90); Check(current.X<=0 && current.X>=-6 && current.Y==0 && current.Z==0); }
Check(MathF.Abs(current.X+6)<.001f);
for(int i=0;i<120;i++) current=TorsoLeanPolicy.StepHipShift(current,default,1f/90);
Check(current==Vector3.Zero);
Check(TorsoLeanPolicy.BackwardHipShift(new(float.NaN,0,0),0)==Vector3.Zero);
Check(TorsoLeanPolicy.BackwardHipShift(new(-20,0,0),float.NaN)==Vector3.Zero);
Console.WriteLine("PASS 49 body headings, unchanged forward/side lean, backward bound, no vertical shift, smooth engage/release and invalid tracking");
