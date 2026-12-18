using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        private static string CadEscalatorMaterialRole(Document d, Extrusion e)
        {
            var p=e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);if(p==null)return null;
            try { var name=d.FamilyManager.GetAssociatedFamilyParameter(p)?.Definition.Name;if(name!=null)return name; }
            catch(Autodesk.Revit.Exceptions.ArgumentException) { }
            foreach(string name in new[]{"主體材質","踏階材質","側板材質","扶手材質"})
            {
                var fp=d.FamilyManager.get_Parameter(name);
                if(fp!=null && p.AsElementId()==d.FamilyManager.CurrentType.AsElementId(fp))return name;
            }
            return null;
        }
        private static object RepairCadEscalatorHandrails(Document d, JObject op)
        {
            if (!d.IsFamilyDocument) throw new ArgumentException("Family document required.");
            var stations = (op["cadStationsMm"] as JArray)?.Values<double>().ToArray();
            if (stations == null || stations.Length != 4 || stations.Any(x => double.IsNaN(x) || double.IsInfinity(x)) ||
                stations[0] <= 450 || !stations.SequenceEqual(stations.OrderBy(x => x)))
                throw new ArgumentException("Provide four ordered CAD stations: lower end, lower transition, upper transition, upper end.");
            var fm = d.FamilyManager;
            double Read(string n) => fm.CurrentType.AsDouble(fm.get_Parameter(n) ?? throw new ArgumentException("Missing " + n)).Value * 304.8;
            double length = Read("總長"), rise = Read("高差"), lower = Read("下部平台長度"), upper = Read("上部平台長度");
            DoubleEscalatorBuilder.Validate(length, rise, Read("單梯寬度"), lower, upper);
            var all = new FilteredElementCollector(d).OfClass(typeof(Extrusion)).Cast<Extrusion>().Where(e => e.IsSolid).ToList();
            var targets = all.Where(e => new[]{"側板材質","扶手材質"}.Contains(CadEscalatorMaterialRole(d,e))).ToList();
            if (all.Count != 76 || targets.Count != 20 || targets.Count(e=>CadEscalatorMaterialRole(d,e)=="側板材質")!=4)
                throw new ArgumentException("Expected original 76-solid Abby escalator: actual="+all.Count+", rail/panel="+targets.Count+"; roles="+string.Join(",",all.GroupBy(e=>CadEscalatorMaterialRole(d,e)??"unassociated").Select(x=>x.Key+":"+x.Count())));
            if (fm.get_Parameter("CAD扶手_過渡角") != null) throw new ArgumentException("CAD handrail repair already exists.");
            var protectedIds = new HashSet<long>(all.Except(targets).Select(e => (long)e.Id.GetIdValue()));
            var original = ConstraintSolidBounds(d).Where(x => protectedIds.Contains(x.Id)).ToDictionary(x => x.Id);
            var deleted = d.Delete(targets.Select(e => e.Id).ToList());
            if (deleted.Any(id => protectedIds.Contains(id.GetIdValue()))) throw new InvalidOperationException("Replacing rails affects protected steps/body.");
            fm.SetFormula(fm.get_Parameter("扶手回程外半徑"), "450 mm");
            fm.SetFormula(fm.get_Parameter("扶手回程內半徑"), "435 mm");
            var upperHeight = fm.get_Parameter("高端扶手高度") ?? fm.AddParameter("高端扶手高度", GroupTypeId.Geometry, SpecTypeId.Length, false);
            fm.Set(upperHeight, (op.Value<double?>("upperHandrailHeightMm") ?? 1000d) / 304.8);
            var builder = new CadEscalatorRails(d, stations, length, lower, upper);
            builder.Build(); d.Regenerate();
            var after = ConstraintSolidBounds(d).ToDictionary(x => x.Id);
            foreach (var item in original)
            {
                if (!after.TryGetValue(item.Key, out var b)) throw new InvalidOperationException("Protected body missing.");
                if (Enumerable.Range(0, 3).Any(i => Math.Abs(b.Min[i] - item.Value.Min[i]) > .05 || Math.Abs(b.Max[i] - item.Value.Max[i]) > .05))
                    throw new InvalidOperationException("Protected steps/body moved.");
            }
            if (after.Count != 64) throw new InvalidOperationException("Expected 64 solids after continuous rail repair.");
            var verification = VerifyCadEscalatorRails(d);
            return new { Kind = "cadEscalatorHandrails", ReplacedSolids = 20, NewSolids = 8, ProtectedBodySolids = original.Count, Verification = verification,
                RiseMm = rise, CadStationsMm = stations, EndRadiusMm = 450, TransitionRadiusMm = 900, BeltThicknessMm = 15 };
        }

        private static object VerifyCadEscalatorRails(Document d)
        {
            var fm=d.FamilyManager;
            double V(string n)=>fm.CurrentType.AsDouble(fm.get_Parameter(n)).Value*304.8;
            var xs=Enumerable.Range(1,4).Select(i=>V("CAD扶手_站位"+i)).ToArray();double h=V("高差"),w=V("單梯寬度"),length=V("總長");
            var bodyBounds=ConstraintSolidBounds(d).ToDictionary(b=>b.Id);
            var nativeForms=new FilteredElementCollector(d).OfClass(typeof(Extrusion)).Cast<Extrusion>().Where(e=>e.IsSolid).ToList();
            int bodies=0,treads=0,landings=0;
            foreach(var e in nativeForms)
            {
                string role=CadEscalatorMaterialRole(d,e);
                if(role=="主體材質")
                {
                    var b=bodyBounds[e.Id.GetIdValue()];int lane=b.Min[1]<w/2?0:1;
                    var lo=new[]{0d,lane*w,-1060d};var hi=new[]{length,(lane+1)*w,h};
                    if(Enumerable.Range(0,3).Any(k=>Math.Abs(b.Min[k]-lo[k])>.5||Math.Abs(b.Max[k]-hi[k])>.5))
                        throw new InvalidOperationException("Original body failed parameter linkage.");
                    bodies++;
                }
                if(role=="踏階材質")
                {
                    var b=bodyBounds[e.Id.GetIdValue()];int lane=b.Min[1]<w?0:1;
                    if(Math.Abs(b.Min[1]-(lane*w+275))>.5 || Math.Abs(b.Max[1]-((lane+1)*w-275))>.5)
                        throw new InvalidOperationException("Original tread width linkage failed.");
                    double a=V("下部平台長度"),bb=V("上部平台長度");
                    if(Math.Abs(b.Max[0]-b.Min[0]-(length-a-bb)/25)<.5)treads++;
                    else
                    {
                        bool low=Math.Abs(b.Min[0])<.5 && Math.Abs(b.Max[0]-a)<.5 && Math.Abs(b.Max[2])<.5;
                        bool high=Math.Abs(b.Min[0]-(length-bb))<.5 && Math.Abs(b.Max[0]-length)<.5 && Math.Abs(b.Max[2]-h)<.5;
                        if(!low&&!high)throw new InvalidOperationException("Landing linkage failed.");landings++;
                    }
                }
            }
            if(bodies!=2||treads!=50||landings!=4)throw new InvalidOperationException("Original bodies/treads/landings missing.");
            double railRise = h + (fm.get_Parameter("高端扶手高度") == null ? 1000d : V("高端扶手高度")) - 1000d;
            double angle=Math.Atan2(railRise-1800,xs[2]-xs[1])+Math.Asin(1800/Math.Sqrt(Math.Pow(xs[2]-xs[1],2)+Math.Pow(railRise-1800,2)));
            var forms=nativeForms.Where(e=>(e.Subcategory?.Name??"").StartsWith("CAD連")).ToList();
            if(forms.Count!=8)throw new InvalidOperationException("Expected four continuous belts and four side panels.");
            int verified=0;
            foreach(var e in forms)
            {
                string text=e.Subcategory.Name;bool glass=text.StartsWith("CAD連動護板_");
                int i=int.Parse(text.Substring(text.LastIndexOf('_')+1))-1;
                if(i<0||i>3)throw new InvalidOperationException("Unexpected rail ordinal.");
                double y0=new[]{20,w-90,w+20,2*w-90}[i]+(glass?25:0),y1=y0+(glass?20:70);
                if(Math.Abs(e.get_Parameter(BuiltInParameter.EXTRUSION_START_PARAM).AsDouble()*304.8-y0)>.2 ||
                    Math.Abs(e.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM).AsDouble()*304.8-y1)>.2)
                    throw new InvalidOperationException("Rail width linkage failed.");
                var curves=e.Sketch.GetAllElements().Select(id=>d.GetElement(id)).OfType<ModelCurve>().Select(c=>c.GeometryCurve).ToList();
                if(curves.Count!=(glass?12:24))throw new InvalidOperationException("Handrail sketch topology changed.");
                var expected=new List<double[]>();
                foreach(bool inner in (glass?new[]{true}:new[]{false,true}))
                {
                    expected.Add(new[]{xs[1],1900d,inner?915d:900d,-Math.PI/2,-Math.PI/2+angle});
                    expected.Add(new[]{xs[2],railRise+100,inner?885d:900d,Math.PI/2+angle,Math.PI/2});
                    expected.Add(new[]{xs[3],railRise+550,inner?435d:450d,Math.PI/2,-Math.PI/2});
                    expected.Add(new[]{xs[2],railRise-800,inner?915d:900d,Math.PI/2,Math.PI/2+angle});
                    expected.Add(new[]{xs[1],1000d,inner?885d:900d,-Math.PI/2+angle,-Math.PI/2});
                    expected.Add(new[]{xs[0],550d,inner?435d:450d,-Math.PI/2,-3*Math.PI/2});
                }
                var arcs=curves.OfType<Autodesk.Revit.DB.Arc>().ToList();if(arcs.Count!=expected.Count)throw new InvalidOperationException("Rail arc count mismatch.");
                foreach(var spec in expected)
                {
                    var match=arcs.SingleOrDefault(a=>Math.Abs(a.Center.X*304.8-spec[0])<.2 && Math.Abs(a.Center.Z*304.8-spec[1])<.2 && Math.Abs(a.Radius*304.8-spec[2])<.2)
                        ?? throw new InvalidOperationException("Native CAD arc centre/radius failed verification.");
                    var targets=new[]{spec[3],spec[4]}.Select(t=>new XYZ(spec[0]+spec[2]*Math.Cos(t),0,spec[1]+spec[2]*Math.Sin(t))/304.8).ToList();
                    if(!Enumerable.Range(0,2).All(j=>targets.Any(p=>p.DistanceTo(match.GetEndPoint(j))<.2/304.8)))
                        throw new InvalidOperationException("Native CAD arc endpoint failed verification.");
                    arcs.Remove(match);verified++;
                }
            }
            return new{VerifiedSolids=forms.Count,VerifiedNativeArcs=verified,VerifiedBodies=bodies,VerifiedTreads=treads,VerifiedLandings=landings,ToleranceMm=.2,TransitionAngleDegrees=angle*180/Math.PI};
        }

        private sealed class CadEscalatorRails
        {
            readonly Document d; readonly FamilyManager fm; readonly SharedGateGeometry g; readonly View side;
            readonly Dictionary<string, ReferencePlane> planes = new Dictionary<string, ReferencePlane>();
            readonly Dictionary<long, ReferencePlane> anchors = new Dictionary<long, ReferencePlane>();
            readonly Dictionary<double, FamilyParameter> radii = new Dictionary<double, FamilyParameter>();
            readonly string[] station = new string[4]; int serial;
            double angle, rise;
            static string N(double n) => n.ToString("R", CultureInfo.InvariantCulture);
            static string Add(string s, double n) => "(" + s + ") " + (n < 0 ? "- " : "+ ") + N(Math.Abs(n)) + " mm";
            FamilyParameter Length(string name, string formula)
            { var p = fm.AddParameter(name, GroupTypeId.Geometry, SpecTypeId.Length, false); fm.SetFormula(p, formula); d.Regenerate(); return p; }
            double Value(FamilyParameter p) => fm.CurrentType.AsDouble(p).Value * 304.8;
            internal CadEscalatorRails(Document doc, double[] s, double l, double a, double b)
            {
                d = doc; fm = d.FamilyManager; g = new SharedGateGeometry(d, "CAD扶手_"); side = g.Front;
                var expressions = new[] { Add("下部平台長度", s[0] - a), Add("下部平台長度", s[1] - a),
                    Add("總長 - 上部平台長度", s[2] - (l-b)), Add("總長 - 上部平台長度", s[3] - (l-b)) };
                for (int i=0;i<4;i++) { station[i]="CAD扶手_站位"+(i+1); Length(station[i],expressions[i]); }
                Length("CAD扶手_有效高差","高差 + 高端扶手高度 - 1000 mm");
                Length("CAD扶手_過渡水平距", station[2]+" - "+station[1]);
                var p = fm.AddParameter("CAD扶手_過渡角", GroupTypeId.Geometry, SpecTypeId.Angle, false);
                fm.SetFormula(p,"atan((CAD扶手_有效高差 - 1800 mm) / CAD扶手_過渡水平距) + asin(1800 mm / sqrt(CAD扶手_過渡水平距 ^ 2 + (CAD扶手_有效高差 - 1800 mm) ^ 2))");
                d.Regenerate(); angle=fm.CurrentType.AsDouble(p).Value; rise=fm.CurrentType.AsDouble(fm.get_Parameter("CAD扶手_有效高差")).Value*304.8;
                if (angle<=0 || angle>=Math.PI/3) throw new ArgumentException("Unsupported transition angle.");
            }
            sealed class Point
            { internal string X,Z; internal XYZ P; }
            sealed class Segment
            { internal Point A,B; internal XYZ Mid; internal double Radius;
                internal Segment Reverse()=>new Segment{A=B,B=A,Mid=Mid,Radius=Radius}; }
            ReferencePlane Plane(int axis,string expr)
            {
                string key=axis+":"+expr;if(planes.TryGetValue(key,out var cached))return cached;
                var p=Length("CAD扶手_定位"+(++serial),expr);double v=Value(p);
                if(v<=.01)throw new ArgumentException("Handrail station must be positive.");
                var plane=g.Offset(axis,axis==0?g.X0:axis==1?g.Y0:g.Z0,v,p);planes.Add(key,plane);return plane;
            }
            Point Pt(string x,string z)
            {
                var xp=Plane(0,x);var zp=Plane(2,z);
                return new Point{X=x,Z=z,P=new XYZ(g.Pos(xp),0,g.Pos(zp))/304.8};
            }
            Segment Line(Point a,Point b)=>new Segment{A=a,B=b};
            Segment Arc(Point a,Point b,double cx,double cz,double radius,double theta)=>new Segment{A=a,B=b,Radius=radius,
                Mid=new XYZ(cx+radius*Math.Cos(theta),0,cz+radius*Math.Sin(theta))/304.8};
            List<Segment> Top(bool inner,bool bottom)
            {
                double rlo=inner?(bottom?885:915):900, rup=inner?(bottom?915:885):900;
                double clz=bottom?1000:1900; string cuz=Add("CAD扶手_有效高差",bottom?-800:100);
                string trig="CAD扶手_過渡角";
                var a=Pt(station[0],N(clz-rlo)+" mm");var b=Pt(station[1],N(clz-rlo)+" mm");
                var c=Pt(station[1]+" + "+N(rlo)+" mm * sin("+trig+")",N(clz)+" mm - "+N(rlo)+" mm * cos("+trig+")");
                var e=Pt(station[2],Add(cuz,rup));
                var dd=Pt(station[2]+" - "+N(rup)+" mm * sin("+trig+")",cuz+" + "+N(rup)+" mm * cos("+trig+")");
                var f=Pt(station[3],Add(cuz,rup));
                double clx=g.Pos(Plane(0,station[1])),cux=g.Pos(Plane(0,station[2]));
                return new List<Segment>{Line(a,b),Arc(b,c,clx,clz,rlo,-Math.PI/2+angle/2),Line(c,dd),
                    Arc(dd,e,cux,rise+(bottom?-800:100),rup,Math.PI/2+angle/2),Line(e,f)};
            }
            List<Segment> Loop(bool inner)
            {
                var top=Top(inner,false);var bottom=Top(inner,true);double r=inner?435:450;
                var list=new List<Segment>(top);
                list.Add(Arc(top.Last().B,bottom.Last().B,g.Pos(Plane(0,station[3])),rise+550,r,0));
                list.AddRange(bottom.AsEnumerable().Reverse().Select(s=>s.Reverse()));
                list.Add(Arc(bottom[0].A,top[0].A,g.Pos(Plane(0,station[0])),550,r,Math.PI));return list;
            }
            CurveArray Curves(IEnumerable<Segment> segments)
            {
                var a=new CurveArray();foreach(var s in segments)a.Append(s.Mid==null?Autodesk.Revit.DB.Line.CreateBound(s.A.P,s.B.P):Autodesk.Revit.DB.Arc.Create(s.A.P,s.B.P,s.Mid));return a;
            }
            void Lock(Reference point,XYZ location,int axis,ReferencePlane plane)
            {
                if(!anchors.TryGetValue(plane.Id.GetIdValue(),out var anchor)){anchor=g.Offset(axis,plane,-1000);anchors.Add(plane.Id.GetIdValue(),anchor);}
                var refs=new ReferenceArray();refs.Append(anchor.GetReference());refs.Append(point);
                var dim=d.FamilyCreate.NewLinearDimension(side,Autodesk.Revit.DB.Line.CreateBound(location-(axis==0?XYZ.BasisX:XYZ.BasisZ)*(1000/304.8),location),refs);dim.IsLocked=true;
            }
            void Make(List<Segment> outer,List<Segment> inner,string y0,string y1,string material,string comment)
            {
                var loops=new CurveArrArray();loops.Append(Curves(outer));
                if(inner!=null)loops.Append(Curves(inner.AsEnumerable().Reverse().Select(s=>s.Reverse())));
                var p0=Plane(1,y0);var p1=Plane(1,y1);
                var e=d.FamilyCreate.NewExtrusion(true,loops,SketchPlane.Create(d,Autodesk.Revit.DB.Plane.CreateByNormalAndOrigin(XYZ.BasisY,XYZ.Zero)),(g.Pos(p1)-g.Pos(p0))/304.8);
                e.get_Parameter(BuiltInParameter.EXTRUSION_START_PARAM).Set(g.Pos(p0)/304.8);e.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM).Set(g.Pos(p1)/304.8);
                fm.AssociateElementParameterToFamilyParameter(e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM),fm.get_Parameter(material));
                e.Subcategory=d.Settings.Categories.NewSubcategory(d.OwnerFamily.FamilyCategory,comment);
                d.Regenerate();
                var specs=outer.Concat(inner??new List<Segment>()).SelectMany(s=>new[]{s.A,s.B}).ToList();var locked=new HashSet<string>();
                // Every arc endpoint meets a line. Prefer those stable line endpoint references,
                // then constrain arc radii; no need to dimension directly to an arc endpoint.
                foreach(var mc in e.Sketch.GetAllElements().Select(id=>d.GetElement(id)).OfType<ModelCurve>().OrderBy(c=>c.GeometryCurve is Autodesk.Revit.DB.Line?0:1))
                {
                    var curve=mc.GeometryCurve;
                    for(int i=0;i<2;i++)
                    {
                        var at=curve.GetEndPoint(i);var spec=specs.OrderBy(p=>p.P.DistanceTo(at)).First();
                        if(spec.P.DistanceTo(at)>.01/304.8)throw new InvalidOperationException("Unexpected handrail sketch endpoint.");
                        string key=spec.X+"|"+spec.Z;if(!locked.Add(key))continue;
                        Lock(curve.GetEndPointReference(i),at,0,Plane(0,spec.X));Lock(curve.GetEndPointReference(i),at,2,Plane(2,spec.Z));
                    }
                    if(curve is Autodesk.Revit.DB.Arc arc)
                    {
                        double r=Math.Round(arc.Radius*304.8,3);
                        if(!radii.TryGetValue(r,out var parameter))
                        {parameter=r==450?fm.get_Parameter("扶手回程外半徑"):r==435?fm.get_Parameter("扶手回程內半徑"):Length("CAD扶手_半徑"+N(r),N(r)+" mm");radii.Add(r,parameter);}
                        var dim=d.FamilyCreate.NewRadialDimension(side,arc.Reference,arc.Evaluate(.5,true));dim.FamilyLabel=parameter;
                    }
                }
                d.Regenerate();var solid=e.get_Geometry(new Options{ComputeReferences=true}).OfType<Solid>().First(s=>s.Volume>0);
                foreach(var face in solid.Faces.Cast<Face>().OfType<PlanarFace>().Where(f=>Math.Abs(f.FaceNormal.Y)>.99))
                    d.FamilyCreate.NewAlignment(g.Plan,(face.FaceNormal.Y>0?p1:p0).GetReference(),face.Reference);
            }
            internal void Build()
            {
                var outer=Loop(false);var inner=Loop(true);
                var offsets=new[]{"20 mm","單梯寬度 - 90 mm","單梯寬度 + 20 mm","單梯寬度 * 2 - 90 mm"};
                for(int i=0;i<offsets.Length;i++)
                {
                    Make(outer,inner,offsets[i],Add(offsets[i],70),"扶手材質","CAD連續圓弧扶手_"+(i+1));
                    Make(inner,null,Add(offsets[i],25),Add(offsets[i],45),"側板材質","CAD連動護板_"+(i+1));
                }
            }
        }
    }
}
