using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
 public partial class CommandExecutor
 {
  private object ExportLibraryFamilyPreviews(JObject args,JObject spec)
  {
   string root=spec.Value<string>("libraryRoot"),version=_uiApp.Application.VersionNumber;
   if(string.IsNullOrWhiteSpace(root)||!Path.IsPathRooted(root)||!File.Exists(Path.Combine(root,"dist","catalog.json")))throw new ArgumentException("Existing library root required.");
   var ids=(spec["familyIds"] as JArray)?.Values<string>().Distinct().ToArray();if(ids==null||ids.Length<1||ids.Length>10||ids.Any(x=>!System.Text.RegularExpressions.Regex.IsMatch(x??"","^[a-f0-9]{16}$")))throw new ArgumentException("Explicit 1-10 catalog IDs required.");
   var catalog=JObject.Parse(File.ReadAllText(Path.Combine(root,"dist","catalog.json")));var items=ids.Select(id=>((JArray)catalog["items"]).OfType<JObject>().Single(i=>i.Value<string>("id")==id)).ToArray();
   bool apply=args.Value<bool?>("apply")==true&&args.Value<bool?>("dryRun")==false;
   if(!apply)return new{Success=true,DryRun=true,Families=items.Select(i=>new{Id=i.Value<string>("id"),Name=i.Value<string>("name"),SourceVersion=i.Value<string>("revitVersion")}),ProcessingVersion=version,HostProjectModified=false};
   var results=new List<object>();int ready=0,failed=0;
   foreach(var item in items){
    string id=item.Value<string>("id"),source=item.Value<string>("path"),expected=item.Value<string>("sourceHash"),sourceVersion=item.Value<string>("revitVersion");
    string workingDir=Path.Combine(root,"render","upgrade-copies",item.Value<string>("sourceId")+"-"+version,id+"-"+Guid.NewGuid().ToString("N"));
    string workingPath=Path.Combine(workingDir,Path.GetFileName(source));Document familyDoc=null,project=null;
    try{
     if(!File.Exists(source)||!string.Equals(EscHash(source),expected,StringComparison.OrdinalIgnoreCase))throw new IOException("Source hash changed; refresh catalog first.");
     using(var info=BasicFileInfo.Extract(source)){if(!int.TryParse(info.Format,out int sourceYear)||sourceYear>int.Parse(version))throw new InvalidOperationException("Unsupported source version: "+info.Format);}
     Directory.CreateDirectory(workingDir);File.Copy(source,workingPath,false);
     familyDoc=_uiApp.Application.OpenDocumentFile(workingPath);if(!familyDoc.IsFamilyDocument)throw new ArgumentException("Not a family document.");
     familyDoc.SaveAs(Path.Combine(workingDir,"preview-working.rfa"),new SaveAsOptions{OverwriteExistingFile=false,MaximumBackups=1});
     project=_uiApp.Application.NewProjectDocument(UnitSystem.Metric);
     Family loaded=familyDoc.LoadFamily(project,new PreviewFamilyLoad());if(loaded==null)throw new InvalidOperationException("Could not load into isolated preview project.");familyDoc.Close(false);familyDoc=null;
     var records=new JArray();var symbols=loaded.GetFamilySymbolIds().Select(x=>(FamilySymbol)project.GetElement(x)).OrderBy(x=>x.Name,StringComparer.Ordinal).ToArray();
     View3D view;using(var tx=new Transaction(project,"Prepare isolated preview view")){tx.Start();view=View3D.CreateIsometric(project,new FilteredElementCollector(project).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(v=>v.ViewFamily==ViewFamily.ThreeDimensional).Id);view.DetailLevel=ViewDetailLevel.Fine;view.DisplayStyle=DisplayStyle.Shading;tx.Commit();}
     foreach(var symbol in symbols){
      string typeName=string.IsNullOrWhiteSpace(symbol.Name)?"未命名類型":symbol.Name.Trim();
      using(var group=new TransactionGroup(project,"Temporary preview instance")){group.Start();try{
       FamilyInstance instance;using(var tx=new Transaction(project,"Place preview instance")){tx.Start();tx.SetFailureHandlingOptions(tx.GetFailureHandlingOptions().SetFailuresPreprocessor(new PreviewFailures()).SetClearAfterRollback(true));if(!symbol.IsActive)symbol.Activate();project.Regenerate();
        instance=project.Create.NewFamilyInstance(XYZ.Zero,symbol,StructuralType.NonStructural);project.Regenerate();if(tx.Commit()!=TransactionStatus.Committed)throw new InvalidOperationException("Preview placement failed.");}
       var context=new FamilyPreviewContext(project);var exporter=new CustomExporter(project,context){IncludeGeometricObjects=false,ShouldStopOnError=true};exporter.Export(view);
       if(context.Triangles==0)throw new InvalidOperationException("No render triangles were exported.");
       string key;using(var sha=SHA256.Create())key=BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(typeName))).Replace("-","").Substring(0,16).ToLowerInvariant();
       string relative="models-types/"+id+"-"+key+"-"+expected.Substring(0,12)+".json",file=Path.Combine(root,"dist",relative.Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(file));
       var model=new{schema=1,units="meters",revitVersion=version,detailLevel="Fine",geometryPipeline="revit-render-v2",familyType=typeName,meshes=context.Meshes,lines=new object[0],warnings=project.GetWarnings().Select(x=>x.GetDescriptionText()).ToArray()};
       File.WriteAllText(file,JsonConvert.SerializeObject(model));
       var min=context.Min;var max=context.Max;records.Add(JObject.FromObject(new{name=typeName,status="ready",triangles=context.Triangles,bounds=new{min,max},dimensions=new[]{max[0]-min[0],max[1]-min[1],max[2]-min[2]},url=relative}));ready++;
      }catch(Exception ex){records.Add(JObject.FromObject(new{name=typeName,status="unavailable",detail=ex.Message}));failed++;}finally{group.RollBack();}}
     }
     project.Close(false);project=null;
     if(!string.Equals(EscHash(source),expected,StringComparison.OrdinalIgnoreCase))throw new IOException("Source changed during export; indexes not published.");
     var indexPath=Path.Combine(root,"type-models-index.json");var index=File.Exists(indexPath)?JObject.Parse(File.ReadAllText(indexPath)):new JObject();
     index[id]=JObject.FromObject(new{sourceHash=expected,sourceVersion,processingVersion=version,upgradedCopy=sourceVersion==version?null:PreviewRelativePath(root,Path.Combine(workingDir,"preview-working.rfa")),types=records});
     PreviewAtomicJson(indexPath,index);results.Add(new{Id=id,Name=item.Value<string>("name"),Types=records,SourceUnchanged=true});
    }catch(Exception ex){failed++;results.Add(new{Id=id,Name=item.Value<string>("name"),Error=ex.Message,SourceUnchanged=File.Exists(source)&&string.Equals(EscHash(source),expected,StringComparison.OrdinalIgnoreCase)});}
    finally{if(familyDoc!=null&&familyDoc.IsValidObject)familyDoc.Close(false);if(project!=null&&project.IsValidObject)project.Close(false);}
   }
   return new{Success=ready>0,ReadyTypes=ready,Failed=failed,Families=results,HostProjectModified=false,SourceFilesNeverSaved=true};
  }
  private static void PreviewAtomicJson(string file,JObject value){string tmp=file+"."+Guid.NewGuid().ToString("N")+".tmp";File.WriteAllText(tmp,value.ToString(Formatting.None));if(File.Exists(file))File.Replace(tmp,file,null);else File.Move(tmp,file);}
  private static string PreviewRelativePath(string root,string file)=>Uri.UnescapeDataString(new Uri(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar).MakeRelativeUri(new Uri(Path.GetFullPath(file))).ToString());
 }
 internal sealed class PreviewFamilyLoad:IFamilyLoadOptions{public bool OnFamilyFound(bool use,out bool overwrite){overwrite=false;return true;}public bool OnSharedFamilyFound(Family family,bool use,out FamilySource source,out bool overwrite){source=FamilySource.Family;overwrite=false;return true;}}
 internal sealed class PreviewFailures:IFailuresPreprocessor{public FailureProcessingResult PreprocessFailures(FailuresAccessor f){foreach(var m in f.GetFailureMessages()){if(m.GetSeverity()==FailureSeverity.Warning)f.DeleteWarning(m);else return FailureProcessingResult.ProceedWithRollBack;}return FailureProcessingResult.Continue;}}
 internal sealed class FamilyPreviewContext:IExportContext
 {
  readonly Document doc;readonly Stack<Transform> transforms=new Stack<Transform>();double[] color={.65,.65,.65};double opacity=1;
  public readonly List<object> Meshes=new List<object>();public int Triangles;public double[] Min={double.PositiveInfinity,double.PositiveInfinity,double.PositiveInfinity},Max={double.NegativeInfinity,double.NegativeInfinity,double.NegativeInfinity};
  public FamilyPreviewContext(Document d){doc=d;transforms.Push(Transform.Identity);}
  public bool Start()=>true;public void Finish(){}public bool IsCanceled()=>false;
  public RenderNodeAction OnViewBegin(ViewNode n)=>RenderNodeAction.Proceed;public void OnViewEnd(ElementId id){}
  public RenderNodeAction OnElementBegin(ElementId id)=>RenderNodeAction.Proceed;public void OnElementEnd(ElementId id){}
  public RenderNodeAction OnInstanceBegin(InstanceNode n){transforms.Push(transforms.Peek().Multiply(n.GetTransform()));return RenderNodeAction.Proceed;}public void OnInstanceEnd(InstanceNode n){transforms.Pop();}
  public RenderNodeAction OnLinkBegin(LinkNode n)=>RenderNodeAction.Skip;public void OnLinkEnd(LinkNode n){}
  public RenderNodeAction OnFaceBegin(FaceNode n)=>RenderNodeAction.Proceed;public void OnFaceEnd(FaceNode n){}
  public void OnMaterial(MaterialNode n){var m=doc.GetElement(n.MaterialId) as Material;var c=m?.Color??n.Color;color=c.IsValid?new[]{c.Red/255.0,c.Green/255.0,c.Blue/255.0}:new[]{.65,.65,.65};opacity=m==null?1:Math.Max(.1,1-m.Transparency/100.0);}
  public void OnPolymesh(PolymeshTopology n){var points=n.GetPoints();var positions=new List<double>(points.Count*3);foreach(var p in points){var v=transforms.Peek().OfPoint(p)*.3048;double[] a={v.X,v.Y,v.Z};for(int i=0;i<3;i++){if(double.IsNaN(a[i])||double.IsInfinity(a[i]))throw new InvalidOperationException("Invalid mesh coordinates.");Min[i]=Math.Min(Min[i],a[i]);Max[i]=Math.Max(Max[i],a[i]);positions.Add(a[i]);}}var indices=new List<int>();foreach(var f in n.GetFacets()){indices.Add(f.V1);indices.Add(f.V2);indices.Add(f.V3);}Triangles+=indices.Count/3;if(Triangles>2000000)throw new InvalidOperationException("Preview exceeds triangle limit.");Meshes.Add(new{color=(double[])color.Clone(),opacity,positions,indices});}
  public void OnRPC(RPCNode n){}public void OnLight(LightNode n){}
 }
}
