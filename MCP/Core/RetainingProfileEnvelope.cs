using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Core
{
    // Inputs and output use Revit internal feet. No API calls: tests exercise
    // the exact coverage, upper-envelope and continuity checks used in the model.
    internal static class RetainingProfileEnvelope
    {
        // Vertical-error RDP, with a global error bound at every measured knot.
        // A 0.5mm allowance avoids tiny tessellation slivers without changing grade.
        internal static List<Tuple<double, double>> Simplify(List<Tuple<double, double>> input, double tolerance)
        {
            var keep = new HashSet<int> { 0, input.Count - 1 };
            var pending = new Stack<Tuple<int, int>>(); pending.Push(Tuple.Create(0, input.Count - 1));
            while (pending.Count > 0)
            {
                var range = pending.Pop(); int a = range.Item1, b = range.Item2, split = -1; double error = tolerance;
                for (int i = a + 1; i < b; i++)
                {
                    double expected = input[a].Item2 + (input[b].Item2 - input[a].Item2) * (input[i].Item1 - input[a].Item1) / (input[b].Item1 - input[a].Item1);
                    double delta = Math.Abs(input[i].Item2 - expected);
                    if (delta > error) { error = delta; split = i; }
                }
                if (split >= 0) { keep.Add(split); pending.Push(Tuple.Create(a, split)); pending.Push(Tuple.Create(split, b)); }
            }
            return keep.OrderBy(i => i).Select(i => input[i]).ToList();
        }
        internal static List<Tuple<double, double>> Solve(List<Tuple<double, double, double, double>> intervals, double start, double end)
        {
            if (intervals.Count == 0 || intervals.Count > 2000) throw new InvalidOperationException("No usable terrain profile, or too complex (maximum 2000 crossing triangles).");
            double Z(Tuple<double, double, double, double> v, double s) => v.Item3 + (v.Item4 - v.Item3) * (s - v.Item1) / (v.Item2 - v.Item1);
            var stations = intervals.SelectMany(v => new[] { v.Item1, v.Item2 }).Where(v => v > start && v < end).Concat(new[] { start, end }).OrderBy(v => v).ToList();
            for (int i = 0; i < intervals.Count; i++) for (int j = i + 1; j < intervals.Count; j++)
            {
                var a = intervals[i]; var b = intervals[j];
                double lo = Math.Max(start, Math.Max(a.Item1, b.Item1)), hi = Math.Min(end, Math.Min(a.Item2, b.Item2));
                if (hi - lo < 1e-7) continue;
                double d0 = Z(a, lo) - Z(b, lo), d1 = Z(a, hi) - Z(b, hi);
                if (d0 * d1 < 0) stations.Add(lo + (hi - lo) * d0 / (d0 - d1));
            }
            stations.Sort(); var clean = new List<double>();
            foreach (double s in stations) if (clean.Count == 0 || s - clean.Last() > 1e-7) clean.Add(s);
            var result = new List<Tuple<double, double>>();
            for (int i = 1; i < clean.Count; i++)
            {
                double lo = clean[i - 1], hi = clean[i], mid = (lo + hi) / 2;
                var candidates = intervals.Where(v => v.Item1 <= mid && v.Item2 >= mid).ToList();
                if (candidates.Count == 0) throw new InvalidOperationException("Terrain profile has an uncovered gap; no extrapolation allowed.");
                var top = candidates.OrderByDescending(v => Z(v, mid)).First();
                double z0 = Z(top, lo), z1 = Z(top, hi);
                if (result.Count == 0) result.Add(Tuple.Create(lo, z0));
                else if (Math.Abs(result.Last().Item2 - z0) > .1 / 304.8) throw new InvalidOperationException("Terrain profile has a vertical discontinuity at station " + (lo * 304.8).ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "mm, elevation " + (result.Last().Item2 * 304.8).ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + " -> " + (z0 * 304.8).ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "mm; replacement unsafe.");
                result.Add(Tuple.Create(hi, z1));
                while (result.Count >= 3)
                {
                    var a = result[result.Count - 3]; var b = result[result.Count - 2]; var c = result.Last();
                    double z = a.Item2 + (c.Item2 - a.Item2) * (b.Item1 - a.Item1) / (c.Item1 - a.Item1);
                    if (Math.Abs(z - b.Item2) > .001 / 304.8) break;
                    result.RemoveAt(result.Count - 2);
                }
            }
            return result;
        }
    }
}
