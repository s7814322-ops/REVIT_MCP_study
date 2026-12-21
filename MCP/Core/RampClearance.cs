using System;
using System.Collections.Generic;
using Point3 = System.ValueTuple<double, double, double>;

namespace RevitMCP.Core
{
    // Coordinates in feet. Both triangles are stored counterclockwise in XY.
    internal sealed class RampTriangle
    {
        internal readonly (double x, double y, double z)[] P;
        internal readonly double Area2, Left, Right, Bottom, Top;

        internal RampTriangle(Point3 a, Point3 b, Point3 c)
        {
            Area2 = Cross(a, b, c);
            P = Area2 < 0 ? new[] { a, c, b } : new[] { a, b, c };
            Left = Math.Min(a.Item1, Math.Min(b.Item1, c.Item1));
            Right = Math.Max(a.Item1, Math.Max(b.Item1, c.Item1));
            Bottom = Math.Min(a.Item2, Math.Min(b.Item2, c.Item2));
            Top = Math.Max(a.Item2, Math.Max(b.Item2, c.Item2));
        }

        static double Cross((double x,double y,double z) a, (double x,double y,double z) b,
                            (double x,double y,double z) p) =>
            (b.x-a.x)*(p.y-a.y) - (b.y-a.y)*(p.x-a.x);

        // Clip the beam triangle against the three floor half-planes. The signed
        // clearance is affine on this polygon, so its minimum occurs at a vertex.
        internal static (double x,double y,double beam,double floor)? Minimum(
            IEnumerable<RampTriangle> beams, IReadOnlyList<RampTriangle> floors)
        {
            (double x,double y,double beam,double floor)? best = null;
            double min = double.PositiveInfinity;
            var poly = new List<(double x,double y,double z)>(8);
            var next = new List<(double x,double y,double z)>(8);
            foreach (var b in beams)
            foreach (var f in floors)
            {
                if (b.Right < f.Left || f.Right < b.Left || b.Top < f.Bottom || f.Top < b.Bottom ||
                    Math.Abs(b.Area2) < 1e-12 || Math.Abs(f.Area2) < 1e-12) continue;
                poly.Clear();
                poly.AddRange(b.P);
                for (int i = 0; i < 3 && poly.Count > 0; i++)
                {
                    next.Clear();
                    var a = f.P[i];
                    var end = f.P[(i+1)%3];
                    var prev = poly[poly.Count-1];
                    double d = Cross(a,end,prev);
                    foreach (var q in poly)
                    {
                        double e = Cross(a,end,q);
                        if ((d < 0) != (e < 0))
                        {
                            double t = d/(d-e);
                            next.Add((prev.x+t*(q.x-prev.x), prev.y+t*(q.y-prev.y), prev.z+t*(q.z-prev.z)));
                        }
                        if (e >= 0) next.Add(q);
                        prev = q;
                        d = e;
                    }
                    var swap = poly;
                    poly = next;
                    next = swap;
                }
                foreach (var q in poly)
                {
                    var a = f.P[0];
                    double z = a.z + (Cross(a,q,f.P[2])*(f.P[1].z-a.z)
                                    + Cross(a,f.P[1],q)*(f.P[2].z-a.z))/Math.Abs(f.Area2);
                    if (q.z-z >= min) continue;
                    min = q.z-z;
                    best = (q.x,q.y,q.z,z);
                }
            }
            return best;
        }
    }
}
