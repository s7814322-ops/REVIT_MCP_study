using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;

namespace RevitMCP.Core
{
    // Project the strip outside the footprint onto the member axis, so both
    // inclined boundaries and off-center holes trim the entire member width.
    public static class BaffleLayout
    {
        public static List<Tuple<double,double>> FullWidthIntervals(Geometry shape,bool alongX,double station,double width)
        {
            if(width<=0 || double.IsNaN(width) || double.IsInfinity(width))throw new ArgumentException("Positive finite width required.");
            double low=station-width/2,high=station+width/2;
            var e=shape.EnvelopeInternal;
            var start=alongX?e.MinX:e.MinY;
            var finish=alongX?e.MaxX:e.MaxY;
            var strip=shape.Factory.ToGeometry(alongX?new Envelope(start,finish,low,high):new Envelope(low,high,start,finish));
            var outside=strip.Difference(shape);
            var excluded=new List<Tuple<double,double>>();
            void Project(Geometry g)
            {
                if(g.IsEmpty)return;
                if(g is Polygon polygon)
                {
                    var b=polygon.EnvelopeInternal;
                    excluded.Add(Tuple.Create(alongX?b.MinX:b.MinY,alongX?b.MaxX:b.MaxY));
                }
                else if(g is GeometryCollection group)
                    for(int i=0;i<group.NumGeometries;i++)Project(group.GetGeometryN(i));
            }
            Project(outside);
            var intervals=new List<Tuple<double,double>>();
            double cursor=start;
            foreach(var cut in excluded.OrderBy(p=>p.Item1))
            {
                if(cut.Item1-cursor>0.001)intervals.Add(Tuple.Create(cursor,cut.Item1));
                cursor=Math.Max(cursor,cut.Item2);
            }
            if(finish-cursor>0.001)intervals.Add(Tuple.Create(cursor,finish));
            return intervals;
        }
    }
}
