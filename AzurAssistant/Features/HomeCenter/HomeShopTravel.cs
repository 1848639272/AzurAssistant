using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal static class HomeShopTravel
{
    internal const double RoadArrivalRadius = 10;

    internal static async Task MoveAsync(TaskContext context, IDailyUiRecognizer daily, PpOcrReader ocr,
        FrameSnapshot reference, Func<FrameSnapshot, bool> canInteract, CancellationToken token)
    {
        using var reader = new NavigationRecognizer(daily, ocr, NavigationLayout.DirectoryPath, HomeSceneReader.MapId);
        var road = new HomeRoadNetwork(reader.Maps.Single());
        var session = new NavigationSession(context, reader)
        {
            WalkingArrivalRadius = RoadArrivalRadius,
            ObserveFrame = frame => { if (canInteract(frame)) throw new ShopInRangeException(); }
        };
        var mount = new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "route-actions"));
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromMinutes(4));
        var work = budget.Token;
        try
        {
            NavigationObservation start;
            try
            {
                start = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
                    "定位家园小地图", work, 3, 300, NavigationStability.Stationary, minimapOnly: true, observationOnly: true);
            }
            catch (NavigationWaitTimeoutException)
            {
                context.Log("小地图未能确认家园坐标，尝试使用家园大地图定位");
                var anchor = await session.LocateOnLocalMapAsync(HomeSceneReader.MapId, reference, work);
                start = anchor.World with { Position = anchor.Position };
            }
            var points = road.Plan(start.Position!);
            if (!OnFoot(start.Frame)) throw new NavigationException("家园道路导航需要步行状态，已停止。");
            context.Log($"已确认家园坐标 ({start.Position!.X:F1}, {start.Position.Y:F1})，沿道路前往栗栗花小铺");
            var mover = new CoordinateMover(context, session, start, OnFoot);
            foreach (var point in points)
                await mover.MoveAsync(point, work, maximumDistance: 220);
            context.Log("已到小铺附近，重新确认场景招牌和交互选项");
        }
        catch (ShopInRangeException)
        {
            context.Input.ReleaseAll();
            context.Log("已看见栗栗花小铺的 F 交互，停步并重新确认选中项");
        }
        catch (Exception error) when (!token.IsCancellationRequested && (error is NavigationException or InputUnavailableException
            || error is OperationCanceledException && work.IsCancellationRequested))
        {
            context.Input.ReleaseAll();
            await CloseMapIfOpenAsync();
            throw new NavigationException(error is OperationCanceledException ? "家园道路导航超时。" : error.Message);
        }

        bool OnFoot(FrameSnapshot frame) => mount.Match(frame, "leave-mount") is null
            && mount.Match(frame, "flying") is null && mount.Match(frame, "ground") is null && mount.Match(frame, "wheel") is null;

        async Task CloseMapIfOpenAsync()
        {
            static bool Map(NavigationObservation o) => o.Page is NavigationPage.LocalMap or NavigationPage.WorldMap;
            static bool Home(NavigationObservation o) => o.Page == NavigationPage.World && o.IsInHome;
            var page = await session.WaitAsync(o => Map(o) || Home(o), "确认家园当前页面", token, 4, 250,
                NavigationStability.Page, observationOnly: true, observe: reader.ObserveHomePortalAsync);
            for (var i = 0; i < 2 && Map(page); i++)
            {
                await session.ActAsync(page, Map, (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct),
                    "关闭家园地图", token, NavigationStability.Page, observeForInput: reader.ObserveHomePortalAsync);
                page = await session.WaitAsync(o => Home(o) || Map(o), "确认关闭家园地图后的画面", token, 4, 300,
                    NavigationStability.Page, observationOnly: true, observe: reader.ObserveHomePortalAsync);
            }
            if (!Home(page)) throw new NavigationException("未能确认返回家园场景。");
        }
    }

    private sealed class ShopInRangeException : Exception;
}
