using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core {
 public partial class CommandExecutor {
  // Inspect is genuinely read-only. Preview creates probe rooms and rolls back.
  // Explicit assignments keep CAD name/number interpretation reviewable.
  private object CreateRoomsFromCad(JObject args) {
   var doc=_uiApp.ActiveUIDocument.Document;
   var view=doc.ActiveView as ViewPlan;
   if(doc.IsFamilyDocument||view==null||view.ViewType!=ViewType.FloorPlan||view.GenLevel==null)
    throw new ArgumentException("An active project floor plan is required.");
   var phase=doc.GetElement(view.get_Parameter(BuiltInParameter.VIEW_PHASE).AsElementId()) as Phase;
   if(phase==null)throw new ArgumentException("Active view has no phase.");
   if(new FilteredElementCollector(doc).OfClass(typeof(DesignOption)).Any())
    throw new ArgumentException("Design-option projects require a separately scoped room workflow.");
   string mode=(string)args["mode"]??"inspect";
   if(!new[]{"inspect","preview","apply"}.Contains(mode))throw new ArgumentException("Invalid mode.");
   bool write=mode=="apply" && FramingFloorFlag(args,"apply",false) && !FramingFloorFlag(args,"dryRun",true);
   if(mode=="apply"&&!write)throw new ArgumentException("Apply requires apply=true and dryRun=false.");
   string layer=(string)args["textLayerName"]??"A-ANNO-ROOM";
   if(string.IsNullOrWhiteSpace(layer))throw new ArgumentException("Exact text layer required.");
   var cads=new FilteredElementCollector(doc,view.Id).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().Where(c=>c.IsLinked).ToList();
   string uid=(string)args["importInstanceUniqueId"];
   var cad=uid==null?(cads.Count==1?cads[0]:null):cads.SingleOrDefault(c=>c.UniqueId==uid);
   if(cad==null)throw new ArgumentException("Specify exactly one linked CAD in the active view.");
   var factors=new Dictionary<string,double>{{"auto",0},{"mm",1},{"cm",10},{"m",1000}};
   if(!factors.TryGetValue((string)args["cadUnits"]??"auto",out double factor))throw new ArgumentException("Invalid CAD units.");
   var labels=DwgBeamExecutor.ReadRoomLabels(doc,cad,layer,factor,(string)args["pythonExecutable"]??"python");
   for(int i=0;i<labels.Count;i++)labels[i]["Index"]=i;
   if(labels.Count==0)throw new ArgumentException("No readable CAD texts on exact layer: "+layer);
   var phases=doc.Phases.Cast<Phase>().Select((p,i)=>new {Index=i,Id=p.Id.GetIdValue(),Name=p.Name}).ToList();
   var context=new JObject {
    ["ViewId"]=view.Id.GetIdValue(),["LevelId"]=view.GenLevel.Id.GetIdValue(),["Level"]=view.GenLevel.Name,
    ["PhaseId"]=phase.Id.GetIdValue(),["Phase"]=phase.Name,["Phases"]=JArray.FromObject(phases),
    ["ImportInstanceUniqueId"]=cad.UniqueId,["TextLayerName"]=layer,["Labels"]=labels
   };
   if(mode=="inspect")return context;
   var input=args["assignments"] as JArray;
   if(input==null||input.Count==0||input.Count>1000)throw new ArgumentException("Supply 1..1000 inspected CAD assignments.");
   var rows=new JArray();var anchors=new List<List<int>>();var claimed=new HashSet<int>();
   foreach(JObject a in input) {
    string name=((string)a["name"]??"").Trim(),number=((string)a["number"]??"").Trim();
    var ids=a["labelIndices"] as JArray;
    if(name.Length==0||number.Length==0||ids==null||ids.Count==0||ids.Any(t=>t.Type!=JTokenType.Integer||(int)t<0||(int)t>=labels.Count))
     throw new ArgumentException("Each assignment needs nonempty name, number, and valid CAD labelIndices.");
    var indices=ids.Values<int>().Distinct().ToList();
    if(indices.Any(i=>!claimed.Add(i)))throw new ArgumentException("A CAD label cannot be shared by assignments.");
    anchors.Add(indices);rows.Add(new JObject {["Name"]=name,["Number"]=number,["LabelIndices"]=new JArray(indices),["Status"]="Skipped",["Reason"]="NoClosedBoundaryOrOutsideRegion"});
   }
   var existing=new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().Cast<Room>().Where(r=>r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId()==phase.Id).ToList();
   var numbers=new HashSet<string>(existing.Select(r=>r.Number),StringComparer.Ordinal);
   var duplicates=new HashSet<string>(rows.OfType<JObject>().GroupBy(r=>(string)r["Number"],StringComparer.Ordinal).Where(g=>g.Count()>1).Select(g=>g.Key),StringComparer.Ordinal);
   double z=view.GenLevel.Elevation+1.0/304.8;
   bool Contains(Room r,int index)=>r.IsPointInRoom(new XYZ((double)labels[index]["Xmm"]/304.8,(double)labels[index]["Ymm"]/304.8,z));
   var pending=new HashSet<int>();
   for(int i=0;i<rows.Count;i++) {
    var row=(JObject)rows[i];string number=(string)row["Number"];
    if(duplicates.Contains(number)){row["Reason"]="DuplicateInputNumber";continue;}
    var occupied=existing.FirstOrDefault(r=>r.Area>0 && r.LevelId==view.GenLevel.Id && anchors[i].Any(n=>Contains(r,n)));
    if(occupied!=null){row["Reason"]="ExistingRoom";row["ExistingRoomId"]=occupied.Id.GetIdValue();continue;}
    if(numbers.Contains(number)){row["Reason"]="NumberAlreadyUsedInPhase";continue;}
    pending.Add(i);
   }
   var circuitsFailed=new JArray();var warnings=new CadRoomFailures();var planned=new List<int>();
   using(var tx=new Transaction(doc,"Abby CAD rooms")) {
    tx.Start();tx.SetFailureHandlingOptions(tx.GetFailureHandlingOptions().SetFailuresPreprocessor(warnings).SetClearAfterRollback(true));
    try {
     var topology=doc.get_PlanTopology(view.GenLevel,phase);
     var circuits=topology.Circuits.Cast<PlanCircuit>().ToList();
     if(circuits.Count>2000)throw new ArgumentException("More than 2000 plan circuits; narrow the project scope first.");
     foreach(var circuit in circuits) {
      if(pending.Count==0)break;
      if(circuit.IsRoomLocated||circuit.Area<=0)continue;
      using(var sub=new SubTransaction(doc)) {
       sub.Start();
       try {
        var room=doc.Create.NewRoom(phase);
        room=doc.Create.NewRoom(room,circuit);doc.Regenerate();
        if(room==null||room.Area<=0||room.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId()!=phase.Id){sub.RollBack();continue;}
        var matches=pending.Where(i=>anchors[i].Any(n=>Contains(room,n))).ToList();
        var complete=matches.Where(i=>anchors[i].All(n=>Contains(room,n))).ToList();
        if(matches.Count!=1||complete.Count!=1) {
         foreach(int i in matches){rows[i]["Reason"]="AmbiguousOrSplitCadLabels";pending.Remove(i);}
         sub.RollBack();continue;
        }
        int index=complete[0];var row=(JObject)rows[index];
        room.get_Parameter(BuiltInParameter.ROOM_NAME).Set((string)row["Name"]);room.Number=(string)row["Number"];
        doc.Regenerate();
        if(room.Number!=(string)row["Number"]||room.get_Parameter(BuiltInParameter.ROOM_NAME).AsString()!=(string)row["Name"]||room.Area<=0)
         throw new InvalidOperationException("Room metadata/area validation failed.");
        var boundary=new JArray();
        foreach(var loop in room.GetBoundarySegments(new SpatialElementBoundaryOptions())) {
         var segments=new JArray();
         foreach(var segment in loop)segments.Add(new JArray(segment.GetCurve().Tessellate().Select(p=>new JArray(Math.Round(p.X*304.8,3),Math.Round(p.Y*304.8,3)))));
         boundary.Add(segments);
        }
        row["Status"]="Planned";row.Remove("Reason");row["AreaM2"]=Math.Round(room.Area*0.09290304,6);row["BoundaryMm"]=boundary;
        if(write)row["CreatedRoomId"]=room.Id.GetIdValue();
        planned.Add(index);pending.Remove(index);sub.Commit();
       } catch(Exception ex) when(ex is ArgumentException || ex is Autodesk.Revit.Exceptions.ArgumentException || ex is Autodesk.Revit.Exceptions.InvalidOperationException) {
        sub.RollBack();circuitsFailed.Add(ex.Message);
       }
      }
     }
     // Recompute on apply; a changed source, assignment, phase or room boundary invalidates preview.
     var signature=new JObject {["Context"]=context,["Assignments"]=input,["Rows"]=rows.DeepClone()};
     foreach(JObject row in (JArray)signature["Rows"])row.Remove("CreatedRoomId");
     string token;using(var sha=SHA256.Create())token=string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(signature.ToString(Formatting.None))).Select(b=>b.ToString("x2")));
     if(write) {
      if(!string.Equals((string)args["previewToken"],token,StringComparison.Ordinal))throw new InvalidOperationException("Preview changed; run preview again. Nothing committed.");
      if(tx.Commit()!=TransactionStatus.Committed)throw new InvalidOperationException("Room transaction rolled back.");
      foreach(int i in planned)rows[i]["Status"]="Created";
     } else tx.RollBack();
     foreach(JObject row in rows)row.Remove("BoundaryMm");
     return new {Mode=mode,Phase=phase.Name,Level=view.GenLevel.Name,PreviewToken=token,Scanned=labels.Count,Planned=planned.Count,Created=write?planned.Count:0,
      Skipped=rows.Count-planned.Count,Rows=rows,UnassignedLabels=labels.Where((l,i)=>!claimed.Contains(i)).ToArray(),CircuitFailures=circuitsFailed,Warnings=warnings.Messages};
    } catch {if(tx.GetStatus()==TransactionStatus.Started)tx.RollBack();throw;}
   }
  }
  private sealed class CadRoomFailures:IFailuresPreprocessor {
   internal readonly List<string> Messages=new List<string>();
   public FailureProcessingResult PreprocessFailures(FailuresAccessor a) {
    bool error=false;
    foreach(var f in a.GetFailureMessages()) {
     Messages.Add(f.GetDescriptionText());
     if(f.GetSeverity()==FailureSeverity.Warning)a.DeleteWarning(f);else error=true;
    }
    return error?FailureProcessingResult.ProceedWithRollBack:FailureProcessingResult.Continue;
   }
  }
 }
}
