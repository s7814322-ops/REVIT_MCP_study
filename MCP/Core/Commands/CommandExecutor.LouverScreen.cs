using System;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        private static object AddLouverInsectScreen(Document d)
        {
            var fm = d.FamilyManager;
            if (fm.get_Parameter("中間窗格數") != null)
                VerifyParametricLouverWindow(d);
            else
            {
                var panels = new FilteredElementCollector(d).OfClass(typeof(FamilyInstance))
                    .Cast<FamilyInstance>().ToList();
                if (panels.Count != 3 || panels.Any(panel => panel.Symbol.Family.Name != "格柵窗_2025版") ||
                    fm.get_Parameter("寬1") == null || fm.get_Parameter("寬2") == null)
                    throw new ArgumentException("Expected the fixed three-panel louver window.");
            }
            const string toggle = "顯示防蟲網";
            if (fm.get_Parameter(toggle) != null) throw new ArgumentException("Screen control already exists.");
            var planes = new FilteredElementCollector(d).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().ToList();
            var depth = new FilteredElementCollector(d).OfClass(typeof(Dimension)).Cast<Dimension>()
                .Single(dim => { try { return dim.FamilyLabel?.Definition.Name == "窗框厚"; } catch { return false; } });
            var interior = planes.Single(p => p.Name == "室內").BubbleEnd.Y;
            var back = depth.References.Cast<Reference>().Select(r => (ReferencePlane)d.GetElement(r.ElementId))
                .OrderBy(p => Math.Abs(p.BubbleEnd.Y - interior)).First();
            var g = new SharedGateGeometry(d, "網片_");
            double sign = Math.Sign(interior - back.BubbleEnd.Y);
            if (sign == 0) throw new InvalidOperationException("Cannot identify screen side.");
            var other = g.Offset(1, back, sign * 2);
            var mat = (Material)d.GetElement(Material.Create(d, "防蟲網_灰色網面"));
            mat.Color = new Color(94, 99, 100);
            mat.Transparency = 75;
            var pattern = new FillPattern("防蟲網_交叉網紋", FillPatternTarget.Model,
                FillPatternHostOrientation.ToHost, 0, 5 / 304.8, 5 / 304.8);
            mat.SurfaceForegroundPatternId = FillPatternElement.Create(d, pattern).Id;
            mat.SurfaceForegroundPatternColor = new Color(90, 90, 90);
            ReferencePlane P(string name) => planes.Single(p => p.Name == name);
            var mesh = g.Box(P("左"), P("右"), sign < 0 ? other : back, sign < 0 ? back : other,
                P("門檻"), P("頭"), mat.Id);
            var control = fm.AddParameter(toggle, GroupTypeId.Visibility, SpecTypeId.Boolean.YesNo, true);
            fm.AssociateElementParameterToFamilyParameter(mesh.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM), control);
            fm.Set(control, 1);
            return new { MeshId = mesh.Id.GetIdValue(), Parameter = toggle, Instance = control.IsInstance };
        }
    }
}
