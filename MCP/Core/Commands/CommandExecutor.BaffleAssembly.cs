#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NGeometry = NetTopologySuite.Geometries.Geometry;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        private const string BaffleAppId = "RevitMCP.BaffleAssembly.v1";
        private sealed class BaffleMember
        {
            public string Role;
            public XYZ Origin, Along, Across;
            public double Length, Width, Height, Thickness;
            public string Support;
            public List<Solid> Solids;
        }
        // Millimetres throughout the layout; convert only at the DB geometry boundary.
        private static Solid BafflePlate(XYZ origin, XYZ u, XYZ v, double length, double width, double thickness, ElementId material)
        {
            var p = new[] { origin, origin + u * length, origin + u * length + v * width, origin + v * width };
            var loop = new CurveLoop();
            for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(p[i] / 304.8, p[(i + 1) % 4] / 304.8));
            return GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, u.CrossProduct(v), thickness / 304.8,
                new SolidOptions(material, ElementId.InvalidElementId));
        }
        private static List<Solid> BaffleMemberSolids(BaffleMember m, ElementId material = null)
        {
            var o = m.Origin; var u = m.Along; var v = m.Across; var z = u.CrossProduct(v);
            double l = m.Length, w = m.Width, h = m.Height, t = m.Thickness;
            var s = new List<Solid>();
            Solid Plate(XYZ p,XYZ a,XYZ b,double length,double width,double thickness) =>
                BafflePlate(p,a,b,length,width,thickness,material ?? ElementId.InvalidElementId);
            if (m.Role == "Baffle")
            {
                s.Add(Plate(o, u, v, l, w, t));
                s.Add(Plate(o + z * h, u, -z, l, h - t, t));
                s.Add(Plate(o + v * (w - t) + z * h, u, -z, l, h - t, t));
                // Closed end caps; no overlaps with the two longitudinal sides or base.
                s.Add(Plate(o + v * t + z * t, v, z, w - 2 * t, h - t, t));
                s.Add(Plate(o + u * (l - t) + v * t + z * t, v, z, w - 2 * t, h - t, t));
            }
            else if (m.Role == "Hat")
            {
                s.Add(Plate(o + v * 13, u, v, l, 40, t));
                s.Add(Plate(o + v * 13 + z * h, u, -z, l, h - t, t));
                s.Add(Plate(o + v * (53 - t) + z * h, u, -z, l, h - t, t));
                s.Add(Plate(o + z * (h - t), u, v, l, 13, t));
                s.Add(Plate(o + v * 53 + z * (h - t), u, v, l, 13, t));
            }
            else // C channel, also used vertically for the hanger.
            {
                s.Add(Plate(o, u, v, l, w, t));
                s.Add(Plate(o + z * (h - t), u, v, l, w, t));
                s.Add(Plate(o + z * (h - t), u, -z, l, h - 2 * t, t));
            }
            if (s.Any(x => x.Volume <= 0)) throw new InvalidOperationException("Thin plate has no volume.");
            return s;
        }
        private sealed class BaffleSupport
        {
            public string Key;
            public Solid Solid;
        }
        private object CreateBaffleAssembly(JObject args)
        {
            var doc = _uiApp.ActiveUIDocument.Document;
            var cfg = args["baffleAssembly"] as JObject ?? throw new ArgumentException("baffleAssembly must be an object.");
            var source = doc.GetElement(new ElementId(FramingFloorId(args, "ceilingId"))) as Ceiling
                ?? throw new ArgumentException("Source ceiling missing.");
            if (source.GroupId != ElementId.InvalidElementId || source.DesignOption != null)
                throw new ArgumentException("Grouped/design-option ceilings unsupported.");
            var box = source.get_BoundingBox(null) ?? throw new ArgumentException("Source geometry missing.");
            double baseZ = box.Min.Z * 304.8;
            var compound = (doc.GetElement(source.GetTypeId()) as CeilingType)?.GetCompoundStructure();
            if (compound == null || Math.Abs((box.Max.Z - box.Min.Z - compound.GetWidth()) * 304.8) > 0.1)
                throw new ArgumentException("Only horizontal uniform compound ceilings supported.");
            var footprint = FramingFloorFootprint(source, box.Min.Z - 1, box.Max.Z + 1);
            string mode = (string)cfg["mode"] ?? "inspect";
            var existing = new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>()
                .Where(x => x.ApplicationId == BaffleAppId && x.ApplicationDataId.StartsWith(source.UniqueId + ":", StringComparison.Ordinal)).ToList();
            var boundaries = new JArray(PlanarFloorRegions.Polygons(footprint).Select(p => new JObject {
                ["OuterMm"] = FramingFloorCoordinates(p.ExteriorRing.Coordinates),
                ["HolesMm"] = new JArray(Enumerable.Range(0,p.NumInteriorRings).Select(i => FramingFloorCoordinates(p.GetInteriorRingN(i).Coordinates))) }));
            if (mode == "inspect") return new { Mode = mode, RevitVersion = doc.Application.VersionNumber,
                SourceId = source.Id.GetIdValue(), SourceUniqueId = source.UniqueId, BottomMm = baseZ,
                AreaM2 = footprint.Area / 1e6, Boundaries = boundaries, ShortCurveToleranceMm = doc.Application.ShortCurveTolerance * 304.8,
                ExistingIds = existing.Select(x => x.Id.GetIdValue()).ToList(), Representation = "DirectShape individual physical members; source retained" };
            if (mode != "build") throw new ArgumentException("mode must be inspect or build.");
            if (cfg["directionDegrees"] == null) throw new ArgumentException("Explicit baffle directionDegrees required after inspecting the footprint.");
            double angle = FramingFloorNumber(cfg,"directionDegrees",0,-360,360) * Math.PI / 180;
            var u = new XYZ(Math.Cos(angle), Math.Sin(angle), 0); var v = new XYZ(-Math.Sin(angle), Math.Cos(angle), 0);
            var origin = new XYZ(box.Min.X * 304.8, box.Min.Y * 304.8, 0);
            var local = new AffineTransformation(u.X,u.Y,-origin.DotProduct(u),v.X,v.Y,-origin.DotProduct(v)).Transform(footprint);
            double tb = FramingFloorNumber(cfg,"baffleThicknessMm",0.5,0.1,5), tc = FramingFloorNumber(cfg,"channelThicknessMm",1,0.1,5),
                th = FramingFloorNumber(cfg,"hatThicknessMm",0.6,0.1,5), bp = FramingFloorNumber(cfg,"baffleSpacingMm",200,60,2000),
                hp = FramingFloorNumber(cfg,"hatSpacingMm",1200,100,3000), cp = FramingFloorNumber(cfg,"channelSpacingMm",1200,100,3000),
                vp = FramingFloorNumber(cfg,"hangerSpacingMm",900,100,3000), inset = FramingFloorNumber(cfg,"edgeCenterMm",100,25,1000);
            bool mt07a = (string)cfg["profile"] == "MT-07A";
            double boardWidth = mt07a ? 100 : 50;
            double boardHeight = mt07a ? 550 : 150;
            bool write = FramingFloorFlag(args,"apply",false) && !FramingFloorFlag(args,"dryRun",true);
            var anchors=cfg["replaceVerticalZoneAnchors"] as JArray;
            var replaceIds=new List<ElementId>();
            if(anchors!=null)
            {
                var masks=cfg["layoutZones"] as JArray;
                if(masks==null || masks.Count!=anchors.Count || anchors.Count==0 || anchors.Count>32)
                    throw new ArgumentException("Each replacement zone needs a current vertical baffle anchor.");
                var patches=new List<NGeometry>();
                for(int i=0;i<masks.Count;i++)
                {
                    var z=(JObject)masks[i];
                    var rect=footprint.Factory.ToGeometry(new Envelope((double)z["minX"],(double)z["maxX"],(double)z["minY"],(double)z["maxY"]));
                    var patch=PlanarFloorRegions.Union(PlanarFloorRegions.Polygons(footprint.Intersection(rect)));
                    var anchor=existing.SingleOrDefault(e=>e.Id.GetIdValue()==(long)anchors[i]);
                    if(anchor==null || !anchor.Name.StartsWith("CL06_Baffle_") || !(bool)z["alongX"])throw new ArgumentException("Unexpected anchor or orientation.");
                    var ab=anchor.get_BoundingBox(null);
                    if(ab.Max.Y-ab.Min.Y<=ab.Max.X-ab.Min.X)throw new ArgumentException("Anchor already horizontal.");
                    var found=false;
                    foreach(var old in existing)
                    {
                        var bb=old.get_BoundingBox(null);
                        var xy=(bb.Min+bb.Max)*(304.8/2);
                        if(!patch.Covers(patch.Factory.CreatePoint(new Coordinate(xy.X,xy.Y))))continue;
                        if(old.GroupId!=ElementId.InvalidElementId || old.Pinned || replaceIds.Contains(old.Id))
                            throw new InvalidOperationException("Grouped, pinned or ambiguous replacement member.");
                        if(old.Name.StartsWith("CL06_Baffle_") && bb.Max.Y-bb.Min.Y<=bb.Max.X-bb.Min.X)
                            throw new InvalidOperationException("Horizontal baffle inside proposed replacement zone.");
                        replaceIds.Add(old.Id);
                        if(old.Id==anchor.Id)found=true;
                    }
                    if(!found)throw new ArgumentException("Anchor outside its zone.");
                    patches.Add(patch);
                }
                footprint=PlanarFloorRegions.Union(patches);
            }
            var fullIds=cfg["replaceSourceMembers"] as JArray;
            var priorGroups=new List<Group>();
            var requestedGroup=(string)cfg["groupName"];
            if(requestedGroup!=null && (fullIds==null || string.IsNullOrWhiteSpace(requestedGroup)))
                throw new ArgumentException("A named replacement group requires an exact source member set.");
            bool repin=FramingFloorFlag(cfg,"unpinAndPinReplacementGroup",false);
            if(repin && (fullIds==null || requestedGroup==null))throw new ArgumentException("Exact source members and replacement group name required.");
            if(fullIds!=null)
            {
                var expected=new HashSet<long>(fullIds.Values<long>());
                if(anchors!=null || expected.Count!=fullIds.Count ||
                    !expected.SetEquals(existing.Select(e=>(long)e.Id.GetIdValue())))
                    throw new InvalidOperationException("Source members changed. Refresh inspect before replacing.");
                if(existing.Any(e=>(e.Pinned && !repin) || e.DesignOption!=null))throw new InvalidOperationException("Pinned or design option member.");
                foreach(var gid in existing.Select(e=>e.GroupId).Where(id=>id!=ElementId.InvalidElementId).Distinct())
                {
                    var g=doc.GetElement(gid) as Group;
                    if(g==null || (g.Pinned && !repin) || g.GroupId!=ElementId.InvalidElementId ||
                        !g.GetMemberIds().All(id=>expected.Contains(id.GetIdValue())))throw new InvalidOperationException("Group contains external members or cannot be replaced.");
                    priorGroups.Add(g);
                }
                replaceIds.AddRange(existing.Select(e=>e.Id));
            }
            ElementId newGroupId=ElementId.InvalidElementId;
            if (fullIds==null && anchors==null && existing.Count > 0) throw new InvalidOperationException("Assembly already exists; duplicate build refused. Inspect ExistingIds.");
            var members = new List<BaffleMember>(); var shortPieces = new JArray();
            XYZ World(double x,double y,double z) => origin + u*x + v*y + XYZ.BasisZ*z;
            var env = local.EnvelopeInternal;
            // A single explicit lattice, edgeCenterMm from local minima. Far-edge residuals are reported.
            void Rows(string role,bool xAxis,double pitch,double width,double height,double t,double z,bool fromMax=false,double? offset=null)
            {
                double min = xAxis ? env.MinY : env.MinX, max = xAxis ? env.MaxY : env.MaxX;
                double first=offset??inset, last=offset.HasValue?width/2:inset;
                int count = (int)Math.Floor((max-min-first-last)/pitch)+1;
                if(count > 20000) throw new ArgumentException("Too many members.");
                for(int row=0;row<count;row++)
                {
                    double station=fromMax?max-first-row*pitch:min+first+row*pitch;
                    foreach(var interval in BaffleLayout.FullWidthIntervals(local,xAxis,station,width))
                    {
                        double length=interval.Item2-interval.Item1;
                        if(length <= Math.Max(2*t+1,doc.Application.ShortCurveTolerance*304.8+0.01))
                        { shortPieces.Add(new JObject{["Role"]=role,["LengthMm"]=length}); continue; }
                        var along=xAxis?u:v; var across=XYZ.BasisZ.CrossProduct(along);
                        var center=xAxis?World(interval.Item1,station,z):World(station,interval.Item1,z);
                        members.Add(new BaffleMember{Role=role,Origin=center-across*(width/2),Along=along,Across=across,Length=length,Width=width,Height=height,Thickness=t});
                    }
                }
            }
            void Zone(bool alongX,bool reverseHat=false)
            {
                env=local.EnvelopeInternal;
                var frameFootprint = local;
                if (mt07a)
                {
                    local = local.Buffer(-100);
                    if (local.IsEmpty) throw new InvalidOperationException("No board footprint after wall clearance.");
                    env = local.EnvelopeInternal;
                }
                Rows("Baffle",alongX,bp,boardWidth,boardHeight,tb,baseZ,FramingFloorFlag(cfg,"baffleFromMax",false),mt07a ? (double?)(boardWidth/2) : null);
                local = frameFootprint;
                env = local.EnvelopeInternal;
                JObject offsets=null;
                if(cfg["componentRailOffsets"] is JArray offsetsList){
                    if(!alongX || Math.Abs(angle)>1e-9)throw new ArgumentException("World horizontal layout required for rail offsets.");
                    offsets=offsetsList.OfType<JObject>().Single(o=>Math.Abs((double)o["minX"]-(origin.X+env.MinX))<0.05);
                }
                Rows("Hat",!alongX,hp,66,25,th,baseZ+boardHeight,reverseHat,offsets==null?(double?)null:FramingFloorNumber(offsets,"hat",100,33,hp));
                Rows("Channel",alongX,cp,12,38,tc,baseZ+boardHeight+25,false,offsets==null?(double?)null:FramingFloorNumber(offsets,"channel",100,6,cp));
            }
            if(cfg["layoutZones"] is JArray zones)
            {
                if(zones.Count<1 || zones.Count>32 || Math.Abs(angle)>1e-10 || cfg["straightReturnXmm"]!=null)
                    throw new ArgumentException("Use 1..32 world XY zones, directionDegrees=0, without straightReturnXmm.");
                var covered=new List<NGeometry>(); var directions=new List<bool>(); var reversed=new List<NGeometry>();
                foreach(JObject zone in zones)
                {
                    double D(string k)=>zone[k]==null?throw new ArgumentException("Missing "+k):FramingFloorNumber(zone,k,0,-1e9,1e9);
                    double x0=D("minX"),x1=D("maxX"),y0=D("minY"),y1=D("maxY");
                    if(x0>=x1 || y0>=y1 || zone["alongX"]?.Type!=JTokenType.Boolean)throw new ArgumentException("Invalid zone.");
                    var rect=footprint.Factory.ToGeometry(new Envelope(x0,x1,y0,y1));
                    var area=PlanarFloorRegions.Union(PlanarFloorRegions.Polygons(footprint.Intersection(rect)));
                    if(area.IsEmpty || covered.Any(other=>other.Intersection(area).Area>0.01))throw new ArgumentException("Empty or overlapping zone.");
                    covered.Add(area);
                    directions.Add((bool)zone["alongX"]); if(FramingFloorFlag(zone,"hatFromMax",false))reversed.Add(area);

                }
                if(Math.Abs(covered.Sum(g=>g.Area)-footprint.Area)>1)throw new ArgumentException("Zone coverage incomplete.");
                foreach(bool axis in directions.Distinct())
                foreach(var piece in PlanarFloorRegions.Polygons(PlanarFloorRegions.Union(covered.Where((g,i)=>directions[i]==axis))))
                {
                    local=AffineTransformation.TranslationInstance(-origin.X,-origin.Y).Transform(piece);
                    Zone(axis,reversed.Any(g=>g.Intersection(piece).Area>0.01));
                }
            }
            else if(cfg["straightReturnXmm"]!=null)
            {
                if(Math.Abs(angle)>1e-10)throw new ArgumentException("Straight X return requires directionDegrees=0.");
                double split=FramingFloorNumber(cfg,"straightReturnXmm",0,box.Min.X*304.8,box.Max.X*304.8)-origin.X;
                var whole=local;var bounds=whole.EnvelopeInternal;
                NGeometry Portion(double x0,double x1)=>whole.Intersection(whole.Factory.ToGeometry(new Envelope(x0,x1,bounds.MinY,bounds.MaxY)));
                local=Portion(bounds.MinX,split);
                if(local.Area<=0)throw new ArgumentException("Empty first zone.");
                Zone(true);
                local=Portion(split,bounds.MaxX);
                if(local.Area<=0)throw new ArgumentException("Empty return zone.");
                Zone(false);
            }
            else Zone(true);
            if(members.Count==0 || members.Count>20000) throw new InvalidOperationException("Empty or oversized assembly.");
            if(shortPieces.Count>0) throw new InvalidOperationException("Short clipped pieces require review: "+shortPieces);
            bool Crosses(BaffleMember a,BaffleMember b)
            {
                if(Math.Abs(a.Along.DotProduct(b.Along))>0.000001)return false;
                var ac=a.Origin+a.Across*(a.Width/2); var bc=b.Origin+b.Across*(b.Width/2);
                double pa=(bc-ac).DotProduct(a.Along),pb=(ac-bc).DotProduct(b.Along);
                return pa>=0 && pa<=a.Length && pb>=0 && pb<=b.Length;
            }
            // At clipped ends a regular grid may miss a short member. Add one
            // perpendicular support through its midpoint, clipped to that same span.
            if (mt07a)
            {
                if (cfg["layoutZones"] != null || cfg["straightReturnXmm"] != null)
                    throw new ArgumentException("MT-07A requires a single layout direction.");
                foreach (var role in new[] { "Baffle", "Hat" })
                foreach (var part in members.Where(m => m.Role == role).ToList())
                {
                    bool needsHat = role == "Baffle";
                    string supportRole = needsHat ? "Hat" : "Channel";
                    if (members.Any(m => m.Role == supportRole && Crosses(part, m))) continue;
                    var mid = part.Origin + part.Along * (part.Length/2) + part.Across * (part.Width/2) - origin;
                    double station = mid.DotProduct(needsHat ? u : v);
                    double position = mid.DotProduct(needsHat ? v : u);
                    double width = needsHat ? 66 : 12;
                    foreach (var interval in BaffleLayout.FullWidthIntervals(local,!needsHat,station,width))
                    {
                        if (position < interval.Item1 || position > interval.Item2) continue;
                        var along = needsHat ? v : u;
                        var across = XYZ.BasisZ.CrossProduct(along);
                        double z = baseZ + boardHeight + (needsHat ? 0 : 25);
                        var start = needsHat ? World(station,interval.Item1,z) : World(interval.Item1,station,z);
                        members.Add(new BaffleMember { Role=supportRole, Along=along, Across=across,
                            Origin=start-across*(width/2), Length=interval.Item2-interval.Item1,
                            Width=width, Height=needsHat ? 25 : 38, Thickness=needsHat ? th : tc });
                    }
                }
            }
            var omit=cfg["omitUnsupportedBaffle"] as JObject;
            if(omit!=null)
            {
                double Required(string key)
                {
                    if(omit[key]==null)throw new ArgumentException("Missing baffle identity: "+key);
                    return FramingFloorNumber(omit,key,0,-1e9,1e9);
                }
                var originMm=new XYZ(Required("x"),Required("y"),Required("z"));
                double lengthMm=Required("lengthMm");
                var matches=members.Where(m=>m.Role=="Baffle" && m.Origin.DistanceTo(originMm)<0.01 &&
                    Math.Abs(m.Length-lengthMm)<0.01 && !members.Any(q=>q.Role=="Hat" && Crosses(m,q))).ToList();
                if(matches.Count!=1)throw new InvalidOperationException("Expected exactly one matching unsupported baffle. Refresh preview.");
                members.Remove(matches[0]);
            }
            var connectionReview=members.Where(m=>m.Role=="Baffle" || m.Role=="Hat").Select(m=>new {
                m.Role, m.Length, OriginMm=new[]{m.Origin.X,m.Origin.Y,m.Origin.Z},
                Crossings=members.Count(q=>q.Role==(m.Role=="Baffle"?"Hat":"Channel") && Crosses(m,q))
            }).Where(m=>m.Crossings<2).ToList();
            if(write && connectionReview.Any(m=>m.Crossings==0))
                throw new InvalidOperationException("Unconnected edge pieces require a revised support layout before apply.");
            View hideView=null;
            if(cfg["hideSourceInViewId"]!=null)
            {
                hideView=doc.GetElement(new ElementId(FramingFloorId(cfg,"hideSourceInViewId"))) as View;
                if(hideView==null || hideView.IsTemplate || !source.CanBeHidden(hideView))throw new ArgumentException("Source cannot be hidden in the requested view.");
            }
            var supports=new List<BaffleSupport>();
            var phase=source.CreatedPhaseId;
            void ReadSupports(Document sd,Transform transform,string prefix)
            {
                var filter=new ElementMulticategoryFilter(new[]{BuiltInCategory.OST_Floors,BuiltInCategory.OST_StructuralFraming});
                foreach(var element in new FilteredElementCollector(sd).WherePasses(filter).WhereElementIsNotElementType())
                {
                    if(element.DesignOption!=null) continue;
                    if(sd==doc && phase!=ElementId.InvalidElementId)
                    { var status=element.GetPhaseStatus(phase); if(status!=ElementOnPhaseStatus.New && status!=ElementOnPhaseStatus.Existing) continue; }
                    var eb=element.get_BoundingBox(null); if(eb==null)continue;
                    var corners=new List<XYZ>();
                    foreach(double x in new[]{eb.Min.X,eb.Max.X}) foreach(double y in new[]{eb.Min.Y,eb.Max.Y}) foreach(double z in new[]{eb.Min.Z,eb.Max.Z}) corners.Add(transform.OfPoint(new XYZ(x,y,z)));
                    if(corners.Max(p=>p.Z)<(baseZ+boardHeight+63)/304.8 || corners.Min(p=>p.Z)>(baseZ+10000)/304.8 ||
                        corners.Max(p=>p.X)<box.Min.X || corners.Min(p=>p.X)>box.Max.X || corners.Max(p=>p.Y)<box.Min.Y || corners.Min(p=>p.Y)>box.Max.Y) continue;
                    foreach(var solid in FramingFloorSolids(element.get_Geometry(new Options{DetailLevel=ViewDetailLevel.Fine})))
                        supports.Add(new BaffleSupport{Key=prefix+element.UniqueId,Solid=SolidUtils.CreateTransformed(solid,transform)});
                }
            }
            ReadSupports(doc,Transform.Identity,"host:");
            // Links are opt-in because their phase mapping cannot be inferred from the host source phase.
            var linkIds=cfg["supportLinkIds"] as JArray;
            if(linkIds!=null) foreach(long id in linkIds.Values<long>().Distinct())
            { var link=doc.GetElement(new ElementId(id)) as RevitLinkInstance ?? throw new ArgumentException("Support link missing.");
              ReadSupports(link.GetLinkDocument() ?? throw new ArgumentException("Support link unloaded."),link.GetTotalTransform(),link.UniqueId+":"); }
            Tuple<double,string> NearestSupport(XYZ p)
            {
                double top=double.PositiveInfinity; string key=null;
                using(var line=Line.CreateBound((p+XYZ.BasisZ*0.01)/304.8,new XYZ(p.X,p.Y,baseZ+10000)/304.8))
                using(var options=new SolidCurveIntersectionOptions())
                foreach(var s in supports)
                using(var hit=s.Solid.IntersectWithCurve(line,options))
                    for(int k=0;k<hit.SegmentCount;k++)using(var segment=hit.GetCurveSegment(k))
                    { double bottom=Math.Min(segment.GetEndPoint(0).Z,segment.GetEndPoint(1).Z)*304.8;
                      if(bottom<top){top=bottom;key=s.Key;} }
                return Tuple.Create(top,key);
            }
            var missing=new JArray();
            foreach(var rail in members.Where(m=>m.Role=="Channel").ToList())
            {
                int count=Math.Max(1,(int)Math.Ceiling(rail.Length/vp));
                double end=(rail.Length-(count-1)*vp)/2;
                for(int i=0;i<count;i++)
                {
                    var p=rail.Origin+rail.Along*(end+i*vp)+rail.Across*(rail.Width/2)+XYZ.BasisZ*rail.Height;
                    var probes=new List<Tuple<double,string>>();
                    foreach(double a in new[]{-18.999,0,18.999}) foreach(double b in new[]{6.001,12,17.999})
                        probes.Add(NearestSupport(p+rail.Along*a+rail.Across*b));
                    double top=probes.Min(q=>q.Item1);string key=probes[0].Item2;
                    if(probes.Any(q=>double.IsInfinity(q.Item1) || q.Item2!=key || Math.Abs(q.Item1-top)>0.1) || top-p.Z<40)
                    {missing.Add(new JObject{["X"]=p.X,["Y"]=p.Y,["StartZ"]=p.Z});continue;}
                    // Channel hangs adjacent to the horizontal rail, extends down over its full height.
                    var hangerOrigin=p+rail.Along*19-XYZ.BasisZ*38+rail.Across*6;
                    members.Add(new BaffleMember{Role="Hanger",Origin=hangerOrigin,Along=XYZ.BasisZ,Across=rail.Across,
                        Length=top-hangerOrigin.Z,Width=12,Height=38,Thickness=tc,Support=key});
                }
            }
            if(missing.Count>0 && !FramingFloorFlag(cfg,"skipUnresolvedHangers",false)) return new { Success=false,Applied=false,Reason="No unambiguous overhead support at hanger locations; no model changes.",MissingSupports=missing,Boundaries=boundaries };
            // Validate actual thin extrusion solids before touching the document. No ShortCurveTolerance-based thickening.
            foreach(var m in members) m.Solids=BaffleMemberSolids(m);
            var normalized=(JObject)cfg.DeepClone();
            string token=PlanarFloorRegions.Hash(doc.ProjectInformation.UniqueId+source.UniqueId+footprint.AsText()+baseZ.ToString("R",CultureInfo.InvariantCulture)+normalized.ToString(Newtonsoft.Json.Formatting.None)+
                string.Join(";",members.Select(m=>m.Role+":"+m.Origin+":"+m.Length.ToString("R",CultureInfo.InvariantCulture)+":"+m.Support)));
            if(replaceIds.Count>0)token=PlanarFloorRegions.Hash(token+":"+string.Join(",",replaceIds.Select(id=>id.GetIdValue()).OrderBy(i=>i)));
            if(write && (string)args["previewToken"]!=token)throw new ArgumentException("Matching previewToken required.");
            var ids=new List<ElementId>();
            using(var group=new TransactionGroup(doc,"Abby baffle ceiling assembly"))
            {
                group.Start();
                try
                {
                    using(var tx=new Transaction(doc,"Build physical baffles and suspension"))
                    {
                        tx.Start();
                        var handling=tx.GetFailureHandlingOptions();handling.SetFailuresPreprocessor(new FramingFloorFailures());tx.SetFailureHandlingOptions(handling);
                        foreach(var oldGroup in priorGroups){
                            if(repin && oldGroup.Pinned)oldGroup.Pinned=false;
                            oldGroup.UngroupMembers();
                        }
                        if(repin)foreach(var id in replaceIds){var e=doc.GetElement(id);if(e.Pinned)e.Pinned=false;}
                        if(replaceIds.Count>0 && !new HashSet<ElementId>(doc.Delete(replaceIds)).SetEquals(replaceIds))
                            throw new InvalidOperationException("Deletion would affect additional elements. Rolled back.");
                        var materials=new Dictionary<string,ElementId>();
                        foreach(var role in new[]{"Baffle","Hat","Channel","Hanger"})
                        { var id=Material.Create(doc,"BaffleAssembly_"+source.Id.GetIdValue()+"_"+role+"_"+Guid.NewGuid().ToString("N").Substring(0,6));
                          ((Material)doc.GetElement(id)).Color=role=="Hat"?new Color(35,35,35):new Color(180,180,180);materials[role]=id; }
                        foreach(var m in members)
                        {
                            var ds=DirectShape.CreateElement(doc,new ElementId(BuiltInCategory.OST_GenericModel));
                            ds.ApplicationId=BaffleAppId;ds.ApplicationDataId=source.UniqueId+":"+(anchors==null?"":token+":")+ids.Count;
                            ds.Name=(mt07a ? "MT-07A_" : "CL06_")+m.Role+"_t"+m.Thickness.ToString(CultureInfo.InvariantCulture);
                            if(source.CreatedPhaseId!=ElementId.InvalidElementId)
                                ds.get_Parameter(BuiltInParameter.PHASE_CREATED)?.Set(source.CreatedPhaseId);
                            if(source.DemolishedPhaseId!=ElementId.InvalidElementId)
                                ds.get_Parameter(BuiltInParameter.PHASE_DEMOLISHED)?.Set(source.DemolishedPhaseId);
                            var geometry=new List<GeometryObject>();
                            foreach(var solid in BaffleMemberSolids(m,materials[m.Role]))
                            { // Native extrusion solids retain the dedicated material.
                              geometry.Add(solid); }
                            ds.SetShape(geometry);
                            ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(new JObject{
                                ["Source"]=source.UniqueId,["Role"]=m.Role,["LengthMm"]=m.Length,["ThicknessMm"]=m.Thickness,["Support"]=m.Support}.ToString(Newtonsoft.Json.Formatting.None));
                            ids.Add(ds.Id);
                        }
                        if(requestedGroup!=null)
                        {
                            doc.Regenerate();
                            var grouped=doc.Create.NewGroup(ids);
                            grouped.GroupType.Name=requestedGroup;
                            newGroupId=grouped.Id; if(repin)grouped.Pinned=true;
                            doc.Regenerate();
                            if(!new HashSet<ElementId>(grouped.GetMemberIds()).SetEquals(ids))throw new InvalidOperationException("Group membership mismatch.");
                        }
                        if(hideView!=null && !source.IsHidden(hideView))hideView.HideElements(new[]{source.Id});
                        doc.Regenerate();
                        if(tx.Commit()!=TransactionStatus.Committed)throw new InvalidOperationException("Build transaction failed.");
                    }
                    // Independent committed geometry readback while group can still roll back.
                    for(int i=0;i<ids.Count;i++)
                    {
                        var solids=FramingFloorSolids(doc.GetElement(ids[i]).get_Geometry(new Options{DetailLevel=ViewDetailLevel.Fine})).ToList();
                        double expected=members[i].Solids.Sum(s=>s.Volume), actual=solids.Sum(s=>s.Volume);
                        if(solids.Count==0 || Math.Abs(actual-expected)>Math.Max(1e-9,expected*1e-6))throw new InvalidOperationException("Post-commit geometry volume verification failed.");
                        var corners=new List<XYZ>();
                        foreach(var solid in members[i].Solids)
                        {
                            var bb=solid.GetBoundingBox();
                            foreach(double x in new[]{bb.Min.X,bb.Max.X})foreach(double y in new[]{bb.Min.Y,bb.Max.Y})foreach(double z in new[]{bb.Min.Z,bb.Max.Z})
                                corners.Add(bb.Transform.OfPoint(new XYZ(x,y,z)));
                        }
                        var actualBox=doc.GetElement(ids[i]).get_BoundingBox(null);
                        var expectedMin=new XYZ(corners.Min(p=>p.X),corners.Min(p=>p.Y),corners.Min(p=>p.Z));
                        var expectedMax=new XYZ(corners.Max(p=>p.X),corners.Max(p=>p.Y),corners.Max(p=>p.Z));
                        if(actualBox==null || actualBox.Min.DistanceTo(expectedMin)*304.8>0.1 || actualBox.Max.DistanceTo(expectedMax)*304.8>0.1)
                            throw new InvalidOperationException("Post-commit position/size verification failed.");
                    }
                    if(repin && !doc.GetElement(newGroupId).Pinned)throw new InvalidOperationException("Replacement group pin verification failed.");
                    if(write){if(group.Assimilate()!=TransactionStatus.Committed)throw new InvalidOperationException("Assembly group did not commit.");}
                    else group.RollBack();
                }
                catch{if(group.GetStatus()==TransactionStatus.Started)group.RollBack();throw;}
            }
            return new { Success=true,Applied=write,PreviewToken=token,VerifiedMembers=members.Count,
                GroupPinVerified=repin,CreatedGroupId=write && newGroupId!=ElementId.InvalidElementId?(long?)newGroupId.GetIdValue():null,ReplacedIds=replaceIds.Select(i=>i.GetIdValue()).ToList(),OmittedUnsupportedBaffle=omit,MissingSupports=missing,SkippedHangerCount=missing.Count,EdgeConnectionReview=connectionReview,Counts=members.GroupBy(m=>m.Role).ToDictionary(g=>g.Key,g=>g.Count()),
                CreatedIds=write?ids.Select(id=>(long)id.GetIdValue()).ToList():new List<long>(),
                BottomMm=baseZ,ActualBaffleThicknessMm=tb,ActualChannelThicknessMm=tc,ActualHatThicknessMm=th,
                SourceRetained=true,SourceHidden=write && hideView!=null,HiddenInViewId=hideView?.Id.GetIdValue(),Representation="Individual DirectShape members, not parametric loadable families",
                FarEdgeBaffleCenterMm=(env.MaxY-env.MinY-2*inset)%bp+inset,
                SupportReferences=members.Where(m=>m.Support!=null).Select(m=>m.Support).Distinct().ToList() };
        }
    }
}
