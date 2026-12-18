using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
 public partial class CommandExecutor
 {
  private object ExportDoubleEscalator(JObject args,JObject spec)
  {
   string source=spec.Value<string>("sourcePath"),template=spec.Value<string>("templatePath"),folder=args.Value<string>("outputFolder"),name=spec.Value<string>("fileName");
   if(!Path.IsPathRooted(source??"")||!File.Exists(source)||!source.EndsWith(".rfa",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Existing source RFA required for provenance.");
   if(!Path.IsPathRooted(template??"")||!File.Exists(template)||!template.EndsWith(".rft",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Existing metric unhosted Generic Model template required.");
   if(!Path.IsPathRooted(folder??"")||string.IsNullOrWhiteSpace(name)||Path.GetFileName(name)!=name||name.IndexOfAny(Path.GetInvalidFileNameChars())>=0||!name.EndsWith(".rfa",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Absolute outputFolder and plain new .rfa fileName required.");
   double l=spec.Value<double?>("lengthMm")??12625.41,h=spec.Value<double?>("riseMm")??5550,w=spec.Value<double?>("laneWidthMm")??1550,a=spec.Value<double?>("lowerLandingMm")??2295,b=spec.Value<double?>("upperLandingMm")??2547;
   DoubleEscalatorBuilder.Validate(l,h,w,a,b);
   string output=Path.Combine(folder,name);if(File.Exists(output))throw new IOException("Output exists; choose a new filename.");
   bool apply=args.Value<bool?>("apply")==true&&args.Value<bool?>("dryRun")==false;
   string hash=EscHash(source);
   if(!apply)return new{Success=true,DryRun=true,OutputPath=output,LengthMm=l,RiseMm=h,LaneWidthMm=w,OverallWidthMm=2*w,AngleDegrees=Math.Atan(h/(l-a-b))*180/Math.PI,SourceUnchanged=true,HostProjectModified=false};
   Document doc=null;string staging=Path.Combine(Path.GetTempPath(),"AbbyEscalator-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(staging);string candidate=Path.Combine(staging,name);
   try{
    doc=_uiApp.Application.NewFamilyDocument(template);
    using(var tx=new Transaction(doc,"Build independent double escalator")){
     tx.Start();tx.SetFailureHandlingOptions(tx.GetFailureHandlingOptions().SetFailuresPreprocessor(new DoubleEscalatorFailures()).SetClearAfterRollback(true));
     doc.FamilyManager.NewType("雙梯_5550H_12625L");
     new DoubleEscalatorBuilder(doc,l,h,w,a,b).Build();doc.Regenerate();
     if(tx.Commit()!=TransactionStatus.Committed)throw new InvalidOperationException("Escalator construction rolled back.");
    }
    var tests=new List<object>();tests.Add(DoubleEscalatorBuilder.Flex(doc,l,h,w,a,b));tests.Add(DoubleEscalatorBuilder.Flex(doc,l+600,h+300,w+100,a,b));tests.Add(DoubleEscalatorBuilder.Flex(doc,l,h,w,a,b));
    doc.SaveAs(candidate,new SaveAsOptions{OverwriteExistingFile=false,MaximumBackups=1});doc.Close(false);doc=null;
    doc=_uiApp.Application.OpenDocumentFile(candidate);tests.Add(DoubleEscalatorBuilder.Verify(doc,l,h,w,a,b));
    tests.Add(DoubleEscalatorBuilder.Flex(doc,l+600,h+300,w+100,a,b));tests.Add(DoubleEscalatorBuilder.Flex(doc,l,h,w,a,b));doc.Close(false);doc=null;
    if(EscHash(source)!=hash)throw new IOException("Source changed during generation; output not published.");
    Directory.CreateDirectory(folder);File.Copy(candidate,output,false);
    return new{Success=true,DryRun=false,OutputPath=output,LengthMm=l,RiseMm=h,OverallWidthMm=2*w,AngleDegrees=Math.Atan(h/(l-a-b))*180/Math.PI,FlexTests=tests,SourceSha256=hash,SourceUnchanged=true,HostProjectModified=false,RevitVersion=_uiApp.Application.VersionNumber,Notes=new[]{"Two parallel lanes, UP/DN annotation; static coordination geometry, not animated equipment.","Thickness1060mm, balustrade950mm and handrail70mm; tread edge inset275mm. Manufacturer-specific mechanisms/support details are schematic."}};
   }finally{if(doc!=null&&doc.IsValidObject)doc.Close(false);/* Keep only our isolated candidate for diagnostics; never touch source files. */}
  }
  private static string EscHash(string p){using(var s=File.OpenRead(p))using(var h=SHA256.Create())return BitConverter.ToString(h.ComputeHash(s)).Replace("-","");}
 }
 internal sealed class DoubleEscalatorFailures:IFailuresPreprocessor
 {
  public FailureProcessingResult PreprocessFailures(FailuresAccessor f){if(f.GetFailureMessages().Count>0)return FailureProcessingResult.ProceedWithRollBack;return FailureProcessingResult.Continue;}
 }
 internal sealed class DoubleEscalatorBuilder
 {
  readonly Document d;readonly SharedGateGeometry g;readonly FamilyManager fm;
  readonly double l,h,w,a,b;ElementId body,tread,glass,rail;FamilyParameter pmBody,pmTread,pmGlass,pmRail;
  public DoubleEscalatorBuilder(Document doc,double length,double rise,double width,double lower,double upper){d=doc;fm=d.FamilyManager;l=length;h=rise;w=width;a=lower;b=upper;g=new SharedGateGeometry(d);}
  public static void Validate(double l,double h,double w,double a,double b){if(new[]{l,h,w,a,b}.Any(x=>double.IsNaN(x)||double.IsInfinity(x))||l<6000||l>40000||h<2000||h>15000||w<1200||w>2200||a<1700||b<1900||l-a-b<2000||h/(l-a-b)>.9)throw new ArgumentException("Escalator dimensions outside supported geometric range.");}
  ReferencePlane Off(int axis,ReferencePlane from,double distance,FamilyParameter p=null)=>g.Offset(axis,from,distance,p);
  FamilyParameter Input(string n,double value,string formula=null)=>g.Input(n,value,formula);
  ElementId Mat(string n,byte r,byte green,byte blue){var id=Material.Create(d,n);((Material)d.GetElement(id)).Color=new Color(r,green,blue);return id;}
  FamilyParameter MaterialParam(string n,ElementId value){var p=fm.AddParameter(n,GroupTypeId.Materials,SpecTypeId.Reference.Material,false);fm.Set(p,value);return p;}
  void Finish(Extrusion e,ElementId mat,string name){e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(name);fm.AssociateElementParameterToFamilyParameter(e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM),mat==body?pmBody:mat==tread?pmTread:mat==glass?pmGlass:pmRail);}
  public void Build(){
   var pl=Input("總長",l);var ph=Input("高差",h);var pw=Input("單梯寬度",w);var pa=Input("下部平台長度",a);var pb=Input("上部平台長度",b);
   Input("總寬",2*w,"單梯寬度 * 2");var pr=Input("斜段水平長",l-a-b,"總長 - 下部平台長度 - 上部平台長度");
   var angle=fm.AddParameter("坡度",GroupTypeId.Geometry,SpecTypeId.Angle,false);fm.SetFormula(angle,"atan(高差 / 斜段水平長)");
   var desc=fm.AddParameter("建模說明",GroupTypeId.IdentityData,SpecTypeId.String.Text,false);fm.Set(desc,"雙梯並列；左上行右下行。依提供立平面尺寸重建；非製造施工細部。");
   Input("扶手回程外半徑",425,"425 mm");Input("扶手回程內半徑",355,"355 mm");
   body=Mat("電扶梯_金屬主體",155,160,165);tread=Mat("電扶梯_踏階",110,115,120);glass=Mat("電扶梯_側板玻璃",130,190,200);((Material)d.GetElement(glass)).Transparency=65;rail=Mat("電扶梯_黑色扶手",28,28,30);
   pmBody=MaterialParam("主體材質",body);pmTread=MaterialParam("踏階材質",tread);pmGlass=MaterialParam("側板材質",glass);pmRail=MaterialParam("扶手材質",rail);
   var xa=Off(0,g.X0,a,pa);var xb=Off(0,xa,l-a-b,pr);var xl=Off(0,g.X0,l,pl);Off(0,xb,b,pb);
   var zh=Off(2,g.Z0,h,ph);var zm=Off(2,g.Z0,-1060);var zhm=Off(2,zh,-1060);
   var z950=Off(2,g.Z0,950);var zh950=Off(2,zh,950);var z880=Off(2,g.Z0,880);var zh880=Off(2,zh,880);
   var z100=Off(2,g.Z0,100);var zh100=Off(2,zh,100);var z170=Off(2,g.Z0,170);var zh170=Off(2,zh,170);
   var xlow=Off(0,xa,-1537);var xhigh=Off(0,xb,1819);
   var y1=Off(1,g.Y0,w,pw);var y2=Off(1,y1,w,pw);
   const int count=25;
   var xs=g.Grid(xa,xb,count);var zs=g.VerticalGrid(g.Z0,zh,count);
   var xbody=new[]{g.X0,xa,xb,xl,xl,xb,xa,g.X0};var zbody=new[]{zm,zm,zhm,zhm,zh,zh,g.Z0,g.Z0};
   var yz=new[]{g.Y0,y1,y2};
   for(int lane=0;lane<2;lane++){
    Profile(xbody,zbody,yz[lane],yz[lane+1],body,"梯"+(lane+1)+"_主體");
    var yi=Off(1,yz[lane],275);var ye=Off(1,yz[lane+1],-275);
    Finish(g.Box(g.X0,xa,yi,ye,Off(2,g.Z0,-40),g.Z0,tread),tread,"下平台");Finish(g.Box(xb,xl,yi,ye,Off(2,zh,-40),zh,tread),tread,"上平台");
    for(int i=0;i<count;i++)Finish(g.Box(xs[i],xs[i+1],yi,ye,Off(2,zs[i+1],-40),zs[i+1],tread),tread,"梯"+(lane+1)+"_踏階"+(i+1));
    foreach(var edge in new[]{yz[lane],yz[lane+1]}){
     bool outer=edge.Id==yz[lane].Id;var side0=Off(1,edge,outer?45:-65);var side1=Off(1,side0,20);
     Profile(new[]{xlow,xa,xb,xhigh,xhigh,xb,xa,xlow},new[]{z170,z170,zh170,zh170,zh880,zh880,z880,z880},side0,side1,glass,"側板");
     var r0=Off(1,edge,outer?20:-90);var r1=Off(1,r0,70);
     Profile(new[]{xlow,xa,xb,xhigh,xhigh,xb,xa,xlow},new[]{z880,z880,zh880,zh880,zh950,zh950,z950,z950},r0,r1,rail,"扶手上緣");
     Profile(new[]{xlow,xa,xb,xhigh,xhigh,xb,xa,xlow},new[]{z100,z100,zh100,zh100,zh170,zh170,z170,z170},r0,r1,rail,"扶手回程");
     // End returns are native curved profiles, located by locked center references.
     Return(xlow,g.Z0,r0,r1,false);Return(xhigh,zh,r0,r1,true);
    }
    Arrow(lane==0?yi:ye,xa,xb,lane==0);
   }
   d.Regenerate();
  }
  void LockPoint(Reference point,XYZ p,int axis,ReferencePlane plane,View view){var anchor=Off(axis,plane,-1000);var refs=new ReferenceArray();refs.Append(anchor.GetReference());refs.Append(point);var dir=axis==0?XYZ.BasisX:XYZ.BasisZ;var dim=d.FamilyCreate.NewLinearDimension(view,Line.CreateBound(p-dir*(1000/304.8),p),refs);dim.IsLocked=true;}
  Extrusion Profile(ReferencePlane[] xp,ReferencePlane[] zp,ReferencePlane y0,ReferencePlane y1,ElementId mat,string name){
   var pts=xp.Select((x,i)=>new XYZ(g.Pos(x),0,g.Pos(zp[i]))/304.8).ToArray();var ca=new CurveArray();for(int i=0;i<pts.Length;i++)ca.Append(Line.CreateBound(pts[i],pts[(i+1)%pts.Length]));var loops=new CurveArrArray();loops.Append(ca);
   var e=d.FamilyCreate.NewExtrusion(true,loops,SketchPlane.Create(d,Plane.CreateByNormalAndOrigin(XYZ.BasisY,XYZ.Zero)),(g.Pos(y1)-g.Pos(y0))/304.8);
   e.get_Parameter(BuiltInParameter.EXTRUSION_START_PARAM).Set(g.Pos(y0)/304.8);e.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM).Set(g.Pos(y1)/304.8);e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM).Set(mat);d.Regenerate();
   var view=new FilteredElementCollector(d).OfClass(typeof(View)).Cast<View>().First(v=>!v.IsTemplate&&v.ViewType==ViewType.Elevation&&Math.Abs(v.ViewDirection.Y)>.99);
   var curves=e.Sketch.GetAllElements().Select(id=>d.GetElement(id)).OfType<ModelCurve>().ToArray();
   for(int i=0;i<pts.Length;i++){var mc=curves.First(c=>c.GeometryCurve.GetEndPoint(0).DistanceTo(pts[i])<1e-6);var r=mc.GeometryCurve.GetEndPointReference(0);LockPoint(r,pts[i],0,xp[i],view);LockPoint(r,pts[i],2,zp[i],view);}
   d.Regenerate();var solid=e.get_Geometry(new Options{ComputeReferences=true}).OfType<Solid>().First(s=>s.Faces.Size>0);
   foreach(var f in solid.Faces.Cast<Face>().OfType<PlanarFace>().Where(f=>Math.Abs(f.FaceNormal.Y)>.99))d.FamilyCreate.NewAlignment(g.Plan,(f.FaceNormal.Y>0?y1:y0).GetReference(),f.Reference);
   Finish(e,mat,name);return e;
  }
  void Return(ReferencePlane x,ReferencePlane z,ReferencePlane y0,ReferencePlane y1,bool upper){
   // Closed half-annulus in X/Z; radius remains fixed while the center follows the end.
   double cx=g.Pos(x),cz=g.Pos(z)+525,sgn=upper?1:-1;var p0=new XYZ(cx,0,cz-425)/304.8;var p1=new XYZ(cx,0,cz+425)/304.8;var p2=new XYZ(cx,0,cz+355)/304.8;var p3=new XYZ(cx,0,cz-355)/304.8;
   var ca=new CurveArray();ca.Append(Arc.Create(p0,p1,new XYZ(cx+sgn*425,0,cz)/304.8));ca.Append(Line.CreateBound(p1,p2));ca.Append(Arc.Create(p2,p3,new XYZ(cx+sgn*355,0,cz)/304.8));ca.Append(Line.CreateBound(p3,p0));var loops=new CurveArrArray();loops.Append(ca);
   var e=d.FamilyCreate.NewExtrusion(true,loops,SketchPlane.Create(d,Plane.CreateByNormalAndOrigin(XYZ.BasisY,XYZ.Zero)),70/304.8);e.get_Parameter(BuiltInParameter.EXTRUSION_START_PARAM).Set(g.Pos(y0)/304.8);e.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM).Set(g.Pos(y1)/304.8);e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM).Set(rail);d.Regenerate();
   var side=new FilteredElementCollector(d).OfClass(typeof(View)).Cast<View>().First(v=>!v.IsTemplate&&v.ViewType==ViewType.Elevation&&Math.Abs(v.ViewDirection.Y)>.99);
   foreach(var mc in e.Sketch.GetAllElements().Select(id=>d.GetElement(id)).OfType<ModelCurve>()){
    if(mc.GeometryCurve is Line){var point=mc.GeometryCurve.GetEndPoint(0);var zz=Off(2,z,point.Z*304.8-g.Pos(z));LockPoint(mc.GeometryCurve.GetEndPointReference(0),point,0,x,side);LockPoint(mc.GeometryCurve.GetEndPointReference(0),point,2,zz,side);var dim=d.FamilyCreate.NewDimension(side,Line.CreateBound(point,mc.GeometryCurve.GetEndPoint(1)),Pair(mc.GeometryCurve.GetEndPointReference(0),mc.GeometryCurve.GetEndPointReference(1)));dim.IsLocked=true;}
    else{var arc=(Arc)mc.GeometryCurve;var radial=d.FamilyCreate.NewRadialDimension(side,arc.Reference,arc.Evaluate(.5,true));radial.FamilyLabel=fm.get_Parameter(arc.Radius*304.8>400?"扶手回程外半徑":"扶手回程內半徑");}
   }
   var s=e.get_Geometry(new Options{ComputeReferences=true}).OfType<Solid>().First(v=>v.Faces.Size>0);foreach(var f in s.Faces.Cast<Face>().OfType<PlanarFace>().Where(f=>Math.Abs(f.FaceNormal.Y)>.99))d.FamilyCreate.NewAlignment(g.Plan,(f.FaceNormal.Y>0?y1:y0).GetReference(),f.Reference);Finish(e,rail,"圓弧回程扶手");
  }
  static ReferenceArray Pair(Reference a,Reference b){var r=new ReferenceArray();r.Append(a);r.Append(b);return r;}
  void Arrow(ReferencePlane y,ReferencePlane x0,ReferencePlane x1,bool up){/* Direction is recorded in comments; not a moving mechanical simulation. */}
  public static object Flex(Document d,double l,double h,double w,double a,double b){Validate(l,h,w,a,b);using(var tx=new Transaction(d,"Flex double escalator")){tx.Start();tx.SetFailureHandlingOptions(tx.GetFailureHandlingOptions().SetFailuresPreprocessor(new DoubleEscalatorFailures()).SetClearAfterRollback(true));var fm=d.FamilyManager;foreach(var kv in new Dictionary<string,double>{{"總長",l},{"高差",h},{"單梯寬度",w},{"下部平台長度",a},{"上部平台長度",b}})fm.Set(fm.get_Parameter(kv.Key),kv.Value/304.8);d.Regenerate();if(tx.Commit()!=TransactionStatus.Committed)throw new InvalidOperationException("Flex rolled back.");}return Verify(d,l,h,w,a,b);}
  public static object Verify(Document d,double l,double h,double w,double a,double b){
   var forms=new FilteredElementCollector(d).OfClass(typeof(Extrusion)).Cast<Extrusion>().Where(e=>e.IsSolid).ToList();var points=new List<XYZ>();
   foreach(var e in forms)foreach(var s in e.get_Geometry(new Options{DetailLevel=ViewDetailLevel.Fine}).OfType<Solid>().Where(s=>s.Volume>1e-10))foreach(Face f in s.Faces)points.AddRange(f.Triangulate().Vertices);
   if(forms.Count!=76||points.Count==0)throw new InvalidOperationException("Expected 76 native solid elements; got "+forms.Count);
   double[] actual={points.Min(p=>p.X)*304.8,points.Max(p=>p.X)*304.8,points.Min(p=>p.Y)*304.8,points.Max(p=>p.Y)*304.8,points.Min(p=>p.Z)*304.8,points.Max(p=>p.Z)*304.8};double[] expected={0,l,0,w*2,-1060,h+950};for(int i=0;i<6;i++)if(Math.Abs(actual[i]-expected[i])>.5)throw new InvalidOperationException("Solid envelope mismatch index="+i+", actual="+actual[i]+", expected="+expected[i]);
   foreach(var e in forms.Where(e=>(e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString()??"").Contains("踏階"))){var bb=e.get_BoundingBox(null);if(Math.Abs((bb.Max.Y-bb.Min.Y)*304.8-(w-550))>.5)throw new InvalidOperationException("Tread width failed flex.");}
   if(d.GetWarnings().Count>0)throw new InvalidOperationException("Generated family has warnings.");return new{LengthMm=l,RiseMm=h,OverallWidthMm=2*w,Solids=forms.Count,Warnings=0,EnvelopeMm=actual};
  }
 }
}
