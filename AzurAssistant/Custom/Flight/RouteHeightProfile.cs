using AzurAssistant.Game.Navigation.Terrain;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

// Ordered samples live in the route session. The persisted route and waypoint order stay intact.
internal sealed class RouteHeightProfile(RouteDefinition route, WorldMapRegion region, FlightHeightField field, FlightSolidObstacles solids)
{
    internal readonly record struct Sample(double X, double Y, double Distance, double Ground, double? Solid,
        FlightSolidObstacles.SpanMeters[] Layers);
    internal readonly record struct Reading(double Ground, double Floor, double? Roof, double Ceiling, double Forecast,
        double DescentLimit, double ScanLimit, double Radius, bool Straight);
    internal const double Headroom = 4 + FlightTerrainRoutePlanner.HeightEstimateReserveMeters;

    internal static (double? Support, double Ceiling) ResolveLayer(double height, double ground,
        FlightSolidObstacles.SpanMeters[] layers)
    {
        foreach (var layer in layers)
        {
            if (height >= layer.Top || height >= layer.Bottom && height >= layer.Top - 5)
            {
                ground = Math.Max(ground, layer.Top);
                continue;
            }
            // A single-valued raster can blend up into the island before reaching its edge.
            var ceiling = layer.Bottom - Headroom;
            return (ground <= height && ground + 4 <= ceiling ? ground : null, ceiling);
        }
        return (ground, double.PositiveInfinity);
    }

    private readonly Dictionary<int,Sample[]> _segments = [];
    internal string MapId => region.MapId;

    private Sample? Read(double x, double y, double distance)
    {
        var c = region.ToCanvas(x,y);
        if (field.HeightAt(c.X,c.Y) is not { } z || !double.IsFinite(z)) return null;
        return new(x,y,distance,z,solids.MaxTop(c.X,c.Y,c.X,c.Y,double.NegativeInfinity),solids.Layers(c.X,c.Y));
    }

    internal Sample[] Segment(int index)
    {
        if (_segments.TryGetValue(index,out var cached)) return cached;
        var point = route.Points[index];
        if (point is not { Terrain:{ } leg, X:{ } x, Y:{ } y, Map:{ } m } || m.Id != region.MapId
            || point.Action != null || point.TeleportId != null) return [];
        var dx=x-leg.FromX; var dy=y-leg.FromY;
        var length = Math.Sqrt(dx*dx+dy*dy)*region.MetersPerPixel;
        if (!double.IsFinite(length) || length>10000) return [];
        var count=Math.Max(1,(int)Math.Ceiling(length/Math.Min(1,region.MetersPerPixel)));
        var samples=new Sample[count+1];
        for (var i=0;i<=count;i++)
        {
            double t=(double)i/count;
            if (Read(leg.FromX+dx*t,leg.FromY+dy*t,length*t) is not { } sample) return _segments[index]=[];
            samples[i]=sample;
        }
        return _segments[index]=samples;
    }

