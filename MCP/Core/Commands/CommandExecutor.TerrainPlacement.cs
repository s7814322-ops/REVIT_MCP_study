using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        // Stepped placement: the family insertion/ground datum follows the terrain;
        // foundations below that datum remain embedded. Never use the full bbox bottom.
        private object AlignInstancesToTerrain(JObject p)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var ids = (p["elementIds"] as JArray)?.Values<long>().Distinct().ToList();
            if (ids == null || ids.Count == 0 || ids.Count > 10000)
                throw new ArgumentException("Provide 1-10000 explicit elementIds.");
            var terrainId = new ElementId(p["toposolidId"].Value<long>());
            Element terrain = doc.GetElement(terrainId);
            if (terrain == null || terrain.Category == null || terrain.Category.Id != new ElementId(BuiltInCategory.OST_Toposolid))
                throw new ArgumentException("toposolidId must identify a Toposolid in the current document.");
            double offset = (p["groundOffsetMm"]?.Value<double>() ?? 0) / 304.8;
            if (double.IsNaN(offset) || double.IsInfinity(offset)) throw new ArgumentException("Invalid ground offset.");
            var faces = TerrainPlacementFaces(terrain.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })).ToList();
            var bb = terrain.get_BoundingBox(null);
            if (faces.Count == 0 || bb == null) throw new InvalidOperationException("Terrain has no measurable solid faces.");
            var plans = new List<Tuple<FamilyInstance, XYZ, double>>();
            var skipped = new List<object>();
            var stamp = new StringBuilder(terrain.UniqueId).Append('|').Append(doc.PathName).Append('|').Append(offset.ToString("R", CultureInfo.InvariantCulture));
            var faceBounds = new Dictionary<Face, Tuple<double, double, double, double>>();
            // Fingerprint the actual surface, including edits that preserve its bbox.
            foreach (Face face in faces)
            {
                Mesh mesh = face.Triangulate();
                if (mesh.Vertices.Count > 0)
                    faceBounds[face] = Tuple.Create(mesh.Vertices.Min(v => v.X), mesh.Vertices.Max(v => v.X), mesh.Vertices.Min(v => v.Y), mesh.Vertices.Max(v => v.Y));
                foreach (XYZ v in mesh.Vertices)
                    stamp.Append('|').Append(v.X.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(v.Y.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(v.Z.ToString("R", CultureInfo.InvariantCulture));
            }
            foreach (long id in ids.OrderBy(x => x))
            {
                FamilyInstance fi = doc.GetElement(new ElementId(id)) as FamilyInstance;
                LocationPoint lp = fi?.Location as LocationPoint;
                string reason = fi == null || lp == null ? "Not a point-based family instance" :
                    fi.Pinned ? "Pinned" : fi.GroupId != ElementId.InvalidElementId ? "In model group" :
                    fi.SuperComponent != null ? "Nested/shared component" :
                    fi.Host != null && !(fi.Host is Level) ? "Hosted on another element" : null;
                if (reason != null) { skipped.Add(new { ElementId = id, Reason = reason }); stamp.Append('|').Append(id).Append(':').Append(reason); continue; }
                XYZ point = lp.Point;
                var ray = Line.CreateBound(new XYZ(point.X, point.Y, bb.Max.Z + 10), new XYZ(point.X, point.Y, bb.Min.Z - 10));
                var heights = new List<double>();
                foreach (Face face in faces)
                {
                    Tuple<double, double, double, double> bounds;
                    if (!faceBounds.TryGetValue(face, out bounds) || point.X < bounds.Item1 - 1e-6 || point.X > bounds.Item2 + 1e-6 || point.Y < bounds.Item3 - 1e-6 || point.Y > bounds.Item4 + 1e-6) continue;
                    IntersectionResultArray hits;
                    if (face.Intersect(ray, out hits) != SetComparisonResult.Overlap || hits == null) continue;
                    foreach (IntersectionResult hit in hits)
                    {
                        if (hit.XYZPoint == null) continue;
                        var uv = face.Project(hit.XYZPoint)?.UVPoint;
                        if (uv != null && face.ComputeNormal(uv).Z > 1e-6) heights.Add(hit.XYZPoint.Z);
                    }
                }
                if (heights.Count == 0) { skipped.Add(new { ElementId = id, Reason = "Insertion point outside terrain top surface" }); continue; }
                double target = heights.Max() + offset;
                plans.Add(Tuple.Create(fi, point, target));
                stamp.Append('|').Append(fi.UniqueId).Append(':').Append(point.X.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(point.Y.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(point.Z.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(lp.Rotation.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(target.ToString("R", CultureInfo.InvariantCulture));
            }
            string token;
            using (var sha = SHA256.Create()) token = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(stamp.ToString()))).Replace("-", "");
            bool apply = p["apply"]?.Value<bool>() == true && p["dryRun"]?.Value<bool>() == false;
            if (apply && !string.Equals(token, p["previewToken"]?.Value<string>(), StringComparison.Ordinal))
                throw new InvalidOperationException("Preview changed or missing. Run dryRun again before applying.");
            var changed = plans.Where(x => Math.Abs(x.Item3 - x.Item2.Z) > 0.1 / 304.8).ToList();
            using (var tx = new Transaction(doc, "Abby: 圍籬沿地形調整高程"))
            {
                tx.Start();
                var opts = tx.GetFailureHandlingOptions();
                opts.SetFailuresPreprocessor(new TerrainPlacementFailures());
                opts.SetClearAfterRollback(true);
                tx.SetFailureHandlingOptions(opts);
                foreach (var plan in changed)
                    ElementTransformUtils.MoveElement(doc, plan.Item1.Id, new XYZ(0, 0, plan.Item3 - plan.Item2.Z));
                doc.Regenerate();
                foreach (var plan in plans)
                {
                    XYZ actual = ((LocationPoint)plan.Item1.Location).Point;
                    if (Math.Abs(actual.X - plan.Item2.X) > 1e-6 || Math.Abs(actual.Y - plan.Item2.Y) > 1e-6 || Math.Abs(actual.Z - plan.Item3) > 0.1 / 304.8)
                        throw new InvalidOperationException("Placement verification failed; entire batch rolled back.");
                }
                if (apply)
                {
                    if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Terrain placement transaction rolled back.");
                }
                else tx.RollBack();
            }
            return new
            {
                Success = true, DryRun = !apply, Scanned = ids.Count, Planned = changed.Count,
                Updated = apply ? changed.Count : 0, Unchanged = plans.Count - changed.Count,
                Skipped = skipped, PreviewToken = token, ToposolidId = p["toposolidId"].Value<long>(),
                GroundDatum = "Family insertion point; vertical translation only, no tilt",
                Items = plans.Select(x => new { ElementId = x.Item1.Id.ToString(), Xmm = x.Item2.X * 304.8, Ymm = x.Item2.Y * 304.8, OldZmm = x.Item2.Z * 304.8, NewZmm = x.Item3 * 304.8, DeltaZmm = (x.Item3 - x.Item2.Z) * 304.8 }).ToList()
            };
        }

        private static IEnumerable<Face> TerrainPlacementFaces(GeometryElement geometry)
        {
            if (geometry == null) yield break;
            foreach (GeometryObject obj in geometry)
            {
                if (obj is Solid solid && solid.Volume > 1e-9)
                    foreach (Face face in solid.Faces) yield return face;
                else if (obj is GeometryInstance instance)
                    foreach (Face face in TerrainPlacementFaces(instance.GetInstanceGeometry())) yield return face;
            }
        }

        private class TerrainPlacementFailures : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                // Do not conceal constraint failures or present blocking dialogs.
                return accessor.GetFailureMessages().Count > 0 ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }
    }
}
