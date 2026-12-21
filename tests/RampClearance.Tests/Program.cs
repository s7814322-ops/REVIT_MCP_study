using System;
using RevitMCP.Core;

var beam = new RampTriangle((0,0,10),(0,4,10),(4,0,10));
var ramp = new RampTriangle((2,-1,1),(2,5,7),(7,-1,1));
var hit = RampTriangle.Minimum(new[]{beam}, new[]{ramp}) ?? throw new Exception("Missing overlap");
if (Math.Abs(hit.x-2)+Math.Abs(hit.y-2)+Math.Abs(hit.floor-4)+Math.Abs(hit.beam-10)>1e-8)
    throw new Exception("Minimum at edge intersection");
var hole = new RampTriangle((3,3,8),(4,3,8),(3,4,8));
if (RampTriangle.Minimum(new[]{beam}, new[]{hole}) != null) throw new Exception("Disjoint projections");
var tilted = new RampTriangle((0,0,9),(0,4,5),(4,0,9));
var high = new RampTriangle((0,0,6),(0,4,6),(4,0,6));
var clash = RampTriangle.Minimum(new[]{beam,tilted}, new[]{ramp,high}) ?? throw new Exception();
if (clash.beam-clash.floor != -1 || clash.y != 4) throw new Exception("Negative gap");
var edge = new RampTriangle((4,0,10),(5,0,10),(4,1,10));
if (RampTriangle.Minimum(new[]{beam}, new[]{edge})?.floor != 10) throw new Exception("Touch");
Console.WriteLine("4 ramp clearance tests passed");