    internal Reading? Predict(int index, MapPosition position, double height, FlightVelocity speed)
    {
        if ((uint)index >= (uint)route.Points.Count || position.MapId != region.MapId || !double.IsFinite(height)
            || route.Points[index].Terrain is not { } target || route.TerrainFlight is not { } settings) return null;
        if (index>0 && CruiseAltitude.CurrentLeg(route,index,position) is { } actual && actual!=target) index--;
        var first=Segment(index);
        if (first.Length==0) return null;
        var start=first[0];var end=first[^1];var dx=end.X-start.X;var dy=end.Y-start.Y;
        var t=Math.Clamp(((position.X-start.X)*dx+(position.Y-start.Y)*dy)/Math.Max(1e-9,dx*dx+dy*dy),0,1);
        var offset=t*end.Distance;
        var at=(int)Math.Round(t*(first.Length-1));
        var origin=first[at];
        var ground=origin.Ground;
        var floor=double.NegativeInfinity;double? roof=null;
        var ceiling=double.PositiveInfinity;var descentLimit=double.PositiveInfinity;
        var gradient=double.IsFinite(speed.ClimbGradient)?Math.Max(0,speed.ClimbGradient):0;
        var horizon=Math.Max(1,speed.HorizontalMetersPerSecond*5);
        var previous=double.PositiveInfinity;var forecast=0d;var downhill=true;var straight=true;
        var limit=double.PositiveInfinity;var radius=double.PositiveInfinity;
        var under=false;
        for (int i=index;i<route.Points.Count && -offset<=260;i++)
        {
            if (route.Points[i].Map is not { } owner || owner.Floor!=position.Floor || owner.CoordinateVersion!=position.CoordinateVersion) break;
            var samples=Segment(i);
            if (samples.Length==0) break;
            if (i>index && (Math.Abs(samples[0].X-end.X)>.01 || Math.Abs(samples[0].Y-end.Y)>.01)) break;
            end=samples[^1];
            for (var j=i==index?at:1;j<samples.Length;j++)
            {
                var s=samples[j];var d=Math.Max(0,s.Distance-offset);
                if (d>260) break;
                var (surface, cap) = ResolveLayer(height, s.Ground, s.Layers);
                if (double.IsFinite(cap))
                {
                    if (d <= 24) ceiling = Math.Min(ceiling, cap);
                    if (height < cap - 1.5) under = true;
                    if (surface is null)
                    {
                        if (i == index && j == at)
                            return new(double.NaN, height, null, ceiling, 0, height, height, 0, false);
                        straight = false;
                        break;
                    }
                }
                else if (under) { straight = false; break; }
                var support = surface ?? s.Ground;
                var top = s.Solid;
                if (i==index && j==at) ground=support;
                // A narrowing underpass needs a lateral check, not a climb through the rock.
                if (under && d>0 && (ceiling<height || support+settings.ClearanceMeters>ceiling))
                { straight=false; break; }
                var required=CruiseAltitude.RequiredNow(support+settings.ClearanceMeters,d,gradient);
                floor=Math.Max(floor,required);
                if (top is { } z && z>support)
                    roof=Math.Max(roof??double.NegativeInfinity,CruiseAltitude.RequiredNow(z+settings.ClearanceMeters+2,d,gradient));
                var baseLevel=Math.Max(support,top??support);
                var recover=Math.Max(0,d-10)*gradient*.8;
                if (d<=horizon)
                {
                    if (baseLevel>previous+5) downhill=false;
                    previous=Math.Min(previous,baseLevel);
                    if (downhill && ground-baseLevel>=5)
                        forecast=Math.Max(forecast,height-baseLevel-settings.ClearanceMeters
                            -FlightTerrainRoutePlanner.HeightEstimateReserveMeters-5);
                }
                if (CruiseAltitude.LongDescent(ground-support,speed.VerticalMetersPerSecond))
                    descentLimit=Math.Min(descentLimit,support+settings.ClearanceMeters+3*FlightTerrainRoutePlanner.HeightEstimateReserveMeters+recover);
                var scan=settings.ScanRadiusMeters;
                var gap=end.Distance;
                var r=settings.RequiredRadius(route.Points[i].Terrain!)+FlightTerrainRoutePlanner.ArrivalReserveMeters;
                var bound=support+Math.Sqrt(Math.Max(0,scan*scan-gap*gap-r*r))-FlightTerrainRoutePlanner.HeightEstimateReserveMeters;
                limit=Math.Min(limit,bound+recover);
                if (i==index && j==at)
                {
                    var h=Math.Abs(height-support)+FlightTerrainRoutePlanner.HeightEstimateReserveMeters;
                    radius=Math.Sqrt(Math.Max(0,scan*scan-gap*gap-h*h));
                }
                if (d<=24 && (height < baseLevel+settings.ClearanceMeters || height>bound)) straight=false;
            }
            if (under && !straight) break;
            offset-=end.Distance;
        }
        if (!double.IsFinite(floor) || !double.IsFinite(radius)) return null;
        return new(ground,floor,roof,ceiling,forecast,descentLimit,limit,radius,straight && !under);
    }
}
