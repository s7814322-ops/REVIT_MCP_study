using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using NetTopologySuite.Geometries;
using Dimension = Autodesk.Revit.DB.Dimension;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        // Declarative geometry only: no script execution, file access or arbitrary API dispatch.
        // Legacy create_floor remains unchanged unless surfaceBatch is explicitly supplied.
        private object CreateFloorSurfaceBatch(JObject p)
        {
            var doc = _uiApp.ActiveUIDocument.Document;
            if (doc.IsFamilyDocument) throw new ArgumentException("Project document required.");
            var sourceIds = (p["sourceFloorIds"] as JArray ?? new JArray()).Values<long>().Distinct().ToList();
            var sources = sourceIds.Select(id => doc.GetElement(new ElementId(id)) as Floor
                ?? throw new ArgumentException("Source floor missing: " + id)).ToList();
            if (sources.Any(f => f.Pinned || f.GroupId != ElementId.InvalidElementId || f.DesignOption != null))
                throw new ArgumentException("Pinned, grouped or design-option source floors are unsupported.");

            JArray ReadBoundary(Floor floor)
            {
                var faces = FramingFloorSolids(floor.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }))
                    .SelectMany(s => s.Faces.Cast<Face>()).Where(f => f is PlanarFace pf && pf.FaceNormal.Z > 0.001);
                return new JArray(faces.Select(face => new JObject {
                    ["AreaM2"] = face.Area * 0.09290304,
                    ["RingsMm"] = new JArray(face.GetEdgesAsCurveLoops().Select(loop => new JArray(loop.SelectMany(c => c.Tessellate().Take(c.Tessellate().Count - 1))
                        .Select(v => new JObject { ["x"] = v.X * 304.8, ["y"] = v.Y * 304.8, ["z"] = v.Z * 304.8 }))))
                }));
            }
            var sourceState = new JArray(sources.Select(f => new JObject {
                ["Id"] = f.Id.GetIdValue(), ["UniqueId"] = f.UniqueId,
                ["TypeId"] = f.GetTypeId().GetIdValue(), ["LevelId"] = f.LevelId.GetIdValue(),
                ["PhaseId"] = f.CreatedPhaseId.GetIdValue(), ["TopFaces"] = ReadBoundary(f)
            }));
            if ((string)p["mode"] == "inspect") return new { Success = true, ReadOnly = true, SourceFloors = sourceState };

            string batchKey = (string)p["batchKey"];
            if (string.IsNullOrWhiteSpace(batchKey) || batchKey.Length > 100) throw new ArgumentException("Provide a stable batchKey (1..100 characters).");
            string marker = "AbbySurfaceBatch:" + batchKey + ":";
            if (new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>()
                .Any(f => (f.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "").StartsWith(marker, StringComparison.Ordinal)))
                throw new ArgumentException("This batch already exists; do not repeat an applied request.");
            var level = doc.GetElement(new ElementId((long?)p["levelId"] ?? 0)) as Level
                ?? throw new ArgumentException("An explicit valid levelId is required.");
            var phase = doc.GetElement(new ElementId((long?)p["phaseId"] ?? 0)) as Phase
                ?? throw new ArgumentException("An explicit valid phaseId is required.");
            var types = p["types"] as JArray ?? throw new ArgumentException("Types required.");
            var rows = p["surfaces"] as JArray ?? throw new ArgumentException("Surfaces required.");
            if (types.Count < 1 || types.Count > 12 || rows.Count < 1 || rows.Count > 500)
                throw new ArgumentException("Limit: 1..12 types and 1..500 surfaces.");
            var typeKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (JObject t in types)
            {
                string key = (string)t["key"], name = (string)t["name"];
                if (string.IsNullOrWhiteSpace(key) || !typeKeys.Add(key) || name == null || !name.StartsWith("ABBY_", StringComparison.Ordinal))
                    throw new ArgumentException("Unique type keys and ABBY_ type names required.");
                if (!(doc.GetElement(new ElementId((long?)t["sourceTypeId"] ?? 0)) is FloorType ft) || ft.GetCompoundStructure() == null)
                    throw new ArgumentException("Each type requires a valid layered FloorType seed.");
                double thickness = (double?)t["thicknessMm"] ?? throw new ArgumentException("thicknessMm required.");
                if (double.IsNaN(thickness) || double.IsInfinity(thickness) || thickness < 2 || thickness > 1000)
                    throw new ArgumentException("Thickness must be 2..1000 mm.");
                if (new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().Any(f => f.Name == name))
                    throw new ArgumentException("New type name already exists: " + name);
                if (t["color"] is JArray color && (color.Count != 3 || color.Any(v => v.Type != JTokenType.Integer || (int)v < 0 || (int)v > 255)))
                    throw new ArgumentException("Color must be three integer RGB bytes.");
                if (t["pattern"] != null && !new[] { "none", "grid", "grate", "solid" }.Contains((string)t["pattern"]))
                    throw new ArgumentException("Unknown material pattern.");
                if (t["pattern"] != null && (string)t["pattern"] != "none" && (string)t["pattern"] != "solid" &&
                    ((double?)t["spacingMm"] ?? 200) < 5) throw new ArgumentException("Pattern spacing must be at least 5 mm.");
            }
            var shapes = new List<Tuple<JObject, List<List<XYZ>>>>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var gf = new GeometryFactory();
            foreach (JObject row in rows)
            {
                string key = (string)row["key"];
                if (string.IsNullOrWhiteSpace(key) || !keys.Add(key) || !typeKeys.Contains((string)row["typeKey"] ?? ""))
                    throw new ArgumentException("Unique surface keys and declared type keys required.");
                var rings = row["rings"] as JArray ?? throw new ArgumentException(key + ": rings required.");
                var points = rings.Cast<JArray>().Select(r => r.Cast<JObject>().Select(q => {
                    if (new[] { "x", "y", "z" }.Any(k => q[k] == null || (q[k].Type != JTokenType.Float && q[k].Type != JTokenType.Integer)))
                        throw new ArgumentException(key + ": finite x/y/z numbers required.");
                    var v = new XYZ((double)q["x"] / 304.8, (double)q["y"] / 304.8, (double)q["z"] / 304.8);
                    if (new[] { v.X, v.Y, v.Z }.Any(n => double.IsNaN(n) || double.IsInfinity(n) || Math.Abs(n) > 1000000 / 304.8))
                        throw new ArgumentException(key + ": coordinate outside supported range.");
                    return v;
                }).ToList()).ToList();
                if (points.Count < 1 || points.Sum(r => r.Count) > 3000 || points.Any(r => r.Count < 3)) throw new ArgumentException(key + ": invalid ring count.");
                var linear = new List<LinearRing>();
                foreach (var r in points)
                {
                    for (int i = 0; i < r.Count; i++)
                        if (new XYZ(r[i].X, r[i].Y, 0).DistanceTo(new XYZ(r[(i + 1) % r.Count].X, r[(i + 1) % r.Count].Y, 0)) <= doc.Application.ShortCurveTolerance)
                            throw new ArgumentException(key + ": boundary contains a short edge.");
                    linear.Add(gf.CreateLinearRing(r.Concat(new[] { r[0] }).Select(v => new Coordinate(v.X, v.Y)).ToArray()));
                }
                var polygon = gf.CreatePolygon(linear[0], linear.Skip(1).ToArray());
                if (!polygon.IsValid || polygon.Area < 1e-7) throw new ArgumentException(key + ": invalid polygon or holes.");
                // Each piece is one planar grade; divide at FFL breaks before calling.
                var planePoints = points.SelectMany(r => r).ToList();
                var origin = planePoints[0];
                XYZ normal = null;
                for (int i = 1; i < planePoints.Count - 1 && normal == null; i++)
                {
                    var cross = (planePoints[i] - origin).CrossProduct(planePoints[i + 1] - origin);
                    if (cross.GetLength() > 1e-8) normal = cross.Normalize();
                }
                if (normal == null || Math.Abs(normal.Z) < 0.001 || planePoints.Any(v => Math.Abs((v - origin).DotProduct(normal)) > 0.2 / 304.8))
                    throw new ArgumentException(key + ": split non-planar surfaces at grade changes.");
                shapes.Add(Tuple.Create(row, points));
            }
            var fingerprint = (JObject)p.DeepClone();
            foreach (string k in new[] { "dryRun", "apply", "previewToken", "mode" }) fingerprint.Remove(k);
            string token = PlanarFloorRegions.Hash(doc.ProjectInformation.UniqueId + level.UniqueId + level.Elevation.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + phase.UniqueId + sourceState.ToString() + fingerprint.ToString());
            bool apply = (bool?)p["apply"] == true && (bool?)p["dryRun"] == false;
            if (apply && (string)p["previewToken"] != token) throw new ArgumentException("Preview token missing or stale.");
            var warnings = new SurfaceBatchFailures(); var results = new JArray();
            using (var group = new TransactionGroup(doc, "Abby CAD streetscape surfaces"))
            {
                group.Start();
                try
                {
                    using (var tx = new Transaction(doc, "Build and verify graded paving, curbs and markings"))
                    {
                        tx.Start(); tx.SetFailureHandlingOptions(tx.GetFailureHandlingOptions().SetFailuresPreprocessor(warnings).SetClearAfterRollback(true));
                        var newTypes = new Dictionary<string, FloorType>();
                        foreach (JObject t in types)
                        {
                            string name = (string)t["name"];
                            var seed = (FloorType)doc.GetElement(new ElementId((long)t["sourceTypeId"]));
                            var ft = (FloorType)seed.Duplicate(name);
                            string materialName = name + "_Material";
                            if (new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().Any(m => m.Name == materialName))
                                throw new ArgumentException("Material name collision: " + materialName);
                            var mat = (Material)doc.GetElement(Material.Create(doc, materialName));
                            var rgb = t["color"] as JArray ?? new JArray(180, 180, 180);
                            mat.Color = new Color((byte)(int)rgb[0], (byte)(int)rgb[1], (byte)(int)rgb[2]);
                            mat.UseRenderAppearanceForShading = false;
                            mat.MaterialClass = "Abby Streetscape";
                            string pattern = (string)t["pattern"] ?? "none";
                            if (pattern == "solid")
                            {
                                var fill = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().First(f => f.GetFillPattern().IsSolidFill);
                                mat.SurfaceForegroundPatternId = fill.Id; mat.SurfaceForegroundPatternColor = mat.Color;
                            }
                            else if (pattern != "none")
                            {
                                double spacing = ((double?)t["spacingMm"] ?? 200) / 304.8;
                                var fp = pattern == "grid" ? new FillPattern(name + "_Pattern", FillPatternTarget.Model, FillPatternHostOrientation.ToView, 0, spacing, spacing)
                                    : new FillPattern(name + "_Pattern", FillPatternTarget.Model, FillPatternHostOrientation.ToView, 0, spacing);
                                var fill = FillPatternElement.Create(doc, fp);
                                mat.SurfaceForegroundPatternId = fill.Id; mat.SurfaceForegroundPatternColor = new Color(70, 70, 70);
                            }
                            var cs = ft.GetCompoundStructure();
                            cs.SetLayers(new List<CompoundStructureLayer> { new CompoundStructureLayer((double)t["thicknessMm"] / 304.8, MaterialFunctionAssignment.Structure, mat.Id) });
                            cs.SetNumberOfShellLayers(ShellLayerType.Exterior, 0); cs.SetNumberOfShellLayers(ShellLayerType.Interior, 0);
                            cs.VariableLayerIndex = -1; ft.SetCompoundStructure(cs); newTypes.Add((string)t["key"], ft);
                        }
                        foreach (var shape in shapes)
                        {
                            var row = shape.Item1; var points = shape.Item2; var vertices = points.SelectMany(r => r).ToList();
                            double baseline = vertices.Min(v => v.Z);
                            var loops = new List<CurveLoop>();
                            foreach (var ring in points)
                            {
                                var loop = new CurveLoop();
                                for (int i = 0; i < ring.Count; i++) loop.Append(Line.CreateBound(new XYZ(ring[i].X, ring[i].Y, 0), new XYZ(ring[(i + 1) % ring.Count].X, ring[(i + 1) % ring.Count].Y, 0)));
                                loops.Add(loop);
                            }
                            var floor = Floor.Create(doc, loops, newTypes[(string)row["typeKey"]].Id, level.Id);
                            floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).Set(baseline - level.Elevation);
                            floor.get_Parameter(BuiltInParameter.PHASE_CREATED).Set(phase.Id);
                            floor.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS).Set(marker + (string)row["key"]);
                            floor.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING)?.Set(0);
                            doc.Regenerate();
                            if (vertices.Any(v => v.Z - baseline > 0.01 / 304.8))
                            {
                                var editor = floor.GetSlabShapeEditor(); editor.Enable(); doc.Regenerate();
                                foreach (SlabShapeVertex vertex in editor.SlabShapeVertices.Cast<SlabShapeVertex>().ToList())
                                {
                                    var match = vertices.OrderBy(v => Math.Pow(v.X - vertex.Position.X, 2) + Math.Pow(v.Y - vertex.Position.Y, 2)).First();
                                    if (new XYZ(match.X, match.Y, 0).DistanceTo(new XYZ(vertex.Position.X, vertex.Position.Y, 0)) > 0.2 / 304.8)
                                        throw new InvalidOperationException("Unexpected shape vertex; rollback: " + row["key"]);
                                    editor.ModifySubElement(vertex, match.Z - baseline);
                                }
                                doc.Regenerate();
                                foreach (SlabShapeVertex vertex in editor.SlabShapeVertices)
                                {
                                    if (!vertices.Any(v => v.DistanceTo(vertex.Position) < 0.2 / 304.8))
                                        throw new InvalidOperationException("Elevation verification failed: " + row["key"]);
                                }
                            }
                            results.Add(new JObject { ["Key"] = row["key"], ["ElementId"] = floor.Id.GetIdValue(), ["TypeId"] = floor.GetTypeId().GetIdValue(), ["MinZMm"] = baseline * 304.8, ["MaxZMm"] = vertices.Max(v => v.Z) * 304.8 });
                        }
                        // Only source-owned sketch records may disappear with the replaced floors.
                        // Revit also owns invisible auto-dimensions and opaque sketch records.
                        // User annotations and unrelated model elements still block replacement.
                        var owned = new HashSet<ElementId>(sources.Select(f => f.Id));
                        var opaque = new HashSet<ElementId>();
                        var automaticDimensions = new List<Dimension>();
                        var dependencyInfo = new Dictionary<ElementId, string>();
                        var todo = new Queue<ElementId>(owned); int visited = 0;
                        while (todo.Count > 0)
                        {
                            if (++visited > 20000) throw new InvalidOperationException("Source dependency limit exceeded.");
                            var e = doc.GetElement(todo.Dequeue()); if (e == null) continue;
                            foreach (var id in e.GetDependentElements(null))
                            {
                                var d = doc.GetElement(id);
                                if (d != null) dependencyInfo[id] = d.GetType().FullName + "/" +
                                    (d.Category == null ? "none" : Enum.GetName(typeof(BuiltInCategory), (int)d.Category.Id.GetIdValue())) +
                                    "/view:" + d.OwnerViewId.GetIdValue();
                                if ((d is Sketch || d is SketchPlane || d is ModelCurve) && owned.Add(id)) todo.Enqueue(id);
                                else if (d is Dimension dimension && dimension.OwnerViewId == ElementId.InvalidElementId && dimension.Category != null)
                                {
                                    var category = Enum.GetName(typeof(BuiltInCategory), (int)dimension.Category.Id.GetIdValue());
                                    if (category == "OST_WeakDims" || category == "OST_Constraints")
                                        automaticDimensions.Add(dimension);
                                }
                                else if ((e is Floor || e is Sketch) && d != null && d.GetType() == typeof(Element)
                                    && d.Category == null && string.IsNullOrEmpty(d.Name) && d.OwnerViewId == ElementId.InvalidElementId)
                                    opaque.Add(id);
                            }
                        }
                        foreach (var id in opaque)
                        {
                            var children = doc.GetElement(id).GetDependentElements(null);
                            if (children.All(child => child == id || owned.Contains(child))) owned.Add(id);
                        }
                        var sourceWeakDimensions = new JArray();
                        foreach (var dimension in automaticDimensions)
                        {
                            // OST_WeakDims are Revit's invisible automatic sketch dimensions,
                            // whose references can be internal/non-element records. They are
                            // admitted only from the source dependency graph, with no owner view,
                            // and only through an explicit request recorded in the preview.
                            var category = Enum.GetName(typeof(BuiltInCategory), (int)dimension.Category.Id.GetIdValue());
                            if (category == "OST_WeakDims" && (bool?)p["allowSourceWeakDimensions"] == true)
                            {
                                owned.Add(dimension.Id);
                                sourceWeakDimensions.Add(dimension.Id.GetIdValue());
                                continue;
                            }
                            var references = dimension.References?.Cast<Reference>().ToList();
                            if (references != null && references.Count > 0 && references.All(r => owned.Contains(r.ElementId)))
                                owned.Add(dimension.Id);
                        }
                        if (sources.Count > 0)
                        {
                            var deleted = doc.Delete(sources.Select(f => f.Id).ToList());
                            var unexpected = deleted.Where(id => !owned.Contains(id)).ToList();
                            if (unexpected.Count > 0) throw new InvalidOperationException("Source deletion affects unapproved dependencies: " + string.Join(",", unexpected.Select(id => id.GetIdValue() + "[" + (dependencyInfo.TryGetValue(id, out var info) ? info : "not in source graph") + "]")));
                        }
                        if (sourceWeakDimensions.Count > 0)
                            warnings.Messages.Add("Source-owned invisible automatic sketch dimensions replaced: " + sourceWeakDimensions.ToString(Newtonsoft.Json.Formatting.None));
                        if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Batch transaction rolled back.");
                    }
                    // Check committed geometry while the outer group can still roll back.
                    for (int i = 0; i < results.Count; i++)
                    {
                        var floor = doc.GetElement(new ElementId((long)results[i]["ElementId"])) as Floor
                            ?? throw new InvalidOperationException("Created floor missing after commit.");
                        var input = shapes[i].Item2.SelectMany(r => r).ToList();
                        var origin = input[0]; XYZ normal = null;
                        for (int j = 1; j < input.Count - 1 && normal == null; j++)
                        {
                            var cross = (input[j] - origin).CrossProduct(input[j + 1] - origin);
                            if (cross.GetLength() > 1e-8) normal = cross.Normalize();
                        }
                        var top = ReadBoundary(floor);
                        if (top.Count == 0) throw new InvalidOperationException("No top faces after commit.");
                        foreach (JObject face in top)
                            foreach (JArray ring in face["RingsMm"])
                                foreach (JObject q in ring)
                                {
                                    var actual = new XYZ((double)q["x"] / 304.8, (double)q["y"] / 304.8, (double)q["z"] / 304.8);
                                    if (Math.Abs((actual - origin).DotProduct(normal)) > 0.2 / 304.8)
                                        throw new InvalidOperationException("Committed top-plane verification failed: " + results[i]["Key"]);
                                }
                        results[i]["VerifiedAfterCommit"] = true;
                    }
                    if (apply) group.Assimilate(); else group.RollBack();
                }
                catch { if (group.GetStatus() == TransactionStatus.Started) group.RollBack(); throw; }
            }
            return new { Success = true, Applied = apply, DryRun = !apply, PreviewToken = token, Created = apply ? results.Count : 0,
                Planned = results.Count, Replaced = apply ? sourceIds.Count : 0, SourceState = sourceState,
                Results = results, Warnings = warnings.Messages, TransientIds = !apply };
        }

        private sealed class SurfaceBatchFailures : IFailuresPreprocessor
        {
            internal readonly List<string> Messages = new List<string>();
            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                bool error = false;
                foreach (var f in accessor.GetFailureMessages())
                {
                    Messages.Add(f.GetDescriptionText());
                    if (f.GetSeverity() == FailureSeverity.Warning) accessor.DeleteWarning(f);
                    else if (f.GetSeverity() == FailureSeverity.Error) error = true;
                }
                return error ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }
    }
}
