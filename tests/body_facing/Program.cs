using AKVRRoomscale;
static void Check(float actual,float expected) {
    if(MathF.Abs(BodyFacingPolicy.Delta(actual,expected))>.001f) throw new Exception($"Expected {expected}, got {actual}");
}
// A stop retains the VR anchor across a native controller aim/restore cycle.
float held=110;
foreach(float nativeAim in new[]{90f,160f,-170f,90f}) {
    held=BodyFacingPolicy.StandingHeading(held,110,0);
    Check(held,110);
}
Check(BodyFacingPolicy.StandingHeading(110,125,0),110); // natural neck freedom
Check(BodyFacingPolicy.StandingHeading(110,160,0),125); // turn past neck limit
Check(BodyFacingPolicy.StandingHeading(110,150,40),150); // stick turn applied once
Check(BodyFacingPolicy.StandingHeading(179,-179,0),179);
Check(BodyFacingPolicy.StandingHeading(179,-130,0),-165);
Check(BodyFacingPolicy.StandingHeading(110,float.NaN,10),120);
if(BodyFacingPolicy.BrakingHeading(110,0)!=null) throw new Exception("Brake ownership never ended");
Check(BodyFacingPolicy.StandingHeading(110,110,0),110); // brake ending does not rebase to native yaw
Console.WriteLine("PASS stop/aim handoff anchor, neck freedom, deliberate turn, yaw wrap and unavailable tracking");
