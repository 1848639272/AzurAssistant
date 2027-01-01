using P = (double X, double Y);
namespace AzurAssistant.Features.WorldMap;

internal static class TowerDetour
{
    internal static Routes.RouteDefinition Plan(Routes.RouteDefinition route, Action<string> log, CancellationToken token)
    {
        if (route.Map.Id != "101000" || route.TerrainFlight is not { AutomaticCoverage: true } settings
            || WorldMapRegion.ByMapId(route.Map.Id) is not { } region) return route;
        try
        {
            if (WorldMapHeightField.Load(region) is not { } field || WorldMapSolidObstacles.Load(region.MapId) is not { } obstacles) return route;
            var points = route.Points.ToArray();
            var count = 0;
            for (int start=0; start+6<points.Length;start++)
            {
                token.ThrowIfCancellationRequested();
                var span=points[start..(start+7)];
                if (span.Any(p=>p.Map!=route.Map || p is not { Terrain:not null, X:not null,Y:not null, EscapeStep:null, Action:null,TeleportId:null,PreciseLanding:false })) continue;
                var src=span.Select(p=>(X:p.X!.Value,Y:p.Y!.Value)).ToArray();
                if(Enumerable.Range(1,6).Any(i=>span[i].Terrain!.FromX!=src[i-1].X || span[i].Terrain!.FromY!=src[i-1].Y)) continue;
                var path=Try(src,field,obstacles,(candidate,shift)=>shift<=settings.GroundRadiusMeters*.5 && AirWallZones.IsClearPath(candidate,region.MapId));
                if(path is null) continue;
                for(int i=1;i<7;i++)
                {
                    var leg=span[i].Terrain! with {FromX=path[i-1].X,FromY=path[i-1].Y};
                    points[start+i]=span[i] with { X=path[i].X,Y=path[i].Y,Terrain=leg };
                }
                count++;
                start+=5;
            }
            if(count==0) return route;
            log($"城邦高建筑侧绕 {count} 段，保持原始点位编号");
            return route with { Points=points };
        }
        catch(Exception e) when(e is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException or System.Text.Json.JsonException)
        {
            log("侧绕资源不可用，保留原航线："+e.Message);
            return route;
        }
    }

    // Seven consecutive plain city sweep points. Keep the endpoints for a continuous rejoin.
    internal static P[]? Try(P[] src, WorldMapHeightField field, WorldMapSolidObstacles solids,
        Func<IReadOnlyList<P>,double,bool> accept)
    {
        const double k=2500d/8192;
        if(src.Length!=7) return null;
        var dx=src[6].X-src[0].X; var dy=src[6].Y-src[0].Y;
        var length=Math.Sqrt(dx*dx+dy*dy);
        if(!double.IsFinite(length)||length*k is <75 or >121) return null;
        for(int i=1;i<6;i++)
        {
            var progress=(src[i].X-src[i-1].X)*dx+(src[i].Y-src[i-1].Y)*dy;
            if(progress<=0 || Math.Abs((src[i].X-src[0].X)*dy-(src[i].Y-src[0].Y)*dx)*k/length>1) return null;
        }
        bool Clear(P[] path, bool original)
        {
            bool hit=false;
            for(int i=1;i<7;i++)
            {
                var a=path[i-1];var b=path[i];
                var n=(int)Math.Ceiling(Math.Sqrt(Math.Pow(a.X-b.X,2)+Math.Pow(a.Y-b.Y,2)));
                if(n<1||n*k>30)return false;
                for(int j=0;j<=n;j++)
                {
                    double x=a.X+(b.X-a.X)*j/n,y=a.Y+(b.Y-a.Y)*j/n;
                    double r=original?0:3/k+0.5;
                    if(x<r||y<r||x>=8192-r||y>=8192-r||field.HeightAt(x,y) is not {} z||!double.IsFinite(z))return false;
                    var top=solids.MaxTop(x-r,y-r,x+r,y+r,double.NegativeInfinity);
                    if(original){if(top>z+45)hit=true;continue;}
                    if(top>z+45||solids.IntersectsOverhead(x-r,y-r,x+r,y+r,double.MinValue,double.MaxValue))return false;
                }
            }
            return !original||hit;
        }
        if(!Clear(src,true))return null;
        foreach(int shift in new[]{7,-7,11,-11,15,-15,17,-17,19,-19,21,-21,24,-24,27,-27,30,-30,33,-33,36,-36,39,-39})
        {
            P[] path=[..src];
            for(int i=1;i<6;i++){
                var delta=shift*(i is 1 or 5 ? .5 : 1);
                path[i]=(src[i].X-dy/length*delta/k,src[i].Y+dx/length*delta/k);
            }
            if(Clear(path,false)&&accept(path,Math.Abs(shift)))return path;
        }
        return null;
    }
}
