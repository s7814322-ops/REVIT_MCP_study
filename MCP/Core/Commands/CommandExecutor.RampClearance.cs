using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.DB.ExtensibleStorage;
using Newtonsoft.Json.Linq;
using RevitMCP.Core.Review;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        private static List<RampTriangle> RampSurfaces(Element element, bool upward)
        {
            var result = new List<RampTriangle>();
            foreach (var solid in ReviewUtil.GetSolids(element, Transform.Identity))
            foreach (Face face in solid.Faces)
            {
                var plane = face as PlanarFace;
                if (plane != null && (upward ? plane.FaceNormal.Z : -plane.FaceNormal.Z) <= 1e-9)
                    continue;
                using (var mesh = face.Triangulate(1.0))
                {
                    for (int i = 0; i < mesh.NumTriangles; i++)
                    {
                        var tri = mesh.get_Triangle(i);
                        var a = tri.get_Vertex(0);
                        var b = tri.get_Vertex(1);
                        var c = tri.get_Vertex(2);
                        if (plane == null)
                        {
                            // Revit winds face mesh triangles with the outward normal.
                            var n = (b-a).CrossProduct(c-a).Normalize();
                            if ((upward ? n.Z : -n.Z) <= 1e-9) continue;
                        }
                        result.Add(new RampTriangle((a.X,a.Y,a.Z), (b.X,b.Y,b.Z), (c.X,c.Y,c.Z)));
                    }
                }
            }
            if (result.Count == 0) throw new InvalidOperationException(upward ? "無法取得車道板頂面" : "無法取得梁底面");
            return result;
        }

        private static readonly Guid RampNoteSchemaId = new Guid("4b4c38a5-cf3a-4dbb-a7f2-265dc9185827");

        // Keep cleanup independent of the displayed text. Copies have a new UniqueId.
        private static IEnumerable<ElementId> RampNoteIds(Document doc)
        {
            var schema = Schema.Lookup(RampNoteSchemaId);
            if (schema == null) yield break;
            foreach (TextNote note in new FilteredElementCollector(doc).OfClass(typeof(TextNote))
                .WherePasses(new ExtensibleStorageFilter(RampNoteSchemaId)))
            {
                var data = note.GetEntity(schema);
                if (data.IsValid() && data.Get<string>("NoteId") == note.UniqueId)
                    yield return note.Id;
            }
        }

        private static long[] PlaceRampNote(Document doc, View view, XYZ point, double gapMm)
        {
            if (view == null || view.IsTemplate || (view is View3D v && v.IsPerspective) ||
                !(view is View3D || view is ViewSection))
                throw new InvalidOperationException("請使用可見垂直高差的正投影 3D、剖面或立面視圖。");

            // Project both endpoints onto one view plane through the measured floor point.
            double paper = view.Scale / 304.8;
            var vertical = XYZ.BasisZ * (gapMm / 304.8);
            var span = vertical - view.ViewDirection * vertical.DotProduct(view.ViewDirection);
            var middle = point + span * 0.5;
            var type = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
            double height = doc.GetElement(type).get_Parameter(BuiltInParameter.TEXT_SIZE).AsDouble() * view.Scale;
            double halfSpace = Math.Max(2.5 * paper, height * 1.3);
            if (span.GetLength() < 2 * (halfSpace + 2.5 * paper))
                throw new InvalidOperationException("投影間距不足，請改用側視角或放大視圖比例。");
            var axis = span.Normalize();
            using (var tx = new Transaction(doc, "車道板最小淨高雙箭頭標註"))
            {
                tx.Start();
                var note = TextNote.Create(doc, view.Id, middle,
                    FormattableString.Invariant($"淨高 {gapMm / 10:F2} cm"),
                    new TextNoteOptions(type) { HorizontalAlignment = HorizontalTextAlignment.Center,
                        VerticalAlignment = VerticalTextAlignment.Middle });
                doc.Regenerate();
                // Reserve enough room for the horizontal label even in a rolled view.
                halfSpace += Math.Abs(axis.DotProduct(view.RightDirection)) * note.Width * view.Scale / 2;
                if (span.GetLength() < 2 * (halfSpace + 2.5 * paper))
                    throw new InvalidOperationException("文字與箭頭空間不足，請改用直立視角。");

                TextNote Arrow(XYZ start, XYZ end)
                {
                    // A zero-width character supplies a view-only leader without a second label.
                    var tail = TextNote.Create(doc, view.Id, start, "\u200B", type);
                    var leader = tail.AddLeader(TextNoteLeaderTypes.TNLT_STRAIGHT_L);
                    leader.End = end;
                    doc.Regenerate();
                    tail.Coord = tail.Coord + (start - leader.Anchor);
                    leader.End = end;
                    return tail;
                }
                var upper = Arrow(middle + axis * halfSpace, point + span);
                var lower = Arrow(middle - axis * halfSpace, point);
                var notes = new[] { note, upper, lower };
                var schema = Schema.Lookup(RampNoteSchemaId);
                if (schema == null)
                {
                    var builder = new SchemaBuilder(RampNoteSchemaId);
                    builder.SetSchemaName("RevitMCPRampClearHeightNote");
                    builder.AddSimpleField("NoteId", typeof(string));
                    schema = builder.Finish();
                }
                foreach (var part in notes)
                {
                    var data = new Entity(schema);
                    data.Set<string>("NoteId", part.UniqueId);
                    part.SetEntity(data);
                }
                if (tx.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("雙箭頭標註未成功提交。");
                return notes.Select(part => (long)part.Id.GetIdValue()).ToArray();
            }
        }

        private object CheckRampClearHeight(JObject parameters)
        {
            var ui = _uiApp.ActiveUIDocument ?? throw new InvalidOperationException("請開啟專案");
            var doc = ui.Document;
            var selected = ui.Selection.GetElementIds().Select(id => doc.GetElement(id)).ToList();
            var beam = selected.OfType<FamilyInstance>().FirstOrDefault(e =>
                e.StructuralType == StructuralType.Beam);
            var floor = selected.OfType<Floor>().FirstOrDefault();
            if (selected.Count != 2 || beam == null || floor == null)
                throw new ArgumentException("請只選取主模型的一支結構梁與一片車道樓板。");

            double? required = parameters["requiredClearHeightMm"]?.Value<double>();
            if (required < 0) throw new ArgumentException("要求淨高不得小於零");
            var hit = RampTriangle.Minimum(RampSurfaces(beam, false), RampSurfaces(floor, true))
                ?? throw new InvalidOperationException("梁底和車道板頂的水平投影沒有重疊，無法量測垂直淨高。");
            double gap = (hit.beam-hit.floor)*304.8;
            long beamId = beam.Id.GetIdValue(), floorId = floor.Id.GetIdValue();
            long[] noteIds = Array.Empty<long>();
            string warning = null;
            if (parameters["createMarker"]?.Value<bool>() ?? true)
            {
                try
                {
                    noteIds = PlaceRampNote(doc, ui.ActiveView, new XYZ(hit.x, hit.y, hit.floor), gap);
                }
                catch (Exception ex)
                {
                    warning = "已量測，未能建立雙箭頭標註：" + ex.Message;
                }
            }
            return new
            {
                beamId, floorId, minimumClearHeightMm = Math.Round(gap, 3),
                requiredClearHeightMm = required,
                meetsRequirement = required.HasValue ? (bool?)(gap >= required.Value-1e-6) : null,
                xMm = hit.x*304.8, yMm = hit.y*304.8,
                floorTopZMm = hit.floor*304.8, beamBottomZMm = hit.beam*304.8,
                markersPlaced = noteIds.Length == 3 ? 1 : 0,
                textNoteId = noteIds.Length > 0 ? (long?)noteIds[0] : null,
                annotationIds = noteIds, annotationWarning = warning,
                method = "Revit 內部座標，梁底與板頂三角網格投影交集的最小垂直高差。曲面為近似值，負值表示板頂高於梁底。"
            };
        }
    }
}
