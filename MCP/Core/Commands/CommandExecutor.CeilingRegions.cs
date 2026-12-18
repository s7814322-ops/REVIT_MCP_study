using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Overlay;
using NetTopologySuite.Operation.OverlayNG;
using NGeometry = NetTopologySuite.Geometries.Geometry;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        private object CreateCeilingRegions(JObject args)
        {
            var doc = _uiApp.ActiveUIDocument.Document;
            var source = doc.GetElement(new ElementId(FramingFloorId(args, "ceilingId"))) as Ceiling
                ?? throw new ArgumentException("Source ceiling not found.");
            if (source.GroupId != ElementId.InvalidElementId || source.DesignOption != null)
                throw new ArgumentException("Grouped/design-option ceilings are unsupported.");
            var floorTokens = args["ceilingFloorIds"] as JArray;
            if (floorTokens == null || floorTokens.Count == 0 || floorTokens.Any(t => t.Type != JTokenType.Integer))
                throw new ArgumentException("Explicit ceilingFloorIds required.");
            var floors = floorTokens.Values<long>().Distinct().Select(id =>
                doc.GetElement(new ElementId(id)) as Floor ?? throw new ArgumentException("Floor not found: " + id)).ToList();
            var box = source.get_BoundingBox(null) ?? throw new InvalidOperationException("No ceiling geometry.");
            var type = doc.GetElement(source.GetTypeId()) as CeilingType;
            double thickness = type?.GetCompoundStructure()?.GetWidth() ?? 0;
            if (thickness <= 0) throw new ArgumentException("A compound ceiling type is required.");
            if (Math.Abs(box.Max.Z - box.Min.Z - thickness) * 304.8 > 0.1)
                throw new ArgumentException("Source ceiling must be horizontal and uniform thickness.");
            var footprint = FramingFloorFootprint(source, box.Min.Z - 1, box.Max.Z + 1);
            // Touching edges can return a collection of polygons and lines.
            // Only area components belong in subsequent area overlays.
            NGeometry Clip(NGeometry a, NGeometry b) => PlanarFloorRegions.Union(
                PlanarFloorRegions.Polygons(OverlayNG.Overlay(a, b,
                    SpatialFunction.Intersection, PlanarFloorRegions.Precision)));
            var groups = new Dictionary<double, List<NGeometry>>();
            double bandTop = floors.Max(f => f.get_BoundingBox(null).Max.Z);
            foreach (var floor in floors)
            {
                var fb = floor.get_BoundingBox(null);
                var bottomFaces = FramingFloorSolids(floor.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }))
                    .SelectMany(s => s.Faces.Cast<Face>()).OfType<PlanarFace>()
                    .Where(f => f.FaceNormal.Z < -0.999999).ToList();
                var bottomHeights = bottomFaces.Select(f => Math.Round(f.Origin.Z * 304.8, 3)).Distinct().ToList();
                if (bottomHeights.Count != 1 || Math.Abs(bottomHeights[0] - fb.Min.Z * 304.8) > 0.1)
                    throw new ArgumentException("Floor underside is not a single horizontal plane: " + floor.Id.GetIdValue());
                double z = bottomHeights[0];
                if (z <= box.Max.Z * 304.8) throw new ArgumentException("Floor is not above source ceiling.");
                var shape = Clip(footprint, FramingFloorFootprint(floor, fb.Min.Z - 1, fb.Max.Z + 1));
                if (shape.IsEmpty) throw new ArgumentException("Floor has no source ceiling overlap: " + floor.Id.GetIdValue());
                if (!groups.ContainsKey(z)) groups[z] = new List<NGeometry>();
                groups[z].Add(shape);
            }
            var groupShapes = groups.ToDictionary(g => g.Key, g => PlanarFloorRegions.Union(g.Value));
            var keys = groupShapes.Keys.OrderBy(z => z).ToList();
            // At each XY position use the nearest slab above the ceiling.
            var lowerCoverage = PlanarFloorRegions.Factory.CreatePolygon() as NGeometry;
            foreach (double key in keys)
            {
                var fullShape = groupShapes[key];
                groupShapes[key] = PlanarFloorRegions.Union(PlanarFloorRegions.Polygons(
                    PlanarFloorRegions.Difference(fullShape, lowerCoverage)));
                lowerCoverage = PlanarFloorRegions.Union(new[] { lowerCoverage, fullShape });
            }
            var obstacles = new List<NGeometry>();
            var memberIds = new List<long>();
            var excludedItems = new JArray();
            var memberExclusions = new List<NGeometry>();
            // A ceiling can occupy only part of a structural bay. Find the full
            // enclosure around the selected slabs before clipping back to it.
            var floorBoxes = floors.Select(f => f.get_BoundingBox(null)).ToList();
            double searchMinX = Math.Min(box.Min.X, floorBoxes.Min(b => b.Min.X));
            double searchMinY = Math.Min(box.Min.Y, floorBoxes.Min(b => b.Min.Y));
            double searchMaxX = Math.Max(box.Max.X, floorBoxes.Max(b => b.Max.X));
            double searchMaxY = Math.Max(box.Max.Y, floorBoxes.Max(b => b.Max.Y));
            foreach (var member in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance))
                .WhereElementIsNotElementType().Cast<FamilyInstance>().Where(e =>
                    e.Category?.Id.GetIdValue() == (long)BuiltInCategory.OST_StructuralFraming ||
                    e.Category?.Id.GetIdValue() == (long)BuiltInCategory.OST_StructuralColumns))
            {
                var mb = member.get_BoundingBox(null);
                if (mb == null || mb.Max.Z <= box.Min.Z || mb.Min.Z >= bandTop ||
                    mb.Max.X < searchMinX - 1 || mb.Min.X > searchMaxX + 1 ||
                    mb.Max.Y < searchMinY - 1 || mb.Min.Y > searchMaxY + 1) continue;
                if (member.DesignOption != null) throw new ArgumentException("Design-option member encountered.");
                try
                {
                    obstacles.Add(FramingFloorFootprint(member, box.Min.Z, bandTop));
                }
                catch (Exception ex) when (FramingFloorRecoverable(ex))
                {
                    var envelope = FramingFloorEnvelope(member);
                    obstacles.Add(envelope);
                    memberExclusions.Add(envelope);
                    excludedItems.Add(new JObject { ["ElementId"] = member.Id.GetIdValue(), ["Reason"] = ex.Message });
                }
                memberIds.Add(member.Id.GetIdValue());
            }
            var closed = PlanarFloorRegions.Union(PlanarFloorRegions.Find(obstacles));
            var level = doc.GetElement(source.LevelId) as Level ?? throw new InvalidOperationException("Ceiling level missing.");
            var phaseId = doc.ActiveView.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId;
            var walls = new List<Wall>();
            foreach (var wall in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>())
            {
                var wb = wall.get_BoundingBox(null);
                if (wb == null || wb.Max.Z <= level.Elevation || wb.Min.Z >= keys.Max() / 304.8 ||
                    wb.Max.X < searchMinX - 1 || wb.Min.X > searchMaxX + 1 ||
                    wb.Max.Y < searchMinY - 1 || wb.Min.Y > searchMaxY + 1) continue;
                if (phaseId != ElementId.InvalidElementId)
                {
                    var status = wall.GetPhaseStatus(phaseId);
                    if (status != ElementOnPhaseStatus.New && status != ElementOnPhaseStatus.Existing) continue;
                }
                walls.Add(wall);
            }
            var plans = new List<(double Top, Polygon Polygon, IList<CurveLoop> Loops, string BoundarySource)>();
            var wallIds = new HashSet<long>();
            var unresolved = new JArray();
            foreach (var group in groupShapes.OrderBy(g => g.Key))
            {
                if (group.Value.IsEmpty) continue;
                foreach (var polygon in PlanarFloorRegions.Polygons(Clip(group.Value, closed)))
                    if (polygon.Area > 1000 && !memberExclusions.Any(e => PlanarFloorRegions.IsNearExcluded(polygon, e)))
                        plans.Add((group.Key, polygon, FramingFloorLoops(polygon, doc.Application.ShortCurveTolerance), "BeamsColumns"));
                var remainder = PlanarFloorRegions.Union(PlanarFloorRegions.Polygons(PlanarFloorRegions.Difference(group.Value, closed)));
                var fallbackClosed = PlanarFloorRegions.Factory.CreatePolygon() as NGeometry;
                var wallExclusions = new List<NGeometry>();
                if (remainder.Area > 1000)
                {
                    var fallbackObstacles = new List<NGeometry>(obstacles);
                    // Search down from this underside to the source level. Whole
                    // wall projection includes headers across door openings.
                    foreach (var wall in walls)
                    {
                        if (!FramingFloorInBand(wall, level.Elevation, group.Key / 304.8)) continue;
                        if (wall.DesignOption != null) throw new ArgumentException("Design-option wall encountered.");
                        NGeometry shape;
                        try
                        {
                            shape = FramingFloorFootprint(wall, level.Elevation, group.Key / 304.8);
                        }
                        catch (Exception ex) when (FramingFloorRecoverable(ex))
                        {
                            shape = FramingFloorEnvelope(wall);
                            wallExclusions.Add(shape);
                            excludedItems.Add(new JObject { ["ElementId"] = wall.Id.GetIdValue(), ["Reason"] = ex.Message });
                        }
                        if (shape.IsEmpty) continue;
                        fallbackObstacles.Add(shape);
                        wallIds.Add(wall.Id.GetIdValue());
                    }
                    fallbackClosed = PlanarFloorRegions.Union(PlanarFloorRegions.Find(fallbackObstacles));
                    foreach (var polygon in PlanarFloorRegions.Polygons(Clip(remainder, fallbackClosed)))
                        if (polygon.Area > 1000 && !memberExclusions.Concat(wallExclusions).Any(e => PlanarFloorRegions.IsNearExcluded(polygon, e)))
                            plans.Add((group.Key, polygon, FramingFloorLoops(polygon, doc.Application.ShortCurveTolerance), "WallFallback"));
                }
                var planned = PlanarFloorRegions.Union(plans.Where(p => p.Top == group.Key).Select(p => (NGeometry)p.Polygon));
                double uncovered = PlanarFloorRegions.Difference(group.Value, planned).Area;
                if (uncovered > 1000) unresolved.Add(new JObject { ["TopMm"] = group.Key, ["UnenclosedAreaM2"] = uncovered / 1000000 });
            }
            if (plans.Count == 0) throw new InvalidOperationException("No ceiling regions found.");
            var rows = new JArray(plans.Select(p => new JObject
            {
                ["TopMm"] = p.Top, ["AreaM2"] = p.Polygon.Area / 1000000, ["BoundarySource"] = p.BoundarySource,
                ["BoundaryMm"] = FramingFloorCoordinates(p.Polygon.ExteriorRing.Coordinates)
            }));
            string token = PlanarFloorRegions.Hash(source.UniqueId + source.GetTypeId().GetIdValue() +
                source.LevelId.GetIdValue() + ":" + thickness + ":" + box.Min.Z + ":" + box.Max.Z + ":" +
                string.Join(",", floors.Select(f => f.Id.GetIdValue()).OrderBy(id => id)) +
                footprint.AsText() + string.Join(";", plans.Select(p => p.Top + ":" + PlanarFloorRegions.Key(p.Polygon))));
            bool write = FramingFloorFlag(args, "apply", false) && !FramingFloorFlag(args, "dryRun", true);
            if (!write) return new { DryRun = true, PreviewToken = token, Regions = rows, MemberIds = memberIds, WallIds = wallIds, Unresolved = unresolved, ExcludedItems = excludedItems, SourceRetained = true };
            if ((string)args["previewToken"] != token) throw new ArgumentException("A matching previewToken is required.");
            var created = new List<long>();
            var unchanged = new List<long>();
            var existing = new FilteredElementCollector(doc).OfClass(typeof(Ceiling)).Cast<Ceiling>()
                .Where(c => c.Id != source.Id && c.GetTypeId() == source.GetTypeId()).ToList();
            using (var transaction = new Transaction(doc, "Abby ceilings below floor regions"))
            {
                transaction.Start();
                var handling = transaction.GetFailureHandlingOptions();
                handling.SetFailuresPreprocessor(new FramingFloorFailures());
                transaction.SetFailureHandlingOptions(handling);
                try
                {
                    foreach (var plan in plans)
                    {
                        var matches = existing.Where(c =>
                        {
                            var eb = c.get_BoundingBox(null);
                            if (eb == null || Math.Abs(eb.Max.Z * 304.8 - plan.Top) > 0.1) return false;
                            if (eb.Max.X < box.Min.X || eb.Min.X > box.Max.X || eb.Max.Y < box.Min.Y || eb.Min.Y > box.Max.Y) return false;
                            var shape = FramingFloorFootprint(c, eb.Min.Z - 1, eb.Max.Z + 1);
                            return PlanarFloorRegions.Key(shape) == PlanarFloorRegions.Key(plan.Polygon);
                        }).ToList();
                        if (matches.Count > 0)
                        {
                            unchanged.AddRange(matches.Select(c => (long)c.Id.GetIdValue()));
                            continue;
                        }
                        var ceiling = Ceiling.Create(doc, plan.Loops, source.GetTypeId(), source.LevelId);
                        // Preserve writable custom instance metadata and identity strings.
                        foreach (Parameter parameter in source.Parameters)
                        {
                            if (parameter.IsReadOnly || parameter.StorageType != StorageType.String) continue;
                            if (parameter.Id.GetIdValue() == (long)BuiltInParameter.ALL_MODEL_MARK) continue;
                            var target = ceiling.get_Parameter(parameter.Definition);
                            if (target != null && !target.IsReadOnly) target.Set(parameter.AsString() ?? "");
                        }
                        var offset = ceiling.get_Parameter(BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM);
                        offset.Set(plan.Top / 304.8 - thickness - level.Elevation);
                        doc.Regenerate();
                        var cb = ceiling.get_BoundingBox(null);
                        double area = ceiling.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED).AsDouble() * 304.8 * 304.8;
                        if (Math.Abs(cb.Max.Z * 304.8 - plan.Top) > 0.1 || Math.Abs(area - plan.Polygon.Area) > 100)
                            throw new InvalidOperationException("Created ceiling geometry verification failed.");
                        created.Add(ceiling.Id.GetIdValue());
                    }
                    if (transaction.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException("Ceiling transaction rolled back.");
                }
                catch
                {
                    if (transaction.GetStatus() == TransactionStatus.Started) transaction.RollBack();
                    throw;
                }
            }
            return new { Created = created, Unchanged = unchanged, Regions = rows, Unresolved = unresolved, ExcludedItems = excludedItems, SourceRetained = true };
        }
    }
}
