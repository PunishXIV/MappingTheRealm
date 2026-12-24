using System;
using System.Linq;
using System.Numerics;

namespace MappingTheRealm.Navigation;

public sealed record AvoidanceArea(string Id, uint Territory, Vector2[] Points, float Radius, bool Ground, bool Flight, float Penalty)
{
    internal static AvoidanceArea Create(string id,uint territory,Vector2[] points,float radius,bool ground,bool flight,float penalty)
    {
        if (territory == 0 || !ground && !flight || !float.IsFinite(penalty) || penalty < 0 ||
            points == null || points.Length is 0 or 2 or > 64 || points.Any(p=>!float.IsFinite(p.X+p.Y) || p.Length()>10000) ||
            !float.IsFinite(radius) || (points.Length==1 ? radius is < 0.5f or > 2048 : radius!=0))
            throw new ArgumentException("Choose a circle or convex polygon and at least one movement mode.");
        var copy = points.ToArray();
        if (copy.Length > 1)
        {
            float sign=0;
            for (int i=0;i<copy.Length;i++)
            {
                var a=copy[i];
                var b=copy[(i+1)%copy.Length];
                foreach (var p in copy)
                {
                    if (p==a || p==b) continue;
                    float cross=Cross(b-a,p-a);
                    if (Math.Abs(cross)<0.001f || sign*cross<0) throw new ArgumentException("Select distinct corners in order around a convex polygon.");
                    sign=Math.Sign(cross);
                }
            }
            if (sign==0 || copy.Distinct().Count()!=copy.Length) throw new ArgumentException("Duplicate polygon corners.");
            if (sign<0) Array.Reverse(copy);
        }
        return new(id,territory,copy,radius,ground,flight,penalty);
    }

    private static float Cross(Vector2 a,Vector2 b) => a.X*b.Y-a.Y*b.X;
    internal Vector2 Center => Points.Aggregate(Vector2.Zero,(a,b)=>a+b)/Points.Length;
    internal float Bound => Radius>0 ? Radius : Points.Max(p=>Vector2.Distance(p,Center));
    internal Vector2[] Ring(float margin=0)
    {
        var c=Center;
        if (Radius>0)
            return Enumerable.Range(0,32).Select(i=>c+(Radius+margin)/MathF.Cos(MathF.PI/32)*
                new Vector2(MathF.Cos(i*MathF.Tau/32),MathF.Sin(i*MathF.Tau/32))).ToArray();
        return Points.Select(p=>p+Vector2.Normalize(p-c)*margin).ToArray();
    }

    internal bool Intersects(Vector2 a,Vector2 b)
    {
        var d=b-a;
        if (Radius>0)
        {
            var t=Math.Clamp(Vector2.Dot(Points[0]-a,d)/Math.Max(1e-8f,d.LengthSquared()),0,1);
            return Vector2.DistanceSquared(Points[0],a+d*t)<=Radius*Radius;
        }
        float low=0, high=1;
        for (int i=0;i<Points.Length;i++)
        {
            var edge=Points[(i+1)%Points.Length]-Points[i];
            var side=Cross(edge,a-Points[i]);
            var slope=Cross(edge,d);
            if (Math.Abs(slope)<1e-6f) { if (side<0) return false; }
            else if (slope>0) low=Math.Max(low,-side/slope);
            else high=Math.Min(high,-side/slope);
            if (low>high) return false;
        }
        return true;
    }
}
