using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace AzurAssistant.CloudGame;

/// <summary>Page-level helpers for starting and ending the cloud game: read-only page scans, clicks at page positions,
/// the expected end of the stream, the remaining play time and page screenshots.</summary>
public sealed partial class CloudGameHost
{
    private string? _pageScanScript;
    private CloudTimeBalance? _timeBalance;
    private TimeSpan _expectedEndUntil;
    private string? _expectedEndReason;
    private bool _expectedEndLogged;

    /// <summary>The assistant's log folder; page snapshots go to its <c>cloud</c> sub folder.</summary>
    public string? LogDirectory { get; internal set; }

    internal CloudPageTexts PageTexts => _rules.Page!;

    /// <summary>Set once the current 一条龙 started the game or observed it; a run rejected early never ends the cloud game.</summary>
    internal bool RunTouchedGame { get; set; }

    /// <summary>A message for the panel banner that is not a disconnect (for example: the cloud game could not be ended normally).</summary>
    internal event Action<string, bool>? NoticeRaised;

    internal void RaiseNotice(string message, bool error) => NoticeRaised?.Invoke(message, error);

    /// <summary>The last remaining play time the page received from its server (or read from the in-game panel).</summary>
    public CloudTimeBalance? TimeBalance { get { lock (_gate) return _timeBalance; } }

    private void InitializePageFeatures()
    {
        _pageScanScript = File.ReadAllText(Path.Combine(CloudGameOptions.AssetDirectory, "pagescan.js")).Trim().TrimEnd(';');
        _core!.WebResourceResponseReceived += OnResponseReceived;
    }

    private async void OnResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            var response = e.Response;
            if (response is null || response.StatusCode is < 200 or >= 300 || !response.Headers.Contains("Content-Type")) return;
            var type = response.Headers.GetHeader("Content-Type");
            if (!type.Contains("json", StringComparison.OrdinalIgnoreCase) && !type.Contains("text/plain", StringComparison.OrdinalIgnoreCase)) return;
            if (_core is null || !IsTrusted(_core.Source)) return;
            using var stream = await response.GetContentAsync();
            if (stream is null) return;
            using var memory = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
            {
                memory.Write(buffer, 0, read);
                if (memory.Length > 512 * 1024) return;
            }
            var bytes = memory.ToArray();
            if (!Encoding.UTF8.GetString(bytes).Contains("freeMinutesBalance", StringComparison.Ordinal)) return;
            using var document = JsonDocument.Parse(bytes);
            if (CloudTimeBalance.TryParse(document.RootElement, "网页的时长接口") is { } balance) SetTimeBalance(balance);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException or IOException
            or ArgumentException or UnauthorizedAccessException) { }
    }

    /// <summary>Forgets the balance (the self-test fills it with simulated values).</summary>
    internal void ClearTimeBalance() { lock (_gate) _timeBalance = null; }

    internal void SetTimeBalance(CloudTimeBalance balance)
    {
        CloudTimeBalance? previous;
        lock (_gate) { previous = _timeBalance; _timeBalance = balance; }
        if (previous is null || previous.FreeMinutes != balance.FreeMinutes || previous.PaidMinutes != balance.PaidMinutes
            || previous.CardActive != balance.CardActive)
            _log($"剩余时长：{balance.Describe()}");
    }

    /// <summary>The assistant is about to end or restart the stream itself: until <paramref name="duration"/> passes or
    /// <see cref="ClearExpectedStreamEnd"/> is called, a vanishing picture or a page jump is not a failure.</summary>
    internal void ExpectStreamEnd(string reason, TimeSpan duration)
    {
        lock (_gate)
        {
            _expectedEndUntil = Now + duration;
            _expectedEndReason = reason;
            _expectedEndLogged = false;
        }
        _log($"{reason}：接下来 {duration.TotalSeconds:0} 秒内画面消失属于预期，不当作掉线");
    }

    internal void ClearExpectedStreamEnd()
    {
        lock (_gate) { _expectedEndUntil = TimeSpan.Zero; _expectedEndReason = null; }
    }

    internal bool IsExpectingStreamEnd { get { lock (_gate) return Now < _expectedEndUntil; } }

    /// <summary>True when a failure raised now is part of the assistant's own end / restart (logged once, not raised).</summary>
    private bool SuppressExpectedFatal(string reason)
    {
        string? why;
        lock (_gate)
        {
            if (Now >= _expectedEndUntil) return false;
            why = _expectedEndReason;
            if (_expectedEndLogged) return true;
            _expectedEndLogged = true;
        }
        _log($"页面状态「{reason}」发生在{why}期间，属于预期，不当作掉线");
        return true;
    }

    /// <summary>Evaluates a read-only expression in the page and returns its JSON value.</summary>
    internal Task<JsonElement> EvaluateAsync(string expression) => OnUi(async () =>
    {
        string json;
        try
        {
            json = await _core!.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { expression, returnByValue = true }));
        }
        catch (COMException ex) { throw new InvalidOperationException("网页脚本执行失败：" + ex.Message, ex); }
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("exceptionDetails", out var details))
            throw new InvalidOperationException("网页脚本出错：" + (details.TryGetProperty("text", out var t) ? t.GetString() : "未知"));
        return document.RootElement.TryGetProperty("result", out var result) && result.TryGetProperty("value", out var value)
            ? value.Clone() : default;
    });

    /// <summary>Runs assets/cloud/pagescan.js ("scan", "snapshot" or "probe" at a page point).</summary>
    internal Task<JsonElement> ScanPageAsync(string mode = "scan", double x = 0, double y = 0)
    {
        if (_pageScanScript is null) throw new InvalidOperationException("云游戏面板尚未就绪。");
        // Texts that mark clickable plain elements even without a pointer cursor (the daily reward hint, notices).
        string[] texts = [PageTexts.DailyRewardHint, .. PageTexts.DismissTexts];
        return EvaluateAsync($"({_pageScanScript})({JsonSerializer.Serialize(new { mode, x, y, texts })})");
    }

    /// <summary>A real left click (move, press, release) at page CSS coordinates, like a person clicking the page.</summary>
    internal async Task PageClickAsync(double x, double y, CancellationToken token)
    {
        await MouseAsync("mouseMoved", Math.Max(0, x - 4), y);
        await MouseAsync("mouseMoved", x, y);
        await MouseAsync("mousePressed", x, y, "left", 1, 1);
        NoteInput();
        try { await Task.Delay(60, token); }
        finally { await MouseAsync("mouseReleased", x, y, "left", 0, 1); }
    }

    /// <summary>The visible page as PNG (including the web page around the game), for page snapshots.</summary>
    internal Task<byte[]> CapturePagePngAsync() => OnUi(async () =>
    {
        var json = await _core!.CallDevToolsProtocolMethodAsync("Page.captureScreenshot",
            JsonSerializer.Serialize(new { format = "png", fromSurface = true, captureBeyondViewport = false }));
        using var document = JsonDocument.Parse(json);
        return Convert.FromBase64String(document.RootElement.GetProperty("data").GetString() ?? "");
    });
}
