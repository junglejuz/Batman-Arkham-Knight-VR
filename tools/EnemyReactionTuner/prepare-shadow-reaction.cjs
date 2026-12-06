"use strict";

const fs = require("node:fs");
const [input, rigFile, output] = process.argv.slice(2);
const data = JSON.parse(fs.readFileSync(input,"utf8"));
const {target} = JSON.parse(fs.readFileSync(rigFile,"utf8"));
if (data.Rate !== 30 || data.Frames.length < 2 || data.Frames.length > 2401 ||
    data.Bones.length !== target.length || data.Bones.some((bone,i)=>bone!==target[i].name))
  throw Error("The clip does not use the supported Knight reaction rig.");

for (const frame of data.Frames) {
  if (frame.length !== data.Bones.length*7 || !frame.every(Number.isFinite))
    throw Error("Invalid reaction pose");
  for (let i=3; i<frame.length; i+=7) {
    const length = Math.hypot(frame[i],frame[i+1],frame[i+2],frame[i+3]);
    if (Math.abs(length-1)>0.0009) throw Error("Invalid reaction rotation");
  }
}

const add = (a,b) => a.map((v,i)=>v+b[i]);
const sub = (a,b) => a.map((v,i)=>v-b[i]);
const dot = (a,b) => a.reduce((n,v,i)=>n+v*b[i],0);
const cross = ([x,y,z],[a,b,c]) => [y*c-z*b,z*a-x*c,x*b-y*a];
const scale = (a,n) => a.map(v=>n*v);
const inverse = ([x,y,z,w]) => [-x,-y,-z,w];
const UP = [0,0,1];
const rotate = (v,[x,y,z,w]) => {
  const q=[x,y,z], t=scale(cross(q,v),2);
  return add(v,add(scale(t,w),cross(q,t)));
};
const multiply = (a,b) => [...add(add(scale(a.slice(0,3),b[3]),scale(b.slice(0,3),a[3])),cross(a,b)),
  a[3]*b[3]-dot(a.slice(0,3),b)];

if (!data.OpeningFacing) {
  const opening = data.Frames[0];
  const world = [];
  for (const [i,bone] of target.entries()) {
    const p=opening.slice(i*7,i*7+3), q=opening.slice(i*7+3,i*7+7);
    const parent=world[bone.parent];
    world.push(parent ? {p:add(parent.p,rotate(p,parent.q)),q:multiply(parent.q,q)} : {p,q});
  }
  const point = name => world[data.Bones.indexOf("Bip01_"+name)].p;
  const shoulders = sub(point("R_Clavicle"),point("L_Clavicle"));
  const forward = cross(sub(point("Spine3"),point("Pelvis")),shoulders);
  // A prone or supine chest can point straight up or down. Use its shoulder axis
  // to resolve yaw while preserving the authored pitch and roll on the pelvis.
  const heading = Math.hypot(forward[0],forward[1]) >= 0.15*Math.hypot(...forward)
    ? forward : cross(UP,shoulders);
  const horizontal = Math.hypot(heading[0],heading[1]);
  if (horizontal < 1e-5) throw Error("This pose has no usable starting orientation.");
  const component = [heading[0]/horizontal,heading[1]/horizontal,0];
  data.OpeningFacing = {
    Component:component,
    RootLocal:rotate(component,inverse(world[0].q)),
    PreviewDegrees:41.00427-Math.atan2(component[1],component[0])*180/Math.PI
  };
}
data.PosePolicy="KnightContactV6";
data.RootReferenceZ=target[0].position[2];
const prepared = JSON.stringify(data)+"\n";
if (Buffer.byteLength(prepared) > 16_000_000) throw Error("The prepared clip exceeds Knight's track size limit.");
if (output) fs.writeFileSync(output,prepared,{flag:"wx"});
else process.stdout.write(prepared);
