using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
#if REVIT2024_OR_GREATER
using RetainingId = System.Int64;
#else
using RetainingId = System.Int32;
#endif

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        // Terrain is only read. All native replacements and deletion are enclosed in
        // one transaction group; preview commits for failure processing then rolls back.
        private object RebuildRetainingToTerrain(JObject p, JObject spec)
        {
            var doc = _uiApp.ActiveUIDocument.Document;
            Element Read(string key) => doc.GetElement(new ElementId(spec.Value<RetainingId>(key))) ?? throw new ArgumentException("Missing " + key);
            var terrain = Read("toposolidId");
            if (terrain.Category?.Id != new ElementId(BuiltInCategory.OST_Toposolid)) throw new ArgumentException("A main-document Toposolid is required.");
            var wallSource = Read("wallId");
            var wallType = Read("wallTypeId") as WallType;
            var level = Read("referenceLevelId") as Level;
            var capIds = (spec["capBeamIds"] as JArray)?.Values<RetainingId>().Distinct().ToList();
            if (capIds == null || capIds.Count < 1 || capIds.Count > 100 || capIds.Contains((RetainingId)wallSource.Id.GetIdValue())) throw new ArgumentException("Invalid explicit source IDs.");
            var caps = capIds.Select(id => doc.GetElement(new ElementId(id)) ?? throw new ArgumentException("Missing cap " + id)).ToList();
            var sources = caps.Concat(new[] { wallSource }).ToList();
            var approvedDefinitions = new HashSet<RetainingId>((spec["approvedDefinitionIds"] as JArray)?.Values<RetainingId>() ?? Enumerable.Empty<RetainingId>());
            foreach (var id in approvedDefinitions)
            {
                var definition = doc.GetElement(new ElementId(id));
                if (definition == null || definition.OwnerViewId != ElementId.InvalidElementId ||
                    !(definition.GetType() == typeof(Element) && definition.Category == null ||
                      definition is DatumPlane && !(definition is Level) && !(definition is Grid) && definition.Category?.Name == "參考平面"))
                    throw new ArgumentException("Explicit definition approval is restricted to view-independent opaque records/reference planes: " + id);
            }
            var sourceSnapshots = JArray.FromObject(sources.Select(e => new { Id = e.Id.GetIdValue(), e.UniqueId, e.Name, TypeId = e.GetTypeId().GetIdValue(), Parameters = e.Parameters.Cast<Parameter>().Select(a => new { Name = a.Definition.Name, Group = a.Definition.GetGroupTypeId().TypeId, Storage = a.StorageType.ToString(), Value = a.StorageType == StorageType.String ? a.AsString() : a.StorageType == StorageType.Double ? a.AsDouble().ToString("R", CultureInfo.InvariantCulture) : a.StorageType == StorageType.Integer ? a.AsInteger().ToString() : a.StorageType == StorageType.ElementId ? a.AsElementId().ToString() : null, DisplayValue = a.AsValueString() }).ToList() }));
            if (wallType == null || wallType.Kind != WallKind.Basic || level == null) throw new ArgumentException("Basic wall type and reference level required.");
            if (wallSource.Category?.Id != new ElementId(BuiltInCategory.OST_Walls) || caps.Any(e => e.Category?.Id != new ElementId(BuiltInCategory.OST_StructuralFraming))) throw new ArgumentException("Source categories do not match.");
            if (sources.Any(e => e.Pinned || e.GroupId != ElementId.InvalidElementId || !(e is FamilyInstance fi) || !fi.Symbol.Family.IsInPlace || fi.SuperComponent != null)) throw new ArgumentException("Only explicitly approved, unpinned, ungrouped in-place sources supported.");
            double Dim(string key, double value, double min, double max)
            {
                double v = spec.Value<double?>(key) ?? value;
                if (double.IsNaN(v) || double.IsInfinity(v) || v < min || v > max) throw new ArgumentException("Invalid " + key);
                return v / 304.8;
            }
            double width = Dim("widthMm", 200, 50, 2000), clearance = Dim("topClearanceMm", 300, 0, 5000), capDepth = Dim("capDepthMm", 500, 100, 3000), depth = Dim("totalDepthMm", 4000, 200, 15000);
            if (depth <= capDepth || Math.Abs(wallType.Width - width) > .1 / 304.8) throw new ArgumentException("Wall type thickness must equal requested width, with total depth greater than cap depth.");
            var boxes = sources.ToDictionary(e => e.Id, AdditionSolidBounds);
            if (boxes.Values.Any(b => b == null)) throw new InvalidOperationException("Source solid geometry missing.");
            var wb = boxes[wallSource.Id];
            // Initial implementation deliberately rejects curved/oblique and offset sources.
            // Their plan footprint must never be inferred from a projected bounding box.
            bool alongY = wb.Max.Y - wb.Min.Y > wb.Max.X - wb.Min.X;
            double Across(XYZ v) => alongY ? v.X : v.Y;
            double Station(XYZ v) => alongY ? v.Y : v.X;
            double center = (Across(wb.Min) + Across(wb.Max)) / 2;
            XYZ Point(double s, double z) => alongY ? new XYZ(center, s, z) : new XYZ(s, center, z);
            foreach (var source in sources)
            {
                var b = boxes[source.Id];
                if (Math.Abs(Across(b.Max) - Across(b.Min) - width) > .1 / 304.8 || Math.Abs((Across(b.Min) + Across(b.Max)) / 2 - center) > .1 / 304.8)
                    throw new InvalidOperationException("Source plan width/center differs: " + source.Id);
                // Every top/bottom perimeter vertex must be on one of the two side
                // planes. This rejects oblique or non-rectangular footprints.
                foreach (var s in FramingFloorSolids(source.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })))
                    foreach (Edge edge in s.Edges) foreach (XYZ v in edge.Tessellate())
                        if (Math.Min(Math.Abs(Across(v) - Across(b.Min)), Math.Abs(Across(v) - Across(b.Max))) > .1 / 304.8)
                            throw new InvalidOperationException("Non-rectangular source footprint: " + source.Id);
            }
            double start = boxes.Values.Min(b => Station(b.Min)), end = boxes.Values.Max(b => Station(b.Max));
            bool restoreEnds = spec.Value<bool?>("restoreMissingEndCaps") == true;
            if (restoreEnds)
            {
                if (spec["capStartMm"] != null) start = spec.Value<double>("capStartMm") / 304.8;
                if (spec["capEndMm"] != null) end = spec.Value<double>("capEndMm") / 304.8;
                if (double.IsNaN(start) || double.IsInfinity(start) || double.IsNaN(end) || double.IsInfinity(end) ||
                    start > Station(wb.Min) || end < Station(wb.Max) || Station(wb.Min) - start > width || end - Station(wb.Max) > width)
                    throw new ArgumentException("Restored cap ends must cover the wall and remain within one wall thickness of its ends.");
            }
            string groundStamp = RetainingGeometryStamp(terrain);
            double sampleOffset = spec.Value<double?>("terrainSampleOffsetMm") ?? 0;
            if (double.IsNaN(sampleOffset) || double.IsInfinity(sampleOffset) || Math.Abs(sampleOffset) > width * 304.8 + 10)
                throw new ArgumentException("Ground sample offset must stay within one wall thickness plus 10mm.");
            // At an excavation boundary the wall center is inside the removed soil.
            // An explicit adjacent exterior sampling line reads retained ground;
            // this changes measurement only, never the element's plan coordinates.
            var measuredProfile = RetainingGroundProfile(terrain, alongY, center + sampleOffset / 304.8, start, end);
            var profile = RetainingProfileEnvelope.Simplify(measuredProfile, .5 / 304.8);
            double Height(double s) => RetainingProfileHeight(profile, s);
            double MeasuredHeight(double s) => RetainingProfileHeight(measuredProfile, s);
            var ordered = caps.OrderBy(e => Station(boxes[e.Id].Min)).ToList();
            // Existing cap ends can overlap because their original section ends are
            // slanted. Replacements meet at the midpoint of that narrow overlap.
            var bands = new List<Tuple<Element, double, double>>();
            for (int i = 0; i < ordered.Count; i++)
            {
                var b = boxes[ordered[i].Id];
                double lo = Station(b.Min), hi = Station(b.Max);
                if (restoreEnds && i == 0) lo = start;
                if (restoreEnds && i == ordered.Count - 1) hi = end;
                if (i > 0)
                {
                    double previous = Station(boxes[ordered[i - 1].Id].Max);
                    if (lo - previous > 1 / 304.8 || previous - lo > width) throw new InvalidOperationException("Cap sources have a gap or excessive overlap.");
                    lo = (lo + previous) / 2;
                }
                if (i + 1 < ordered.Count) hi = (hi + Station(boxes[ordered[i + 1].Id].Min)) / 2;
                bands.Add(Tuple.Create(ordered[i], lo, hi));
            }
            if (Station(wb.Min) < bands[0].Item2 - 1 / 304.8 || Station(wb.Max) > bands.Last().Item3 + 1 / 304.8) throw new InvalidOperationException("Caps do not cover wall footprint.");
            var plans = new List<Tuple<Element, double, double>>();
            foreach (var band in bands)
            {
                var stations = profile.Select(v => v.Item1).Where(v => v > band.Item2 + 1e-7 && v < band.Item3 - 1e-7).Concat(new[] { band.Item2, band.Item3 }).OrderBy(v => v).ToList();
                for (int i = 1; i < stations.Count; i++)
                {
                    if (stations[i] - stations[i - 1] < Math.Max(doc.Application.ShortCurveTolerance * 2, 5 / 304.8)) throw new InvalidOperationException("Terrain breakpoint creates an unsupported short cap segment; no sources deleted.");
                    plans.Add(Tuple.Create(band.Item1, stations[i - 1], stations[i]));
                }
            }
            if (plans.Count > 250) throw new InvalidOperationException("Terrain creates more than 250 cap segments.");
            if (spec.Value<bool?>("inspectOnly") == true)
                return new { Success = true, InspectOnly = true, ModelModified = false, TerrainUnchanged = true, TerrainSampleOffsetMm = sampleOffset, PlanCenterMm = center * 304.8, NativeBeamCount = plans.Count, SourceSnapshots = sourceSnapshots, Profile = profile.Select(v => new { StationMm = v.Item1 * 304.8, GroundMm = v.Item2 * 304.8 }), CapRanges = plans.Select(v => new { SourceId = v.Item1.Id.GetIdValue(), StartMm = v.Item2 * 304.8, EndMm = v.Item3 * 304.8 }) };
            var stamp = new StringBuilder(doc.ProjectInformation.UniqueId).Append(groundStamp).Append(spec.ToString(Newtonsoft.Json.Formatting.None));
            foreach (var source in sources) stamp.Append(RetainingGeometryStamp(source)).Append(RetainingMetadataStamp(source));
            stamp.Append(RetainingMetadataStamp(wallType)).Append(level.Elevation.ToString("R", CultureInfo.InvariantCulture));
            var baseSymbol = spec["beamTypeId"] == null ? null : Read("beamTypeId") as FamilySymbol;
            if (baseSymbol == null)
                baseSymbol = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_StructuralFraming).Cast<FamilySymbol>()
                    .Where(s => !s.Family.IsInPlace && s.Family.FamilyPlacementType == FamilyPlacementType.CurveDrivenStructural &&
                        (s.FamilyName.Contains("混凝土") || s.FamilyName.IndexOf("Concrete", StringComparison.OrdinalIgnoreCase) >= 0))
                    .OrderBy(s => s.Id.GetIdValue()).FirstOrDefault(s => { try { return !AdditionDimension(s, true).IsReadOnly && !AdditionDimension(s, false).IsReadOnly; } catch { return false; } });
            string familyPath = spec.Value<string>("beamFamilyPath");
            if (baseSymbol == null && (string.IsNullOrWhiteSpace(familyPath) || !System.IO.File.Exists(familyPath) || !string.Equals(System.IO.Path.GetExtension(familyPath), ".rfa", StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("Supply native rectangular beamTypeId or existing beamFamilyPath.");
            if (baseSymbol != null) stamp.Append(RetainingMetadataStamp(baseSymbol));
            else
            {
                using (var stream = System.IO.File.OpenRead(familyPath)) using (var sha = SHA256.Create()) stamp.Append(BitConverter.ToString(sha.ComputeHash(stream)));
            }
            string token = RetainingHash(stamp.ToString());
            bool apply = p.Value<bool?>("apply") == true && p.Value<bool?>("dryRun") == false;
            if (apply && p.Value<string>("previewToken") != token) throw new InvalidOperationException("Fresh successful preview required.");
            var clipSeed = doc.GetElement(new ElementId(spec.Value<RetainingId>("endClipSeedInstanceId"))) as FamilyInstance;
            if (clipSeed == null || clipSeed.Category?.Id != new ElementId(BuiltInCategory.OST_GenericModel) || clipSeed.Symbol.Family.IsInPlace || !clipSeed.Symbol.Family.IsEditable)
                throw new ArgumentException("An editable, non-in-place generic void seed instance is required; it is cloned, never overwritten.");
            string clipSeedStamp = RetainingGeometryStamp(clipSeed);
            // A new family document is independent of the project. Its new name
            // prevents changing the original excavation family or terrain.
            double axisMargin = capDepth * 2 + width;
            string clipPath = CreateRetainingEndClipFamily(doc, clipSeed.Symbol.Family, axisMargin * 5, width + capDepth, depth + capDepth + axisMargin);
            var rows = new JArray(); var metadataWarnings = new JArray(); var deletionAudit = new JArray(); var geometryAudit = new JArray(); string failure = null;
            string operation = "start replacement transaction";
            var nativeIds = new List<ElementId>(); double maxTopError = 0, maxDepthError = 0;
            bool AuditGeometry()
            {
                geometryAudit.Clear(); maxTopError = 0; maxDepthError = 0; bool valid = true;
                foreach (JObject row in rows)
                {
                    var report = new JObject { ["Id"] = row["NewId"], ["Kind"] = row["Kind"] }; var errors = new JArray();
                    geometryAudit.Add(report); report["Errors"] = errors;
                    try
                    {
                        var e = doc.GetElement(new ElementId(row.Value<RetainingId>("NewId")));
                        var bounds = AdditionSolidBounds(e) ?? throw new InvalidOperationException("Solid missing");
                        report["AcrossMinMm"] = Across(bounds.Min) * 304.8; report["AcrossMaxMm"] = Across(bounds.Max) * 304.8;
                        report["StationMinMm"] = Station(bounds.Min) * 304.8; report["StationMaxMm"] = Station(bounds.Max) * 304.8;
                        if (Math.Abs(Across(bounds.Min) - (center - width / 2)) > .5 / 304.8 || Math.Abs(Across(bounds.Max) - (center + width / 2)) > .5 / 304.8) errors.Add("Native thickness/plan center changed");
                        double lo = row.Value<double>("StartMm") / 304.8;
                        double hi = row.Value<double>("EndMm") / 304.8;
                        if (Math.Abs(Station(bounds.Min) - lo) > 1 / 304.8 || Math.Abs(Station(bounds.Max) - hi) > 1 / 304.8) errors.Add("Native end footprint changed");
                        var samples = measuredProfile.Select(v => v.Item1).Where(s => s > lo + 2 / 304.8 && s < hi - 2 / 304.8).Concat(Enumerable.Range(1, 19).Select(i => lo + (hi - lo) * i / 20));
                        double topError = 0, bottomError = 0;
                        foreach (double station in samples)
                        {
                            XYZ xy = Point(station, 0);
                            double top = FitSurfaceZ(e, xy.X, xy.Y, false), bottom = FitSurfaceZ(e, xy.X, xy.Y, true);
                            topError = Math.Max(topError, Math.Abs(top - (MeasuredHeight(station) - clearance - (e is Wall ? capDepth : 0))) * 304.8);
                            bottomError = Math.Max(bottomError, Math.Abs(bottom - (MeasuredHeight(station) - clearance - (e is Wall ? depth : capDepth))) * 304.8);
                        }
                        report["TopErrorMm"] = topError; report["BottomErrorMm"] = bottomError;
                        maxTopError = Math.Max(maxTopError, topError); maxDepthError = Math.Max(maxDepthError, bottomError);
                        if (topError > 1 || bottomError > 1) errors.Add("Ground clearance/depth residual exceeds1mm");
                    }
                    catch (Exception ex) { errors.Add(ex.Message); }
                    if (errors.Count > 0) valid = false;
                }
                return valid;
            }
            using (var group = new TransactionGroup(doc, "Abby: 擋土壁與壓梁依現有地形改建"))
            {
                group.Start();
                try
                {
                    using (var tx = new Transaction(doc, "Native retaining replacements"))
                    {
                        tx.Start();
                        tx.SetFailureHandlingOptions(tx.GetFailureHandlingOptions().SetFailuresPreprocessor(new RetainingFailures()).SetClearAfterRollback(true));
                        if (baseSymbol == null)
                        {
                            if (!doc.LoadFamily(familyPath, out Family family)) throw new InvalidOperationException("Could not load rectangular beam family; use a compatible RFA or beamTypeId.");
                            baseSymbol = family.GetFamilySymbolIds().Select(id => doc.GetElement(id) as FamilySymbol).OrderBy(s => s.Name).FirstOrDefault();
                        }
                        if (baseSymbol == null || baseSymbol.Family.IsInPlace || baseSymbol.Category?.Id != new ElementId(BuiltInCategory.OST_StructuralFraming)) throw new InvalidOperationException("Native structural framing family required.");
                        AdditionDimension(baseSymbol, true); AdditionDimension(baseSymbol, false);
                        if (!doc.LoadFamily(clipPath, out Family clipFamily) || clipFamily.Id == clipSeed.Symbol.Family.Id || !clipFamily.Name.StartsWith("AbbyRetainingEndClip_", StringComparison.Ordinal))
                            throw new InvalidOperationException("Cannot load an independent end-clip family without overwriting its source.");
                        var clipSymbol = (FamilySymbol)doc.GetElement(clipFamily.GetFamilySymbolIds().First());
                        clipSymbol.Activate(); doc.Regenerate();
                        var types = new Dictionary<string, FamilySymbol>();
                        foreach (var plan in plans)
                        {
                            operation = "create native cap at station " + (plan.Item2 * 304.8).ToString("F3", CultureInfo.InvariantCulture);
                            double a = plan.Item2, b = plan.Item3, za = Height(a) - clearance, zb = Height(b) - clearance;
                            double slope = (zb - za) / (b - a);
                            if (Math.Abs(slope) > 1) throw new InvalidOperationException("Terrain cap slope exceeds 1:1; verify actual surface coverage.");
                            // Beam family h is normal to its axis. Convert a specified
                            // vertical 500mm depth to the normal section dimension.
                            double h = capDepth / Math.Sqrt(1 + slope * slope);
                            string typeName = "Abby_擋土壓梁_" + (width * 304.8).ToString("0.###", CultureInfo.InvariantCulture) + "x" + (h * 304.8).ToString("0.######", CultureInfo.InvariantCulture) + "mm_垂直深" + (capDepth * 304.8).ToString("0.###", CultureInfo.InvariantCulture);
                            if (!types.TryGetValue(typeName, out FamilySymbol symbol))
                            {
                                symbol = baseSymbol.Family.GetFamilySymbolIds().Select(id => (FamilySymbol)doc.GetElement(id)).SingleOrDefault(s => s.Name == typeName);
                                if (symbol == null)
                                {
                                    symbol = (FamilySymbol)baseSymbol.Duplicate(typeName);
                                    var wp = AdditionDimension(symbol, true); var hp = AdditionDimension(symbol, false);
                                    if (wp.IsReadOnly || hp.IsReadOnly) throw new InvalidOperationException("Rectangular beam dimensions are read-only.");
                                    wp.Set(width); hp.Set(h);
                                }
                                if (Math.Abs(AdditionDimension(symbol, true).AsDouble() - width) > .01 / 304.8 || Math.Abs(AdditionDimension(symbol, false).AsDouble() - h) > .01 / 304.8) throw new InvalidOperationException("Existing target type has incorrect dimensions.");
                                if (!symbol.IsActive) symbol.Activate();
                                types[typeName] = symbol;
                            }
                            // Extend only the new reference axis, then clip the physical
                            // solid back to exact original plan stations with vertical ends.
                            var beam = doc.Create.NewFamilyInstance(Line.CreateBound(Point(a - axisMargin, level.Elevation), Point(b + axisMargin, level.Elevation)), symbol, level, StructuralType.Beam);
                            StructuralFramingUtils.DisallowJoinAtEnd(beam, 0); StructuralFramingUtils.DisallowJoinAtEnd(beam, 1);
                            AdditionSet(beam, BuiltInParameter.Y_JUSTIFICATION, (int)YJustification.Center, true);
                            AdditionSet(beam, BuiltInParameter.Y_OFFSET_VALUE, 0);
                            AdditionSet(beam, BuiltInParameter.Z_JUSTIFICATION, (int)ZJustification.Top, true);
                            AdditionSet(beam, BuiltInParameter.Z_OFFSET_VALUE, 0);
                            AdditionSet(beam, BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION, za - slope * axisMargin - level.Elevation);
                            AdditionSet(beam, BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION, zb + slope * axisMargin - level.Elevation);
                            foreach (var key in new[] { BuiltInParameter.START_EXTENSION, BuiltInParameter.END_EXTENSION })
                            {
                                var extension = beam.get_Parameter(key);
                                if (extension != null && !extension.IsReadOnly) extension.Set(0.0);
                            }
                            RetainingCopyMetadata(plan.Item1, beam, metadataWarnings);
                            doc.Regenerate();
                            if (!InstanceVoidCutUtils.CanBeCutWithVoid(beam)) throw new InvalidOperationException("The native cap family does not support unattached void cuts.");
                            var clipIds = new JArray();
                            foreach (int endIndex in new[] { 0, 1 })
                            {
                                XYZ origin = Point(endIndex == 0 ? a : b, endIndex == 0 ? za : zb);
                                var cutter = doc.Create.NewFamilyInstance(origin, clipSymbol, StructuralType.NonStructural);
                                double angle = (alongY ? Math.PI / 2 : 0) + (endIndex == 1 ? Math.PI : 0);
                                if (Math.Abs(angle) > 1e-10) ElementTransformUtils.RotateElement(doc, cutter.Id, Line.CreateBound(origin, origin + XYZ.BasisZ), angle);
                                var phase = cutter.get_Parameter(BuiltInParameter.PHASE_CREATED);
                                if (phase != null && !phase.IsReadOnly) phase.Set(beam.get_Parameter(BuiltInParameter.PHASE_CREATED).AsElementId());
                                cutter.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("AbbyRetainingEndClip:" + beam.UniqueId);
                                doc.Regenerate(); InstanceVoidCutUtils.AddInstanceVoidCut(doc, beam, cutter);
                                clipIds.Add(cutter.Id.GetIdValue());
                            }
                            doc.Regenerate();
                            nativeIds.Add(beam.Id);
                            rows.Add(new JObject { ["SourceId"] = plan.Item1.Id.GetIdValue(), ["NewId"] = beam.Id.GetIdValue(), ["Kind"] = "Beam", ["StartMm"] = a * 304.8, ["EndMm"] = b * 304.8, ["StartTopMm"] = za * 304.8, ["EndTopMm"] = zb * 304.8, ["NormalDepthMm"] = h * 304.8, ["VerticalDepthMm"] = capDepth * 304.8, ["EndClipIds"] = clipIds });
                        }
                        operation = "create native retaining wall profile";
                        double wallStart = Station(wb.Min), wallEnd = Station(wb.Max);
                        var wallStations = profile.Select(v => v.Item1).Where(s => s > wallStart + 1e-7 && s < wallEnd - 1e-7).Concat(new[] { wallStart, wallEnd }).OrderBy(s => s).ToList();
                        for (int i = 1; i < wallStations.Count; i++)
                        {
                            double a = wallStations[i - 1], b = wallStations[i];
                            var vertices = new[] { Point(a, Height(a) - clearance - capDepth), Point(b, Height(b) - clearance - capDepth), Point(b, Height(b) - clearance - depth), Point(a, Height(a) - clearance - depth) };
                            var curves = Enumerable.Range(0, 4).Select(j => (Curve)Line.CreateBound(vertices[j], vertices[(j + 1) % 4])).ToList();
                            var wall = Wall.Create(doc, curves, wallType.Id, level.Id, true, alongY ? XYZ.BasisX : XYZ.BasisY);
                            WallUtils.DisallowWallJoinAtEnd(wall, 0); WallUtils.DisallowWallJoinAtEnd(wall, 1);
                            RetainingCopyMetadata(wallSource, wall, metadataWarnings);
                            nativeIds.Add(wall.Id);
                            rows.Add(new JObject { ["SourceId"] = wallSource.Id.GetIdValue(), ["NewId"] = wall.Id.GetIdValue(), ["Kind"] = "Wall", ["StartMm"] = a * 304.8, ["EndMm"] = b * 304.8, ["DepthMm"] = (depth - capDepth) * 304.8 });
                        }
                        doc.Regenerate();
                        // Native sloping beam end planes can overhang the reference
                        // axis. Calibrate only end extensions; never move the axis XY.
                        foreach (JObject beamRow in rows.Where(r => r.Value<string>("Kind") == "Beam"))
                        {
                            var nativeBeam = (FamilyInstance)doc.GetElement(new ElementId(beamRow.Value<RetainingId>("NewId")));
                            double a = beamRow.Value<double>("StartMm") / 304.8, b = beamRow.Value<double>("EndMm") / 304.8;
                            double slope = (Height(b) - Height(a)) / (b - a), factor = Math.Sqrt(1 + slope * slope);
                            for (int attempt = 0; attempt < 3; attempt++)
                            {
                                var bounds = AdditionSolidBounds(nativeBeam) ?? throw new InvalidOperationException("Native cap solid missing.");
                                double da = (Station(bounds.Min) - a) * factor, db = (b - Station(bounds.Max)) * factor;
                                if (Math.Abs(da) < .05 / 304.8 && Math.Abs(db) < .05 / 304.8) break;
                                var ep0 = nativeBeam.get_Parameter(BuiltInParameter.START_EXTENSION); var ep1 = nativeBeam.get_Parameter(BuiltInParameter.END_EXTENSION);
                                if (ep0 == null || ep0.IsReadOnly || ep1 == null || ep1.IsReadOnly) throw new InvalidOperationException("Native cap end extensions cannot preserve the original footprint.");
                                ep0.Set(ep0.AsDouble() + da); ep1.Set(ep1.AsDouble() + db); doc.Regenerate();
                            }
                        }
                        // Delete only after valid native geometry exists. Additional
                        // dependent deletion (tags, groups, dimensions, etc.) aborts all.
                        var permitted = new HashSet<ElementId>(sources.Select(e => e.Id));
                        // In-place definitions can be removed together with their sole
                        // instance. Admit only exclusively owned source definitions.
                        foreach (FamilyInstance source in sources)
                        {
                            Family family = source.Symbol.Family;
                            var owners = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Where(fi => fi.Symbol.Family.Id == family.Id).Select(fi => fi.Id).ToList();
                            if (owners.All(id => permitted.Contains(id)))
                            {
                                permitted.Add(family.Id);
                                foreach (var symbolId in family.GetFamilySymbolIds()) permitted.Add(symbolId);
                            }
                        }
                        // An in-place instance can also own its form/sketch records.
                        // Admit those owned definitions, but never tags or dimensions.
                        var owned = new Queue<ElementId>(permitted);
                        var visited = new HashSet<ElementId>();
                        while (owned.Count > 0)
                        {
                            var owner = doc.GetElement(owned.Dequeue());
                            if (owner == null || !visited.Add(owner.Id)) continue;
                            foreach (var dependentId in owner.GetDependentElements(null))
                            {
                                var dependent = doc.GetElement(dependentId);
                                if (dependent is GenericForm || dependent is Sketch || dependent is SketchPlane || (owner is Sketch && dependent is CurveElement))
                                { permitted.Add(dependentId); owned.Enqueue(dependentId); }
                            }
                        }
                        operation = "delete explicitly approved source instances";
                        // Snapshot before Delete invalidates the API objects. Revit's
                        // in-place records are not all exposed by GetDependentElements.
                        bool geometryValid = AuditGeometry();
                        var sourceIds = sources.Select(e => e.Id).ToList();
                        List<ElementId> deletionClosure;
                        using (var probe = new SubTransaction(doc))
                        {
                            probe.Start();
                            deletionClosure = doc.Delete(sourceIds).ToList();
                            if (probe.RollBack() != TransactionStatus.RolledBack) throw new InvalidOperationException("Source deletion probe did not roll back.");
                        }
                        // Read the explicit closure after rollback: some in-place
                        // sketch records are not yielded by a project-wide collector.
                        var inventory = deletionClosure.Select(id => doc.GetElement(id)).Where(e => e != null)
                            .ToDictionary(e => e.Id, e => new { Class = e.GetType().Name, Category = e.Category?.Name, Name = e.Name, InternalGeometry = RetainingInternalDefinition(e) });
                        var deleted = doc.Delete(sourceIds);
                        var unexpected = new List<ElementId>();
                        foreach (var id in deleted)
                        {
                            bool known = inventory.TryGetValue(id, out var data);
                            bool allowed = permitted.Contains(id) || (known && data.InternalGeometry) || approvedDefinitions.Contains((RetainingId)id.GetIdValue());
                            deletionAudit.Add(new JObject { ["Id"] = id.GetIdValue(), ["Class"] = data?.Class, ["Category"] = data?.Category, ["Name"] = data?.Name, ["Allowed"] = allowed });
                            if (!allowed) unexpected.Add(id);
                        }
                        if (unexpected.Count > 0) throw new InvalidOperationException("Replacement would also delete external/unrecognized dependencies; see DeletionAudit. IDs: " + string.Join(",", unexpected));
                        if (!geometryValid) throw new InvalidOperationException("Native geometry verification failed; see GeometryAudit for every replacement.");
                        doc.Regenerate();
                        if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Native replacement transaction rejected; rolled back.");
                    }
                    operation = "validate committed native geometry";
                    if (!AuditGeometry()) throw new InvalidOperationException("Committed geometry verification failed; see GeometryAudit.");
                    if (RetainingGeometryStamp(terrain) != groundStamp) throw new InvalidOperationException("Terrain geometry changed; all replacements rolled back.");
                    if (RetainingGeometryStamp(doc.GetElement(clipSeed.Id)) != clipSeedStamp) throw new InvalidOperationException("The original void seed changed; replacements rolled back.");
                    if (apply)
                    {
                        if (group.Assimilate() != TransactionStatus.Committed) throw new InvalidOperationException("Batch assimilation failed.");
                    }
                    else group.RollBack();
                }
                catch (Exception ex) { if (group.GetStatus() == TransactionStatus.Started) group.RollBack(); failure = operation + ": " + ex.Message; }
            }
            // This GUID-named RFA was created by this invocation only; the loaded
            // family is embedded in the project and does not need its temp source.
            try { System.IO.File.Delete(clipPath); }
            catch (System.IO.IOException ex) { metadataWarnings.Add(new JObject { ["Parameter"] = "TemporaryRfaCleanup", ["Reason"] = ex.Message }); }
            catch (UnauthorizedAccessException ex) { metadataWarnings.Add(new JObject { ["Parameter"] = "TemporaryRfaCleanup", ["Reason"] = ex.Message }); }
            if (RetainingGeometryStamp(terrain) != groundStamp) throw new InvalidOperationException("Post-operation terrain fingerprint mismatch.");
            return new { Success = failure == null, Error = failure, DryRun = !apply, Committed = apply && failure == null, PreviewToken = failure == null ? token : null, Replaced = apply && failure == null ? sources.Count : 0, PlannedSourceCount = sources.Count, NativeBeams = plans.Count, NativeWalls = rows.Count(r => r.Value<string>("Kind") == "Wall"), MaxTopErrorMm = maxTopError, MaxBottomErrorMm = maxDepthError, TerrainUnchanged = true, WidthMm = width * 304.8, TotalDepthMm = depth * 304.8, TopClearanceMm = clearance * 304.8, ProfileToleranceMm = .5, TerrainSampleOffsetMm = sampleOffset, AxisMarginMm = axisMargin * 304.8, Profile = measuredProfile.Select(v => new { StationMm = v.Item1 * 304.8, GroundMm = v.Item2 * 304.8 }), Items = rows, MetadataWarnings = metadataWarnings, SourceSnapshots = sourceSnapshots, DeletionAudit = deletionAudit, GeometryAudit = geometryAudit, Note = "Only Committed=true IDs exist after apply. Preview/failed IDs are rolled back. Native beam axes extend beyond physical ends; dedicated non-solid generic void instances clip actual solids to original stations. Other elements and terrain have no cut relation to these voids. Wall segments follow grade breaks. No save/sync performed." };
        }

        private string CreateRetainingEndClipFamily(Document project, Family seed, double length, double halfWidth, double halfHeight)
        {
            if (project.IsModifiable) throw new InvalidOperationException("Create the independent void family before starting project modifications.");
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AbbyRetainingEndClip_" + Guid.NewGuid().ToString("N") + ".rfa");
            Document clone = null;
            try
            {
                clone = project.EditFamily(seed);
                using (var tx = new Transaction(clone, "Create independent vertical beam-end void"))
                {
                    tx.Start();
                    var oldForms = new FilteredElementCollector(clone).OfClass(typeof(GenericForm)).Select(e => e.Id).ToList();
                    if (oldForms.Count > 0) clone.Delete(oldForms);
                    clone.OwnerFamily.FamilyCategory = Category.GetCategory(clone, BuiltInCategory.OST_GenericModel);
                    clone.OwnerFamily.get_Parameter(BuiltInParameter.FAMILY_ALLOW_CUT_WITH_VOIDS).Set(1);
                    if (clone.FamilyManager.CurrentType == null) clone.FamilyManager.NewType("VerticalEndClip");
                    else clone.FamilyManager.RenameCurrentType("VerticalEndClip");
                    var corners = new[] { new XYZ(-length, -halfWidth, -halfHeight), new XYZ(0, -halfWidth, -halfHeight), new XYZ(0, halfWidth, -halfHeight), new XYZ(-length, halfWidth, -halfHeight) };
                    var loop = new CurveArray();
                    for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(corners[i], corners[(i + 1) % 4]));
                    var loops = new CurveArrArray(); loops.Append(loop);
                    var sketch = SketchPlane.Create(clone, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, -halfHeight)));
                    clone.FamilyCreate.NewExtrusion(false, loops, sketch, halfHeight * 2);
                    if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("End-clip void family creation failed.");
                }
                clone.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = false });
                return path;
            }
            finally { if (clone != null) clone.Close(false); }
        }

        private static bool RetainingInternalDefinition(Element e)
        {
            // Actual Delete closure establishes ownership. Admit only geometry-only
            // records; never dimensions/tags, view-owned curves, other instances,
            // materials, project/shared parameters or arbitrary category-null objects.
            if (e is GenericForm || e is Sketch || e is SketchPlane || e is GeomCombination) return true;
            if (e is CurveElement && e.OwnerViewId == ElementId.InvalidElementId && e.Category?.Name == "<草圖>") return true;
            return false;
        }

        private static string RetainingHash(string value)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "");
        }
        private static string RetainingGeometryStamp(Element e)
        {
            var values = new List<string> { e.UniqueId, e.GetTypeId().ToString() };
            foreach (var s in FramingFloorSolids(e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })))
            {
                values.Add(s.Volume.ToString("R", CultureInfo.InvariantCulture));
                foreach (Face face in s.Faces) foreach (XYZ v in face.Triangulate().Vertices)
                    values.Add(v.X.ToString("R", CultureInfo.InvariantCulture) + "," + v.Y.ToString("R", CultureInfo.InvariantCulture) + "," + v.Z.ToString("R", CultureInfo.InvariantCulture));
            }
            return RetainingHash(string.Join("|", values));
        }
        private static string RetainingMetadataStamp(Element e)
        {
            return string.Join("|", e.Parameters.Cast<Parameter>().OrderBy(p => p.Id.GetIdValue()).Select(p => p.Id + ":" + p.AsValueString() + ":" + (p.StorageType == StorageType.String ? p.AsString() : p.StorageType == StorageType.Double ? p.AsDouble().ToString("R", CultureInfo.InvariantCulture) : p.StorageType == StorageType.Integer ? p.AsInteger().ToString() : p.StorageType == StorageType.ElementId ? p.AsElementId().ToString() : "")));
        }
        private static void RetainingCopyMetadata(Element source, Element target, JArray warnings)
        {
            // Only non-geometric user data is transferable across in-place/native
            // classes. Match shared GUID first, otherwise exact name/group/storage.
            foreach (Parameter a in source.Parameters)
            {
                string name = a.Definition.Name;
                if (!a.HasValue || string.Equals(name, "IfcGUID", StringComparison.OrdinalIgnoreCase)) continue;
                bool phase = a.Id == new ElementId(BuiltInParameter.PHASE_CREATED) || a.Id == new ElementId(BuiltInParameter.PHASE_DEMOLISHED);
                if (!phase && a.StorageType != StorageType.String) continue;
                if (!phase && a.StorageType == StorageType.String && string.IsNullOrEmpty(a.AsString())) continue;
                var matches = a.IsShared ? new[] { target.get_Parameter(a.GUID) }.Where(v => v != null).ToList() : target.GetParameters(name).Where(v => v.Definition.GetGroupTypeId().Equals(a.Definition.GetGroupTypeId()) && v.StorageType == a.StorageType).ToList();
                if (matches.Count != 1 || matches[0].IsReadOnly)
                {
                    warnings.Add(new JObject { ["SourceId"] = source.Id.GetIdValue(), ["TargetId"] = target.Id.GetIdValue(), ["Parameter"] = name, ["Reason"] = "Not transferable to native element", ["OriginalValue"] = a.AsValueString() ?? a.AsString() });
                    continue;
                }
                var b = matches[0];
                if (a.StorageType == StorageType.String) { b.Set(a.AsString()); if (b.AsString() != a.AsString()) throw new InvalidOperationException("Metadata copy failed: " + name); }
                else if (phase) b.Set(a.AsElementId());
            }
            var room = source.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING);
            var dest = target.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING);
            if (room != null && dest != null && !dest.IsReadOnly) dest.Set(room.AsInteger());
        }

        private static double RetainingProfileHeight(List<Tuple<double, double>> profile, double s)
        {
            for (int i = 1; i < profile.Count; i++) if (s <= profile[i].Item1 + 1e-7)
                return profile[i - 1].Item2 + (profile[i].Item2 - profile[i - 1].Item2) * (s - profile[i - 1].Item1) / (profile[i].Item1 - profile[i - 1].Item1);
            throw new InvalidOperationException("Profile coverage missing.");
        }
        private static List<Tuple<double, double>> RetainingGroundProfile(Element terrain, bool alongY, double center, double start, double end)
        {
            var intervals = new List<Tuple<double, double, double, double>>();
            double Across(XYZ v) => alongY ? v.X : v.Y;
            double Station(XYZ v) => alongY ? v.Y : v.X;
            foreach (Face face in TerrainPlacementFaces(terrain.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })))
            {
                var uv = face.GetBoundingBox();
                if (face.ComputeNormal(new UV((uv.Min.U + uv.Max.U) / 2, (uv.Min.V + uv.Max.V) / 2)).Z < 1e-6) continue;
                var mesh = face.Triangulate();
                for (int n = 0; n < mesh.NumTriangles; n++)
                {
                    var triangle = mesh.get_Triangle(n); var hits = new List<XYZ>();
                    for (int j = 0; j < 3; j++)
                    {
                        var a = triangle.get_Vertex(j); var b = triangle.get_Vertex((j + 1) % 3);
                        double da = Across(a) - center, db = Across(b) - center;
                        if (Math.Abs(da) < 1e-8) hits.Add(a);
                        if (da * db < 0) hits.Add(a + (b - a) * (da / (da - db)));
                    }
                    if (hits.Count < 2) continue;
                    var lo = hits.OrderBy(Station).First(); var hi = hits.OrderBy(Station).Last();
                    double x0 = Station(lo), x1 = Station(hi);
                    if (x1 - x0 < 1e-8 || x1 < start || x0 > end) continue;
                    intervals.Add(Tuple.Create(x0, x1, lo.Z, hi.Z));
                }
            }
            return RetainingProfileEnvelope.Solve(intervals, start, end);
        }
        private class RetainingFailures : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
            {
                // Preserve repeated user Marks; only that known warning is dismissed.
                foreach (var m in a.GetFailureMessages())
                {
                    if (m.GetSeverity() == FailureSeverity.Warning && m.GetFailureDefinitionId() == BuiltInFailures.GeneralFailures.DuplicateValue) a.DeleteWarning(m);
                    else return FailureProcessingResult.ProceedWithRollBack;
                }
                return FailureProcessingResult.Continue;
            }
        }
    }
}
