using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitMCP.Core
{
    // Read-only broad phase plus exact solid intersections. Never uses view visibility.
    internal static class CeilingFloorProjection
    {
        internal static object Read(Document doc, Element element)
        {
            if (!(element is Ceiling ceiling))
                throw new ArgumentException("floorprojection requires a Ceiling.");
            var options = new Options { DetailLevel = ViewDetailLevel.Fine };
            var tops = Solids(ceiling.get_Geometry(options))
                .SelectMany(s => s.Faces.Cast<Face>())
                .OfType<PlanarFace>()
                .Where(f => f.FaceNormal.Z > 0.999999).ToList();
            if (tops.Count == 0)
                throw new InvalidOperationException("No horizontal ceiling top face found.");
            var ceilingBox = ceiling.get_BoundingBox(null);
            var floors = new FilteredElementCollector(doc).OfClass(typeof(Floor))
                .Cast<Floor>().Select(f => new { Floor = f, Box = f.get_BoundingBox(null) })
                .Where(f => f.Box != null && f.Box.Max.Z > ceilingBox.Max.Z &&
                    f.Box.Max.X > ceilingBox.Min.X && f.Box.Min.X < ceilingBox.Max.X &&
                    f.Box.Max.Y > ceilingBox.Min.Y && f.Box.Min.Y < ceilingBox.Max.Y)
                .OrderBy(f => f.Box.Min.Z).ToList();
            var hits = new List<object>();
            var failures = new List<object>();
            foreach (var candidate in floors)
            {
                try
                {
                    double volume = 0;
                    double minZ = double.PositiveInfinity;
                    double maxZ = double.NegativeInfinity;
                    foreach (var top in tops)
                    {
                        // Curve loops include holes and preserve arcs. Extrusion starts
                        // on the ceiling top, so only geometry vertically above it counts.
                        double height = candidate.Box.Max.Z - top.Origin.Z + 1.0;
                        if (height <= 0) continue;
                        var projection = GeometryCreationUtilities.CreateExtrusionGeometry(
                            top.GetEdgesAsCurveLoops(), XYZ.BasisZ, height);
                        foreach (var solid in Solids(candidate.Floor.get_Geometry(options)))
                        {
                            var overlap = BooleanOperationsUtils.ExecuteBooleanOperation(
                                projection, solid, BooleanOperationsType.Intersect);
                            if (overlap.Volume <= 1e-9) continue;
                            volume += overlap.Volume;
                            foreach (Face face in overlap.Faces)
                            {
                                var mesh = face.Triangulate();
                                foreach (XYZ vertex in mesh.Vertices)
                                {
                                    minZ = Math.Min(minZ, vertex.Z);
                                    maxZ = Math.Max(maxZ, vertex.Z);
                                }
                            }
                        }
                    }
                    if (volume <= 1e-9) continue;
                    hits.Add(new
                    {
                        ElementId = candidate.Floor.Id.GetIdValue(),
                        candidate.Floor.Name,
                        Level = doc.GetElement(candidate.Floor.LevelId)?.Name,
                        IntersectionMinZMm = Math.Round(minZ * 304.8, 3),
                        IntersectionMaxZMm = Math.Round(maxZ * 304.8, 3),
                        IntersectionVolumeM3 = volume * Math.Pow(0.3048, 3)
                    });
                }
                catch (Exception ex)
                {
                    failures.Add(new { ElementId = candidate.Floor.Id.GetIdValue(), Error = ex.Message });
                }
            }
            return new
            {
                CeilingId = ceiling.Id.GetIdValue(),
                SearchScope = "Entire active document, all elevations above ceiling; linked documents excluded",
                GeometryMethod = "Exact solid intersection with vertical extrusion of ceiling top faces including holes",
                CandidateCount = floors.Count,
                Floors = hits,
                Failures = failures,
                Complete = failures.Count == 0
            };
        }

        private static IEnumerable<Solid> Solids(GeometryElement geometry)
        {
            if (geometry == null) yield break;
            foreach (GeometryObject item in geometry)
            {
                if (item is Solid solid && solid.Volume > 1e-9) yield return solid;
                if (item is GeometryInstance instance)
                    foreach (var nested in Solids(instance.GetInstanceGeometry())) yield return nested;
            }
        }
    }
}
