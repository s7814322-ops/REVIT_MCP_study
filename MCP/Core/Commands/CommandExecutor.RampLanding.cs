using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using NetTopologySuite.Geometries;
using NGeometry = NetTopologySuite.Geometries.Geometry;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        private sealed class RampLanding
        {
            internal Line Path;
            internal NGeometry Footprint;
            internal double Low, High, LowContact, HighContact, Start, End;
            internal double SlopedLength => Start - LowContact + HighContact - End;
            internal double Platform => Low + (High - Low) * (Start - LowContact) / SlopedLength;
            internal double Elevation(double station)
            {
                if (station <= LowContact) return Low;
                if (station < Start) return Low + (High - Low) * (station - LowContact) / SlopedLength;
                if (station <= End) return Platform;
                if (station < HighContact) return Platform + (High - Low) * (station - End) / SlopedLength;
                return High;
            }
        }

        private RampLanding ReadRampLanding(Document doc, Floor floor, JObject args)
        {
            List<Element> Read(string key)
            {
                var array = args[key] as JArray;
                if (array == null || array.Count != 2 || array.Any(t => t.Type != JTokenType.Integer))
                    throw new ArgumentException(key + " requires exactly two IDs.");
                var elements = array.Values<long>().Select(id => doc.GetElement(new ElementId(id))
                    ?? throw new ArgumentException("Element not found: " + id)).ToList();
                if (elements[0].Id == elements[1].Id) throw new ArgumentException("Duplicate " + key);
                return elements;
            }
            var walls = Read("landingWallIds").Select(e => e as Wall ?? throw new ArgumentException("Wall required.")).ToList();
            var connections = Read("connectionFloorIds").Select(e => e as Floor ?? throw new ArgumentException("Connection floor required.")).ToList();
            if (connections.Any(f => f.Id == floor.Id)) throw new ArgumentException("Connection cannot be the shaped floor.");
            var wallLines = walls.Select(w => (w.Location as LocationCurve)?.Curve as Line
                ?? throw new ArgumentException("Straight platform walls required.")).ToList();
            if (wallLines.Any(l => Math.Abs(l.Direction.Z) > 1e-8) ||
                Math.Abs(wallLines[0].Direction.DotProduct(wallLines[1].Direction)) < 0.999999)
                throw new ArgumentException("Parallel horizontal wall axes required.");
            PlanarFace Top(Floor f)
            {
                var faces = FramingFloorSolids(f.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }))
                    .SelectMany(s => s.Faces.Cast<Face>()).OfType<PlanarFace>().Where(p => p.FaceNormal.Z > 0.999999).ToList();
                if (faces.Count != 1) throw new ArgumentException("A single horizontal floor top is required: " + f.Id.GetIdValue());
                return faces[0];
            }
            double sourceBaseline = ((Level)doc.GetElement(floor.LevelId)).Elevation +
                floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).AsDouble();
            var sorted = connections.Select(f => new { Floor = f, Top = Top(f) }).OrderBy(f => f.Top.Origin.Z).ToList();
            var result = new RampLanding { Low = sorted[0].Top.Origin.Z, High = sorted[1].Top.Origin.Z };
            if (result.High - result.Low < 1 / 304.8) throw new ArgumentException("Connection elevations must differ.");
            NGeometry Footprint(Floor f)
            {
                var pieces = new List<NGeometry>();
                var faces = f.Id == floor.Id
                    ? FramingFloorSolids(f.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }))
                        .SelectMany(s => s.Faces.Cast<Face>()).OfType<PlanarFace>().Where(p => p.FaceNormal.Z > 0.1).ToList()
                    : new List<PlanarFace> { Top(f) };
                foreach (var face in faces)
                {
                var mesh = face.Triangulate();
                for (int i = 0; i < mesh.NumTriangles; i++)
                {
                    var triangle = mesh.get_Triangle(i);
                    var points = Enumerable.Range(0, 3).Select(j => triangle.get_Vertex(j))
                        .Select(p => new Coordinate(Math.Round(p.X * 304.8, 3), Math.Round(p.Y * 304.8, 3))).ToList();
                    points.Add(points[0].Copy());
                    var polygon = PlanarFloorRegions.Factory.CreatePolygon(points.ToArray());
                    if (polygon.Area > 0.001) pieces.Add(polygon);
                }
                }
                return PlanarFloorRegions.Union(pieces);
            }
            var shape = Footprint(floor);
            result.Footprint = shape;
            var lowShape = Footprint(sorted[0].Floor);
            var highShape = Footprint(sorted[1].Floor);
            NGeometry Clip(NGeometry a, NGeometry b) => PlanarFloorRegions.Union(PlanarFloorRegions.Polygons(a.Intersection(b)));
            var lowOverlap = Clip(shape, lowShape);
            var highOverlap = Clip(shape, highShape);
            if (lowOverlap.IsEmpty || highOverlap.IsEmpty) throw new ArgumentException("Both connection floors must overlap the shaped floor in plan.");
            XYZ axis = XYZ.BasisZ.CrossProduct(wallLines[0].Direction).Normalize();
            double Project(Coordinate p) => (p.X * axis.X + p.Y * axis.Y) / 304.8;
            if (Project(highOverlap.Centroid.Coordinate) < Project(lowOverlap.Centroid.Coordinate)) axis = -axis;
            double minimum = shape.Coordinates.Min(Project), maximum = shape.Coordinates.Max(Project);
            var center = shape.Centroid.Coordinate;
            var anchor = new XYZ(center.X / 304.8, center.Y / 304.8, sourceBaseline);
            double anchorStation = anchor.DotProduct(axis);
            result.Path = Line.CreateBound(anchor + axis * (minimum - anchorStation), anchor + axis * (maximum - anchorStation));
            var wallsSorted = walls.Select((w, i) => new { Wall = w, Line = wallLines[i], Station = wallLines[i].GetEndPoint(0).DotProduct(axis) })
                .OrderBy(w => w.Station).ToList();
            result.Start = wallsSorted[0].Station + wallsSorted[0].Wall.Width / 2 - minimum;
            result.End = wallsSorted[1].Station - wallsSorted[1].Wall.Width / 2 - minimum;
            // Find continuous full-width contact from each end. A small side
            // overlap must not shorten the ramp by its bounding-box extent.
            double Contact(NGeometry overlap, bool fromLow)
            {
                var cuts = shape.Coordinates.Concat(overlap.Coordinates).Select(Project)
                    .Append(minimum).Append(maximum).Distinct().OrderBy(v => v).ToList();
                var spans = Enumerable.Range(1, cuts.Count - 1).Select(i => (A: cuts[i - 1], B: cuts[i])).ToList();
                if (!fromLow) spans.Reverse();
                double contact = fromLow ? minimum : maximum;
                var transverse = new XYZ(-axis.Y, axis.X, 0);
                var buffered = overlap.Buffer(0.01);
                foreach (var span in spans)
                {
                    double station = (span.A + span.B) / 2;
                    var p = anchor + axis * (station - anchorStation);
                    var a = p - transverse * 10000;
                    var b = p + transverse * 10000;
                    var section = shape.Intersection(PlanarFloorRegions.Factory.CreateLineString(new[]
                    { new Coordinate(a.X * 304.8, a.Y * 304.8), new Coordinate(b.X * 304.8, b.Y * 304.8) }));
                    if (section.IsEmpty || !buffered.Covers(section)) break;
                    contact = fromLow ? span.B : span.A;
                }
                return contact - minimum;
            }
            result.LowContact = Contact(lowOverlap, true);
            result.HighContact = Contact(highOverlap, false);
            double length = maximum - minimum;
            double tolerance = 1 / 304.8;
            if (result.LowContact < tolerance) result.LowContact = 0;
            if (length - result.HighContact < tolerance) result.HighContact = length;
            if (result.Start <= result.LowContact + tolerance || result.End <= result.Start + tolerance ||
                result.HighContact <= result.End + tolerance)
                throw new ArgumentException("Wall landing must lie between the two full-width floor contacts.");
            return result;
        }

        private object RepairExistingLanding(Floor floor, RampLanding landing, JObject args)
        {
            var doc = floor.Document;
            var editor = floor.GetSlabShapeEditor();
            var origin = landing.Path.GetEndPoint(0);
            var axis = landing.Path.Direction;
            double Target(XYZ p) => landing.Elevation(Math.Max(0, Math.Min(landing.Path.Length, (p - origin).DotProduct(axis))));
            var before = editor.SlabShapeVertices.Cast<SlabShapeVertex>().Select(v => RampPoint(v.Position)).ToList();
            var token = PlanarFloorRegions.Hash(floor.UniqueId + JArray.FromObject(before) +
                landing.Start + ":" + landing.End + ":" + landing.LowContact + ":" + landing.HighContact + ":" + landing.Low + ":" + landing.High);
            bool write = FramingFloorFlag(args, "apply", false) && !FramingFloorFlag(args, "dryRun", true);
            if (write)
            {
                if ((string)args["previewToken"] != token) throw new ArgumentException("Matching previewToken required.");
                using (var tx = new Transaction(doc, "Repair ramp elevations after profile edit"))
                {
                    tx.Start();
                    tx.SetFailureHandlingOptions(tx.GetFailureHandlingOptions().SetFailuresPreprocessor(new FramingFloorFailures()).SetClearAfterRollback(true));
                    try
                    {
                        // Profile edits can remove explicit creases. Restore each
                        // grade break before assigning vertex elevations.
                        var transverse = new XYZ(-axis.Y, axis.X, 0);
                        var addPoint = typeof(SlabShapeEditor).GetMethod("AddPoint", new[] { typeof(XYZ) })
                            ?? typeof(SlabShapeEditor).GetMethod("DrawPoint", new[] { typeof(XYZ) });
                        var addLine = typeof(SlabShapeEditor).GetMethod("AddSplitLine", new[] { typeof(SlabShapeVertex), typeof(SlabShapeVertex) })
                            ?? typeof(SlabShapeEditor).GetMethod("DrawSplitLine", new[] { typeof(SlabShapeVertex), typeof(SlabShapeVertex) });
                        XYZ SurfacePoint(Coordinate xy)
                        {
                            foreach (var solid in FramingFloorSolids(floor.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })))
                                foreach (Face face in solid.Faces)
                                {
                                    if (!(face is PlanarFace plane) || plane.FaceNormal.Z <= 0.1) continue;
                                    double x = xy.X / 304.8, y = xy.Y / 304.8;
                                    double z = plane.Origin.Z - (plane.FaceNormal.X * (x - plane.Origin.X) + plane.FaceNormal.Y * (y - plane.Origin.Y)) / plane.FaceNormal.Z;
                                    var point = new XYZ(x, y, z);
                                    var projected = plane.Project(point);
                                    if (projected != null && (plane.IsInside(projected.UVPoint) ||
                                        plane.EdgeLoops.Cast<EdgeArray>().SelectMany(e => e.Cast<Edge>()).Any(e => e.AsCurve().Distance(point) < 0.1 / 304.8))) return point;
                                }
                            throw new InvalidOperationException("Grade-break endpoint has no floor top surface.");
                        }
                        SlabShapeVertex Vertex(XYZ point)
                        {
                            var existing = editor.SlabShapeVertices.Cast<SlabShapeVertex>().FirstOrDefault(v =>
                                Math.Abs(v.Position.X - point.X) < 0.01 / 304.8 && Math.Abs(v.Position.Y - point.Y) < 0.01 / 304.8);
                            return existing ?? (SlabShapeVertex)addPoint.Invoke(editor, new object[] { point });
                        }
                        IEnumerable<LineString> Lines(NGeometry g)
                        {
                            if (g is LineString line) yield return line;
                            else if (g is GeometryCollection collection)
                                for (int i = 0; i < collection.NumGeometries; i++)
                                    foreach (var linePart in Lines(collection.GetGeometryN(i))) yield return linePart;
                        }
                        foreach (double station in new[] { landing.LowContact, landing.Start, landing.End, landing.HighContact }.Distinct())
                        {
                            if (station < 0.1 / 304.8 || landing.Path.Length - station < 0.1 / 304.8) continue;
                            var center = origin + axis * station;
                            var a = center - transverse * 10000;
                            var b = center + transverse * 10000;
                            var cross = PlanarFloorRegions.Factory.CreateLineString(new[] {
                                new Coordinate(a.X * 304.8, a.Y * 304.8), new Coordinate(b.X * 304.8, b.Y * 304.8) });
                            foreach (var line in Lines(landing.Footprint.Intersection(cross)))
                            {
                                if (line.Length < doc.Application.ShortCurveTolerance * 304.8) continue;
                                var p = SurfacePoint(line.Coordinates.First());
                                var q = SurfacePoint(line.Coordinates.Last());
                                if (editor.SlabShapeCreases.Cast<SlabShapeCrease>().Any(c => RampHasExactCrease(c, p, q))) continue;
                                var vp = Vertex(p);
                                var vq = Vertex(q);
                                addLine.Invoke(editor, new object[] { vp, vq });
                                doc.Regenerate();
                            }
                        }
                        foreach (SlabShapeVertex vertex in editor.SlabShapeVertices.Cast<SlabShapeVertex>().ToList())
                            editor.ModifySubElement(vertex, Target(vertex.Position) - origin.Z);
                        doc.Regenerate();
                        foreach (var solid in FramingFloorSolids(floor.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })))
                            foreach (Face face in solid.Faces)
                            {
                                if (!(face is PlanarFace plane) || plane.FaceNormal.Z <= 0.1) continue;
                                var mesh = face.Triangulate();
                                for (int i = 0; i < mesh.NumTriangles; i++)
                                {
                                    var tri = mesh.get_Triangle(i);
                                    var samples = Enumerable.Range(0, 3).Select(j => tri.get_Vertex(j)).ToList();
                                    samples.Add((samples[0] + samples[1] + samples[2]) / 3);
                                    if (samples.Any(p => Math.Abs(p.Z - Target(p)) * 304.8 > 0.1))
                                        throw new InvalidOperationException("Profile topology crosses a ramp break; repair rolled back.");
                                }
                            }
                        if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Ramp repair rolled back.");
                    }
                    catch { if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack(); throw; }
                }
            }
            return new { Success = true, PreviewToken = token, Committed = write, FloorId = floor.Id.GetIdValue(),
                LowElevationMm = landing.Low * 304.8, HighElevationMm = landing.High * 304.8,
                LandingElevationMm = landing.Platform * 304.8, RisePerMetreMm = (landing.High - landing.Low) / landing.SlopedLength * 1000 };
        }
    }
}
