#if REVIT2024_OR_GREATER
using System;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using NetTopologySuite.Geometries;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        private object UpdateTerrainSectionProfile(JObject p, JObject spec)
        {
            if (p["spotElevationUpdate"] != null || p["excavation"] != null) throw new ArgumentException("Choose one terrain operation.");
            var doc = _uiApp.ActiveUIDocument.Document;
            var terrain = doc.GetElement(new ElementId(spec.Value<long>("toposolidId"))) as Toposolid ?? throw new ArgumentException("Toposolid required.");
            var level = doc.GetElement(new ElementId(p.Value<long>("levelId"))) as Level ?? throw new ArgumentException("Datum Level required.");
            var view = doc.GetElement(new ElementId(spec.Value<long>("viewId"))) as ViewSection ?? throw new ArgumentException("Section view required.");
            string axis = spec.Value<string>("axis");
            if (axis != "X" && axis != "Y") throw new ArgumentException("Profile axis must be X or Y.");
            if (Math.Abs((axis == "X" ? view.RightDirection.X : view.RightDirection.Y)) < .999 || Math.Abs(view.UpDirection.Z) < .999)
                throw new ArgumentException("Section orientation does not match the profile coordinate axis.");
            if (terrain.Pinned || terrain.GroupId != ElementId.InvalidElementId) throw new ArgumentException("Pinned/grouped terrain unsupported.");
            var controls = (spec["points"] as JArray)?.Select(v => new { Coordinate = v.Value<double>("coordinateMm") / 304.8, Z = level.Elevation + v.Value<double>("elevationMm") / 304.8 }).OrderBy(v => v.Coordinate).ToList();
            if (controls == null || controls.Count < 2 || controls.Count > 32 || controls.Any(v => double.IsNaN(v.Coordinate) || double.IsInfinity(v.Coordinate) || double.IsNaN(v.Z) || double.IsInfinity(v.Z)))
                throw new ArgumentException("Provide 2-32 finite profile points.");
            if (controls.Zip(controls.Skip(1), (a, b) => b.Coordinate - a.Coordinate).Any(d => d < 1 / 304.8)) throw new ArgumentException("Profile stations must differ by at least 1mm.");
            double Height(double c)
            {
                if (c <= controls[0].Coordinate) return controls[0].Z;
                if (c >= controls.Last().Coordinate) return controls.Last().Z;
                for (int i = 1; i < controls.Count; i++)
                    if (c <= controls[i].Coordinate) return controls[i - 1].Z + (controls[i].Z - controls[i - 1].Z) * (c - controls[i - 1].Coordinate) / (controls[i].Coordinate - controls[i - 1].Coordinate);
                throw new InvalidOperationException("Profile interpolation failed.");
            }
            double Coordinate(XYZ v) => axis == "X" ? v.X : v.Y;
            var editor = terrain.GetSlabShapeEditor();
            var original = editor.SlabShapeVertices.Cast<SlabShapeVertex>().Select(v => v.Position).ToList();
            if (original.Count < 3 || original.Count > 15000) throw new InvalidOperationException("Expected 3-15000 existing terrain shape vertices.");
            var offsets = terrain.Parameters.Cast<Parameter>().Where(v => v.StorageType == StorageType.Double && (v.Definition.Name == "距樓層的高度偏移" || v.Definition.Name == "Height Offset From Level")).ToList();
            if (offsets.Count != 1) throw new InvalidOperationException("Terrain base offset is ambiguous.");
            double baseline = ((Level)doc.GetElement(terrain.LevelId)).Elevation + offsets[0].AsDouble();
            var sketch = doc.GetElement(terrain.SketchId) as Sketch ?? throw new InvalidOperationException("Terrain boundary sketch unavailable.");
            var gf = new GeometryFactory();
            var rings = new List<Polygon>();
            foreach (CurveArray loop in sketch.Profile)
            {
                var coords = new List<Coordinate>();
                foreach (Curve curve in loop) foreach (XYZ v in curve.Tessellate())
                    if (coords.Count == 0 || coords.Last().Distance(new Coordinate(v.X, v.Y)) > 1e-7) coords.Add(new Coordinate(v.X, v.Y));
                if (!coords[0].Equals2D(coords.Last())) coords.Add(coords[0].Copy());
                var polygon = gf.CreatePolygon(coords.ToArray());
                if (!polygon.IsValid) throw new InvalidOperationException("Invalid terrain outline.");
                rings.Add(polygon);
            }
            var outer = rings.OrderByDescending(v => v.Area).First();
            NetTopologySuite.Geometries.Geometry footprint = outer;
            foreach (var hole in rings.Where(v => v != outer))
            {
                if (!outer.Covers(hole)) throw new InvalidOperationException("Disconnected terrain boundaries unsupported.");
                footprint = footprint.Difference(hole);
            }
            var cutters = InstanceVoidCutUtils.GetCuttingVoidInstances(terrain).ToList();
            var cutLevels = new Dictionary<long, Tuple<double, double>>();
            double AreaAt(double z) => ExcavationSolids(terrain).SelectMany(s => s.Faces.Cast<Face>()).OfType<PlanarFace>().Where(f => f.FaceNormal.Z > .99 && Math.Abs(f.Origin.Z - z) < 1 / 304.8).Sum(f => f.Area);
            foreach (var id in cutters)
            {
                var cutter = doc.GetElement(id);
                if (cutter.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() != "AbbyExcavation:" + terrain.UniqueId || !(cutter.Location is LocationPoint lp))
                    throw new InvalidOperationException("Unrecognized terrain cutter; no modifications allowed.");
                cutLevels[id.Value] = Tuple.Create(lp.Point.Z, AreaAt(lp.Point.Z));
                if (controls.Min(v => v.Z) <= lp.Point.Z + 1 / 304.8) throw new InvalidOperationException("Profile reaches excavation bottom.");
            }
            var beforeBox = terrain.get_BoundingBox(null);
            string seed = terrain.UniqueId + "|" + level.UniqueId + "|" + terrain.GetTypeId() + "|" + spec.ToString(Newtonsoft.Json.Formatting.None) + "|" + JArray.FromObject(original.Select(v => new[] { v.X, v.Y, v.Z })).ToString(Newtonsoft.Json.Formatting.None) + "|" + string.Join(";", cutLevels.Select(v => v.Key + ":" + v.Value));
            string token;
            using (var hash = SHA256.Create()) token = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(seed))).Replace("-", "");
            bool apply = p.Value<bool?>("apply") == true && p.Value<bool?>("dryRun") == false;
            if (apply && p.Value<string>("previewToken") != token) throw new InvalidOperationException("Run a fresh matching preview first.");
            var failures = new TerrainFailures();
            int updated = 0, breakLines = 0, newVertices = 0;
            double residual = 0;
            using (var group = new TransactionGroup(doc, "Abby: 地形依剖面坡線調整"))
            {
                group.Start();
                try
                {
                    using (var tx = new Transaction(doc, "Apply section profile and preserve excavation"))
                    {
                        tx.Start();
                        tx.SetFailureHandlingOptions(tx.GetFailureHandlingOptions().SetFailuresPreprocessor(failures).SetClearAfterRollback(true));
                        foreach (var id in cutters) InstanceVoidCutUtils.RemoveInstanceVoidCut(doc, terrain, doc.GetElement(id));
                        doc.Regenerate();
                        editor = terrain.GetSlabShapeEditor();
                        if (!editor.IsEnabled) editor.Enable();
                        var pointMethod = typeof(SlabShapeEditor).GetMethod("AddPoint", new[] { typeof(XYZ) }) ?? typeof(SlabShapeEditor).GetMethod("DrawPoint", new[] { typeof(XYZ) });
                        if (pointMethod == null) throw new InvalidOperationException("Slab shape point API unavailable.");
                        SlabShapeVertex VertexAt(Coordinate xy)
                        {
                            var nearest = editor.SlabShapeVertices.Cast<SlabShapeVertex>().FirstOrDefault(v => Math.Abs(v.Position.X - xy.X) < .1 / 304.8 && Math.Abs(v.Position.Y - xy.Y) < .1 / 304.8);
                            if (nearest != null) return nearest;
                            var added = (SlabShapeVertex)pointMethod.Invoke(editor, new object[] { new XYZ(xy.X, xy.Y, baseline) });
                            if (added == null) throw new InvalidOperationException("Cannot add profile break point.");
                            newVertices++;
                            return added;
                        }
                        var env = footprint.EnvelopeInternal;
                        foreach (var c in controls)
                        {
                            var endpoints = axis == "Y" ? new[] { new Coordinate(env.MinX - 10, c.Coordinate), new Coordinate(env.MaxX + 10, c.Coordinate) } : new[] { new Coordinate(c.Coordinate, env.MinY - 10), new Coordinate(c.Coordinate, env.MaxY + 10) };
                            var intersection = footprint.Intersection(gf.CreateLineString(endpoints));
                            for (int n = 0; n < intersection.NumGeometries; n++)
                            {
                                var line = intersection.GetGeometryN(n) as LineString;
                                if (line == null || line.Length < 10 / 304.8) continue;
                                var a = VertexAt(line.Coordinates.First()); var b = VertexAt(line.Coordinates.Last());
#if REVIT2026_OR_GREATER
                                editor.AddSplitLine(a, b);
#else
                                editor.DrawSplitLine(a, b);
#endif
                                breakLines++;
                            }
                        }
                        doc.Regenerate();
                        var vertices = editor.SlabShapeVertices.Cast<SlabShapeVertex>().ToList();
                        updated = vertices.Count(v => Math.Abs(v.Position.Z - Height(Coordinate(v.Position))) > .1 / 304.8);
                        // Toposolid vertices can have individual original-height datums.
                        // Calibrate each vertex at offset zero rather than assuming that
                        // Level + HeightOffset is the common SlabShapeEditor datum.
                        foreach (var v in vertices) editor.ModifySubElement(v, 0);
                        doc.Regenerate();
                        vertices = editor.SlabShapeVertices.Cast<SlabShapeVertex>().ToList();
                        foreach (var v in vertices)
                        {
                            double target = Height(Coordinate(v.Position));
                            editor.ModifySubElement(v, target - v.Position.Z);
                        }
                        doc.Regenerate();
                        double vertexResidual = editor.SlabShapeVertices.Cast<SlabShapeVertex>().Max(v => Math.Abs(v.Position.Z - Height(Coordinate(v.Position))) * 304.8);
                        if (vertexResidual > 1) throw new InvalidOperationException("Calibrated vertex elevation verification failed; rollback. Max vertex error mm=" + vertexResidual);
                        // Validate the entire uncut top, including triangles spanning break stations.
                        foreach (var solid in ExcavationSolids(terrain)) foreach (Face face in solid.Faces)
                        {
                            var uvBounds = face.GetBoundingBox();
                            var normal = face.ComputeNormal(new UV((uvBounds.Min.U + uvBounds.Max.U) / 2, (uvBounds.Min.V + uvBounds.Max.V) / 2));
                            if (normal.Z <= 1e-6) continue;
                            var mesh = face.Triangulate();
                            for (int n = 0; n < mesh.NumTriangles; n++)
                            {
                                var t = mesh.get_Triangle(n); var a = t.get_Vertex(0); var b = t.get_Vertex(1); var c = t.get_Vertex(2);
                                var center = (a + b + c) / 3;
                                residual = Math.Max(residual, Math.Abs(center.Z - Height(Coordinate(center))) * 304.8);
                            }
                        }
                        if (residual > 5 || editor.SlabShapeVertices.Cast<SlabShapeVertex>().Any(v => Math.Abs(v.Position.Z - Height(Coordinate(v.Position))) * 304.8 > 1))
                            throw new InvalidOperationException("Profile surface verification failed; entire operation rolled back. Max error mm=" + residual);
                        foreach (var id in cutters) InstanceVoidCutUtils.AddInstanceVoidCut(doc, terrain, doc.GetElement(id));
                        if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Terrain transaction rolled back: " + string.Join(";", failures.Messages));
                    }
                    var afterBox = terrain.get_BoundingBox(null);
                    if (Math.Abs(beforeBox.Min.X - afterBox.Min.X) > 1e-6 || Math.Abs(beforeBox.Min.Y - afterBox.Min.Y) > 1e-6 || Math.Abs(beforeBox.Max.X - afterBox.Max.X) > 1e-6 || Math.Abs(beforeBox.Max.Y - afterBox.Max.Y) > 1e-6)
                        throw new InvalidOperationException("Terrain XY outline changed; rollback.");
                    if (cutters.Any(id => !InstanceVoidCutUtils.InstanceVoidCutExists(terrain, doc.GetElement(id))) || cutLevels.Values.Any(v => Math.Abs(AreaAt(v.Item1) - v.Item2) * .09290304 > .01))
                        throw new InvalidOperationException("Excavation boundary/bottom changed; rollback.");
                    if (apply) { if (group.Assimilate() != TransactionStatus.Committed) throw new InvalidOperationException("Terrain commit failed."); }
                    else group.RollBack();
                }
                catch { if (group.GetStatus() == TransactionStatus.Started) group.RollBack(); throw; }
            }
            return new { Success = true, Applied = apply, DryRun = !apply, ToposolidId = terrain.Id.Value, OriginalVertexCount = original.Count, PlannedVertexUpdates = updated, Updated = apply ? updated : 0, AddedVertices = newVertices, BreakLines = breakLines, MaxSurfaceErrorMm = residual, PreservedCutters = cutters.Select(id => id.Value).ToArray(), EndBehavior = "constant endpoint elevation outside control range", Profile = spec["points"], PreviewToken = token, Warnings = failures.Messages };
        }
    }
}
#endif
