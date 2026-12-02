using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Interop;
using AzurAssistant.UI;

namespace AzurAssistant.CloudGame;

/// <summary>
/// "操作自检": the user follows prompts on assets/cloud/selftest.html?lab=1 with the real mouse and keyboard. The page
/// judges each step; the real mouse is measured with raw input to compare the turning sensitivity with a normal browser.
/// </summary>
internal sealed class CloudPlayLab(CloudGameHost host, Action<string> log, CloudRawMouse raw, Func<double> dpiScale, Func<int> blockedKeyMenus,
    Func<CloudHotkeySet> hotkeys)
{
    private readonly Channel<JsonElement> _events = Channel.CreateUnbounded<JsonElement>();
    private (long Raw, long Cursor) _measureStart;
    private (double Raw, double Cursor, double Movement)? _free;

    public void NotifyLayout(string layout)
    {
        try { _ = host.PostToPageAsync(new { type = "lab-layout", layout }); } catch (InvalidOperationException) { }
    }

    public async Task<string> RunAsync(CancellationToken token)
    {
        var results = new List<string>();
        void Event(JsonElement e) => _events.Writer.TryWrite(e);
        host.SelfTestEvent += Event;
        host.IsSelfTestActive = true;
        host.IsPlayLabActive = true;
        var rawRegistered = raw.IsActive;
        var keys = hotkeys();
        string summary = "";
        try
        {
            await host.SetAutomationModeAsync(false);
            log($"[云游戏操作自检] 开始：打开离线操作实验页（不连接云游戏）。真实鼠标测量：{(rawRegistered ? "已开启" : "不可用")}；屏幕缩放 {dpiScale() * 100:0}%");
            var query = $"?lab=1&host=1&collapse={Uri.EscapeDataString(keys.Collapse.Text)}&full={Uri.EscapeDataString(keys.Fullscreen.Text)}";
            await host.NavigateSelfTestAsync(query);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(30));
            while (true)
            {
                JsonElement e;
                try { e = await _events.Reader.ReadAsync(deadline.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { results.Add("操作自检超时（30 分钟内没有完成）"); break; }
                var ev = Str(e, "ev");
                if (ev == "lab-step")
                {
                    var line = $"第 {Num(e, "index"):0} 步「{Str(e, "name")}」{(Str(e, "result") == "pass" ? "通过" : Str(e, "result") == "skip" ? "跳过" : "未通过")}：{Str(e, "detail")}";
                    results.Add(line);
                    log("[云游戏操作自检] " + line);
                }
                else if (ev == "lab-measure") await MeasureAsync(e);
                else if (ev == "lab-log") log("[云游戏操作自检] " + Str(e, "text"));
                else if (ev == "lab-summary")
                {
                    summary = Str(e, "text");
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { results.Add("操作自检已取消"); }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { results.Add($"操作自检中断：{ex.Message}"); }
        finally
        {
            host.SelfTestEvent -= Event;
            host.IsPlayLabActive = false;
            host.ClearFatal();
            host.IsSelfTestActive = false;
            try { await host.NavigateCloudAsync(); } catch (InvalidOperationException) { }
        }
        var all = $"[云游戏操作自检] 汇总：{summary}；助手拦截 Alt 窗口菜单 {blockedKeyMenus()} 次" +
                  (results.Count > 0 ? " / " + string.Join(" / ", results) : "");
        log(all);
        return all.Replace(" / ", "\n");
    }

    /// <summary>
    /// Free step: how many cursor pixels one raw mouse count moves. Locked step: what the page received versus what a
    /// normal browser would report for the same motion (cursor movement in device-independent pixels).
    /// </summary>
    private async Task MeasureAsync(JsonElement e)
    {
        var phase = Str(e, "phase");
        var kind = Str(e, "kind");
        if (phase == "start") { _measureStart = (raw.RawX, raw.CursorX); return; }
        var counts = raw.RawX - _measureStart.Raw;
        var cursor = raw.CursorX - _measureStart.Cursor;
        var movement = Num(e, "movementX");
        string text;
        if (kind == "free")
        {
            _free = (counts, cursor, movement);
            text = counts == 0 ? "未测到真实鼠标移动（真实鼠标测量不可用）"
                : $"未锁定：真实鼠标 {counts} 计数，光标移动 {cursor} 像素，网页 movementX 合计 {movement:0}（每像素 {(cursor != 0 ? movement / cursor : 0):0.###}）";
        }
        else
        {
            if (_free is { Raw: not 0 } free && counts != 0)
            {
                var cursorPerRaw = free.Cursor / free.Raw;
                var expected = counts * cursorPerRaw / Math.Max(0.5, dpiScale());
                var factor = expected != 0 ? movement / expected : 0;
                text = $"锁定后：真实鼠标 {counts} 计数，网页 movementX 合计 {movement:0}；普通浏览器预计约 {expected:0}，" +
                       $"转视角灵敏度约为 Edge 的 {factor:0.##} 倍（1 左右表示一样）";
            }
            else text = $"锁定后：网页 movementX 合计 {movement:0}（缺少真实鼠标数据，无法和 Edge 换算）";
        }
        log("[云游戏操作自检] 灵敏度测量 " + text);
        try { await host.PostToPageAsync(new { type = "lab-host-measure", kind, text }); } catch (InvalidOperationException) { }
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static double Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}
