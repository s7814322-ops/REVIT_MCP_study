using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        // Deliberately scoped to the inspected three-panel source. Runs only on the
        // isolated family copy owned by ExportConstrainedFamily's repair pipeline.
        private static object RepairParametricLouverWindow(Document d)
        {
#if !REVIT2025_OR_GREATER
            throw new InvalidOperationException("Configurable louver panels require Revit 2025 or newer (single-member family arrays).");
#else
            if (!d.IsFamilyDocument) throw new ArgumentException("Family document required.");
            var fm = d.FamilyManager;
            // The opening must remain wholly inside the family editor's sample host,
            // including when the saved family is flexed to larger widths.
            var host = new FilteredElementCollector(d).OfClass(typeof(Wall)).Cast<Wall>().Single();
            var location = host.Location as LocationCurve;
            var axis = location?.Curve as Line;
            if (axis == null || Math.Abs(axis.Direction.X) < 0.9999)
                throw new InvalidOperationException("Expected a straight horizontal sample host wall.");
            double targetLength = 12000 / 304.8;
            if (axis.Length < targetLength)
            {
                var center = axis.Evaluate(0.5, true);
                var span = axis.Direction * (targetLength / 2);
                bool pinned = host.Pinned;
                if (pinned) host.Pinned = false;
                location.Curve = Line.CreateBound(center - span, center + span);
                if (pinned) host.Pinned = true;
                d.Regenerate();
            }
            if (fm.get_Parameter("分格數") != null || fm.get_Parameter("中間窗格數") != null)
                throw new ArgumentException("Source already contains configurable panel parameters.");
            var panels = new FilteredElementCollector(d).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                .OrderBy(f => f.GetTransform().Origin.X).ToList();
            if (panels.Count != 3 || panels.Any(f => f.Symbol.Family.Name != "格柵窗_2025版") ||
                new FilteredElementCollector(d).OfClass(typeof(LinearArray)).Any())
                throw new ArgumentException("Expected exactly three original louver panels and no parent array.");
            foreach (string name in new[] { "寬度", "高度", "寬1", "寬2", "窗框寬", "窗框厚", "格柵數", "預設窗台高度", "窗框進出" })
                if (fm.get_Parameter(name) == null) throw new ArgumentException("Missing source parameter: " + name);
            var planes = new FilteredElementCollector(d).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().ToList();
            var left = planes.Single(p => p.Name == "左");
            var sill = planes.Single(p => p.Name == "門檻");
            var middle = panels[1];
            var bottomDimension = new FilteredElementCollector(d).OfClass(typeof(Dimension)).Cast<Dimension>()
                .Single(dim => dim.References.Cast<Reference>().Any(r => r.ElementId == middle.Id) &&
                    dim.References.Cast<Reference>().Any(r => r.ElementId == sill.Id));
            string bottomReference = Stable(d, bottomDimension.References.Cast<Reference>().Single(r => r.ElementId == middle.Id));
            string middleUniqueId = middle.UniqueId;
            // Remove only dimensions actually referencing the middle instance;
            // outer frame, opening, MO and the two side-panel constraints remain.
            var remove = new FilteredElementCollector(d).OfClass(typeof(Dimension)).Cast<Dimension>()
                .Where(dim => dim.References.Cast<Reference>().Any(r => r.ElementId == middle.Id)).Select(x => x.Id).ToList();
            if (remove.Count != 5) throw new ArgumentException("Unexpected middle-panel constraints: " + remove.Count);
            foreach (var id in remove) d.Delete(id);
            var count = fm.AddParameter("分格數", GroupTypeId.Geometry, SpecTypeId.Int.Integer, false);
            fm.Set(count, 5);
            var middleCount = fm.AddParameter("中間窗格數", GroupTypeId.Geometry, SpecTypeId.Int.Integer, false);
            fm.SetFormula(middleCount, "分格數 - 2");
            var middleWidth = fm.AddParameter("中間格寬", GroupTypeId.Geometry, SpecTypeId.Length, false);
            fm.Set(middleWidth, 1200 / 304.8);
            fm.Set(fm.get_Parameter("寬度"), 5245 / 304.8);
            fm.SetFormula(fm.get_Parameter("寬1"), "(寬度 - 中間窗格數 * 中間格寬) / 2");
            fm.SetFormula(fm.get_Parameter("寬2"), "寬1");
            fm.AssociateElementParameterToFamilyParameter(middle.LookupParameter("寬"), middleWidth);
            fm.AssociateElementParameterToFamilyParameter(middle.LookupParameter("高"), fm.get_Parameter("高度"));
            fm.AssociateElementParameterToFamilyParameter(middle.Symbol.LookupParameter("框寬"), fm.get_Parameter("窗框寬"));
            fm.AssociateElementParameterToFamilyParameter(middle.Symbol.LookupParameter("框厚"), fm.get_Parameter("窗框厚"));
            d.Regenerate();
            var geometry = new SharedGateGeometry(d, "分格_");
            var firstOffset = geometry.Input("中間首格中心距左", 0, "寬2 + 中間格寬 / 2");
            var centerHeight = geometry.Input("窗格中心高度", 0, "高度 / 2");
            var x1 = geometry.Offset(0, left, geometry.Value("中間首格中心距左"), firstOffset);
            x1.Name = "分格_中間首格中心";
            var x2 = geometry.Offset(0, x1, geometry.Value("中間格寬"), middleWidth);
            x2.Name = "分格_中間次格中心";
            var z = geometry.Offset(2, sill, geometry.Value("窗格中心高度"), centerHeight);
            z.Name = "分格_窗格中心高度";
            var frontBackDim = new FilteredElementCollector(d).OfClass(typeof(Dimension)).Cast<Dimension>()
                .Single(dim => { try { return dim.FamilyLabel?.Definition.Name == "窗框進出"; } catch { return false; } });
            var y = frontBackDim.References.Cast<Reference>().Select(r => d.GetElement(r.ElementId)).OfType<ReferencePlane>()
                .Single(p => p.Name != "中心 (前/後)");
            var target = new XYZ(geometry.Pos(x1), geometry.Pos(y), geometry.Pos(z)) / 304.8;
            ElementTransformUtils.MoveElement(d, middle.Id, target - middle.GetTransform().Origin);
            d.Regenerate();
            var array = LinearArray.Create(d, geometry.Front, middle.Id, 3,
                XYZ.BasisX * geometry.Value("中間格寬") / 304.8, ArrayAnchorMember.Second);
            array.Label = middleCount;
            d.Regenerate();
            var arrayPanels = new FilteredElementCollector(d).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                .Where(f => f.Id != panels[0].Id && f.Id != panels[2].Id).OrderBy(f => f.GetTransform().Origin.X).ToList();
            if (arrayPanels.Count != 3) throw new InvalidOperationException("Expected three middle array instances.");
            Reference Center(FamilyInstance f, FamilyInstanceReferenceType kind)
            {
                var refs = f.GetReferences(kind);
                if (refs.Count != 1) throw new InvalidOperationException("Missing unique panel center reference: " + kind);
                return refs[0];
            }
            d.FamilyCreate.NewAlignment(geometry.Front, x1.GetReference(), Center(arrayPanels[0], FamilyInstanceReferenceType.CenterLeftRight));
            d.FamilyCreate.NewAlignment(geometry.Front, x2.GetReference(), Center(arrayPanels[1], FamilyInstanceReferenceType.CenterLeftRight));
            d.FamilyCreate.NewAlignment(geometry.Front, sill.GetReference(),
                Reference.ParseFromStableRepresentation(d, bottomReference.Replace(middleUniqueId, arrayPanels[0].UniqueId)));
            d.FamilyCreate.NewAlignment(geometry.Plan, y.GetReference(), Center(arrayPanels[0], FamilyInstanceReferenceType.CenterFrontBack));
            d.Regenerate();
            return new { ArrayId = array.Id.GetIdValue(), RemovedMiddleDimensions = remove.Count, Verification = VerifyParametricLouverWindow(d) };
#endif
        }

        private static object VerifyParametricLouverWindow(Document d)
        {
            var fm = d.FamilyManager;
            double Length(string name) => fm.CurrentType.AsDouble(fm.get_Parameter(name)).Value * 304.8;
            int count = fm.CurrentType.AsInteger(fm.get_Parameter("分格數")).Value;
            double width = Length("寬度"), middle = Length("中間格寬"), height = Length("高度"), sill = Length("預設窗台高度");
            double side = (width - (count - 2) * middle) / 2;
            if (count < 3 || count > 200 || side <= 2 * Length("窗框寬") || middle <= 2 * Length("窗框寬"))
                throw new InvalidOperationException("Panel count must be 3..200 with positive clear widths; increase total width or reduce count/middle width.");
            var arrays = new FilteredElementCollector(d).OfClass(typeof(LinearArray)).Cast<LinearArray>()
                .Where(a => a.Label?.Definition.Name == "中間窗格數").ToList();
            if (arrays.Count != 1 || arrays[0].NumMembers != count - 2)
                throw new InvalidOperationException("Native panel array count does not match requested count.");
            var instanceIds = new HashSet<long>(new FilteredElementCollector(d).OfClass(typeof(FamilyInstance)).Select(f => (long)f.Id.GetIdValue()));
            var bounds = ConstraintSolidBounds(d).Where(b => instanceIds.Contains(b.Id))
                .OrderBy(b => b.Min[0]).ToList();
            // Verify actual nested solids rather than trusting parameter values.
            if (bounds.Count != count) throw new InvalidOperationException("Visible solid panel count mismatch: " + bounds.Count + " vs " + count);
            double x = -width / 2, tolerance = 0.5;
            for (int i = 0; i < count; i++)
            {
                double panelWidth = i == 0 || i == count - 1 ? side : middle;
                var b = bounds[i];
                if (Math.Abs(b.Min[0] - x) > tolerance || Math.Abs(b.Max[0] - (x + panelWidth)) > tolerance ||
                    Math.Abs(b.Min[2] - sill) > tolerance || Math.Abs(b.Max[2] - sill - height) > tolerance)
                    throw new InvalidOperationException("Panel " + (i + 1) + " actual geometry failed width/position/height verification.");
                x += panelWidth;
            }
            return new { PanelCount = count, MiddleCount = count - 2, WidthMm = width, MiddleWidthMm = middle,
                SideWidthMm = side, HeightMm = height, NativeArrayCount = arrays[0].NumMembers, Panels = bounds };
        }
    }
}
