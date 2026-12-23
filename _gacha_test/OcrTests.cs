using System.Globalization;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Gacha;
using AzurAssistant.Vision;

namespace GachaTest;

static partial class Program
{
    // ---------------- OCR 合成画面 / 假游戏会话 ----------------

    private const int FrameW = 1920;
    private const int FrameH = 1080;
    private static readonly PixelRegion StagePanel = new(200, 140, 1100, 620);
    private static readonly double[] OcrCols = [0.230, 0.528, 0.700, 0.847];
    private static readonly double[] OcrRowCenters = [0.40, 0.47, 0.54, 0.61, 0.68];
    private static readonly string[] OcrHeaders = ["类型", "名称", "卡池名称", "抽卡时间"];
    private static readonly (string Name, string Type, int Stars)[] SampleItems =
    [
        ("魂引", "灵子", 3), ("黯星花", "灵子", 3), ("五谷丰登", "灵子", 3),
        ("寒悠悠", "角色", 4), ("莉莉", "角色", 4), ("芃芃", "角色", 4),
        ("涂山小玉", "角色", 5), ("佩佩", "角色", 5), ("米砂", "角色", 5),
    ];

    private sealed record RowSpec(string Type, string Name, string Pool, string Time);

    private sealed class PageSpec
    {
        public List<RowSpec> Rows { get; set; } = [];
        public HashSet<int> GoldRows { get; set; } = [];
        public int? Current { get; set; }
        public int? Total { get; set; }
        public bool IncludeFraction { get; set; } = true;
        public bool NoHeader { get; set; }
        public bool Empty { get; set; }
        public bool ArrowEnabled { get; set; } = true;
        public bool HidePanel { get; set; }
    }

    private static PageSpec MakePage(int current, int total, params RowSpec[] rows) =>
        new() { Current = current, Total = total, Rows = [.. rows] };

    private static PageSpec MakeRecordPage(string pool, DateTime firstTime, int firstIndex, int count, int current, int total,
        bool goldFive = true)
    {
        var page = new PageSpec { Current = current, Total = total };
        for (var k = 0; k < count; k++)
        {
            var item = SampleItems[(firstIndex + k) % SampleItems.Length];
            page.Rows.Add(new RowSpec(item.Type, $"{item.Name}({item.Stars}星)", pool,
                firstTime.AddMinutes(-k).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
            if (goldFive && item.Stars == 5) page.GoldRows.Add(k);
        }
        return page;
    }

    private static void Fill(byte[] pixels, int x0, int y0, int x1, int y1, byte b, byte g, byte r)
    {
        x0 = Math.Max(0, x0);
        y0 = Math.Max(0, y0);
        x1 = Math.Min(FrameW, x1);
        y1 = Math.Min(FrameH, y1);
        for (var y = y0; y < y1; y++)
        {
            var row = y * FrameW * 4;
            for (var x = x0; x < x1; x++)
            {
                var i = row + x * 4;
                pixels[i] = b;
                pixels[i + 1] = g;
                pixels[i + 2] = r;
                pixels[i + 3] = 255;
            }
        }
    }

    private static byte[] PaintScene(PageSpec page)
    {
        var pixels = new byte[FrameW * FrameH * 4];
        Fill(pixels, 0, 0, FrameW, FrameH, 25, 25, 25);
        if (page.HidePanel) return pixels;
        Fill(pixels, StagePanel.X, StagePanel.Y, StagePanel.X + StagePanel.Width, StagePanel.Y + StagePanel.Height, 250, 250, 250);
        var w = StagePanel.Width;
        var h = StagePanel.Height;
        for (var i = 0; i < page.Rows.Count && i < OcrRowCenters.Length; i++)
        {
            var cy = StagePanel.Y + OcrRowCenters[i] * h;
            if (page.GoldRows.Contains(i))
            {
                var gy0 = (int)Math.Round(cy - 18);
                var gy1 = (int)Math.Round(cy + 18);
                // 金底只画在左右留白条（BGR 195,250,255 => R-B=60，符合金底判定）
                Fill(pixels, StagePanel.X + (int)(0.16 * w), gy0, StagePanel.X + (int)(0.34 * w), gy1, 195, 250, 255);
                Fill(pixels, StagePanel.X + (int)(0.88 * w), gy0, StagePanel.X + (int)(0.97 * w), gy1, 195, 250, 255);
            }
            var iy0 = (int)Math.Round(cy - 7);
            var iy1 = (int)Math.Round(cy + 7);
            Fill(pixels, StagePanel.X + (int)(0.40 * w), iy0, StagePanel.X + (int)(0.50 * w), iy1, 20, 20, 20);
            Fill(pixels, StagePanel.X + (int)(0.80 * w), iy0, StagePanel.X + (int)(0.86 * w), iy1, 20, 20, 20);
        }
        // 右箭头取样区：深色底 + 白色（可用）/灰色（禁用）箭头
        var ax0 = StagePanel.X + (int)((0.930 - 0.028) * w);
        var ax1 = StagePanel.X + (int)((0.930 + 0.028) * w);
        var ay0 = StagePanel.Y + (int)((0.841 - 0.028) * h);
        var ay1 = StagePanel.Y + (int)((0.841 + 0.028) * h);
        Fill(pixels, ax0 - 8, ay0 - 8, ax1 + 8, ay1 + 8, 30, 30, 30);
        var cx = StagePanel.X + (int)(0.930 * w);
        var cyArrow = StagePanel.Y + (int)(0.841 * h);
        var brightness = page.ArrowEnabled ? (byte)245 : (byte)120;
        Fill(pixels, cx - 20, cyArrow - 12, cx + 20, cyArrow + 12, brightness, brightness, brightness);
        return pixels;
    }

    private static FrameSnapshot FrameOf(byte[] pixels, long id) =>
        new(id, TimeSpan.FromMilliseconds(id), DateTimeOffset.Now, FrameW, FrameH, 1, (nint)1, pixels);

    private static FrameSnapshot MakeSceneFrame(PageSpec page, long id = 1) => FrameOf(PaintScene(page), id);

    private static GachaOcrItem OcrItem(double cx, double cy, double halfWidth, double halfHeight, string text, double score) =>
        new(new GachaOcrBox(cx - halfWidth, cy - halfHeight, cx + halfWidth, cy + halfHeight), text, score);

    private static List<GachaOcrItem> BuildPageItems(PageSpec page, PixelRegion? origin = null)
    {
        var p = origin ?? StagePanel;
        var items = new List<GachaOcrItem>();
        if (page.Empty)
        {
            items.Add(OcrItem(p.X + p.Width * 0.5, p.Y + p.Height * 0.5, 60, 10, "暂无记录", 0.9));
            return items;
        }
        if (!page.NoHeader)
        {
            for (var c = 0; c < 4; c++)
                items.Add(OcrItem(p.X + OcrCols[c] * p.Width, p.Y + 0.295 * p.Height, 38, 9, OcrHeaders[c], 0.96));
        }
        for (var i = 0; i < page.Rows.Count && i < OcrRowCenters.Length; i++)
        {
            var row = page.Rows[i];
            var cy = p.Y + OcrRowCenters[i] * p.Height;
            items.Add(OcrItem(p.X + OcrCols[0] * p.Width, cy, 28, 9, row.Type, 0.93));
            items.Add(OcrItem(p.X + OcrCols[1] * p.Width, cy, 58, 9, row.Name, 0.95));
            items.Add(OcrItem(p.X + OcrCols[2] * p.Width, cy, 50, 9, row.Pool, 0.92));
            items.Add(OcrItem(p.X + OcrCols[3] * p.Width, cy, 68, 9, row.Time, 0.91));
        }
        if (page.IncludeFraction && page.Current is { } current && page.Total is { } total)
        {
            var cy = p.Y + 0.83 * p.Height;
            items.Add(OcrItem(p.X + 0.57 * p.Width, cy, 20, 9, $"{current}/{total}", 0.93));
        }
        return items;
    }

    private static List<GachaOcrItem> ToPanelRelative(IReadOnlyList<GachaOcrItem> items, PixelRegion panel) =>
        items.Select(item => item with
        {
            Box = new GachaOcrBox(item.Box.X0 - panel.X, item.Box.Y0 - panel.Y, item.Box.X1 - panel.X, item.Box.Y1 - panel.Y),
        }).ToList();

    private sealed class ScriptedOcr : IGachaOcrEngine
    {
        public Func<PixelRegion, IReadOnlyList<GachaOcrItem>> OnRead { get; set; } = _ => [];
        public Func<PixelRegion, string> OnLine { get; set; } = _ => "";
        public int ReadCalls { get; private set; }
        public int LineCalls { get; private set; }

        public Task<IReadOnlyList<GachaOcrItem>> ReadAsync(FrameSnapshot frame, PixelRegion region, int scale,
            OcrPreprocessing preprocessing, CancellationToken token)
        {
            ReadCalls++;
            return Task.FromResult(OnRead(region));
        }

        public Task<string> ReadLineAsync(FrameSnapshot frame, PixelRegion region, int scale,
            OcrPreprocessing preprocessing, CancellationToken token)
        {
            LineCalls++;
            return Task.FromResult(OnLine(region));
        }

        public void Dispose() { }
    }

    private sealed class SceneInfo(string category, PageSpec page, string uidText, List<GachaOcrItem> items, string screen = "history")
    {
        public string Category { get; } = category;
        public PageSpec Page { get; } = page;
        public string UidText { get; } = uidText;
        public List<GachaOcrItem> Items { get; } = items;
        public string Screen { get; } = screen;
    }

    private sealed class FakeGame
    {
        public Dictionary<string, List<PageSpec>> Pools { get; } = new(StringComparer.Ordinal);
        public string CurrentCategory { get; set; } = GachaCategories.All[0];
        public int PageIndex { get; set; }
        public string UidText { get; set; } = "";
        public bool NoPanel { get; set; }
        public int ClickThrowsRemaining { get; set; }
        public int Activations { get; set; }
        public int Captures { get; set; }
        public List<ClientPoint> Clicks { get; } = [];
        public List<GameKey> Keys { get; } = [];
        /// <summary>当前画面：history（历史记录弹窗）/ gacha（观测主界面）/ detail（观测详情=概率说明页）/ world（大世界）/ menu（ESC 菜单）。</summary>
        public string Screen { get; set; } = "history";
        public bool F3Enabled { get; set; } = true;
        /// <summary>按 F3 打开观测后，前 N 次截帧为过渡画面（黑帧、无文字），模拟真实转场/加载。</summary>
        public int KeyTransitionFrames { get; set; }
        private int _transitionRemaining;
        /// <summary>观测详情页滚动位置：0=顶部（概率说明标题+五星+部分四星），1=底部（含攀高的幼崽+详情说明）。</summary>
        public int DetailScroll { get; set; }
        public string BannerName { get; set; } = "一刃入鞘";
        public string BannerCategory { get; set; } = "羁点观测";
        /// <summary>侧栏可点击的卡池列表（空=旧用例的纯黑主界面，不影响既有测试）。</summary>
        public List<(string Name, string Category, bool Limited)> SidebarBanners { get; } = [];
        public int SelectedBanner { get; set; }
        /// <summary>模拟真机点击缩略图后信息栏延迟切换的帧数（复现读到旧池名/旧倒计时的缺陷）。</summary>
        public int BannerSwitchDelayFrames { get; set; }
        /// <summary>模拟真机 2026-12-20 23:12 的死点击：点击缩略图后池子完全不切换。</summary>
        public bool ClickNoSwitch { get; set; }
        /// <summary>复刻真实输入层的「行动前画面过期」：前 N 次拖动直接抛异常（验证扫描器的重试与遍历的容错）。</summary>
        public int DragFailuresRemaining { get; set; }
        public int DragCalls { get; set; }
        /// <summary>光标是否在详情弹窗内容区内（复刻真机：弹窗外的手势落不到弹窗上）。</summary>
        public bool PointerInsideDetail { get; private set; }
        public int PointerMoves { get; private set; }
        /// <summary>一屏完整页：详情说明一开始就可见、页面不可滚（复刻真机 2026-12-20 21:05 胧月绮影形态）。</summary>
        public bool OneScreenDetail { get; set; }

        /// <summary>弹窗范围取 2026-12-20 实拍 2560×1440 面板 279,307,1990,761 的归一化比例。</summary>
        public void MovePointer(ClientPoint point)
        {
            PointerMoves++;
            PointerInsideDetail = Screen == "detail"
                && point.X >= FrameW * 0.109 && point.X <= FrameW * 0.777
                && point.Y >= FrameH * 0.213 && point.Y <= FrameH * 0.529;
        }
        private (string Name, string Category)? _pendingBanner;
        private int _pendingFrames;
        private static readonly int[] BannerRowYs = [260, 414, 584, 745];
        // 倒计时显示跟随「信息栏当前池名」（延迟切换时信息栏仍是旧池，不能提前用新池的倒计时）。
        public bool CurrentLimited
        {
            get
            {
                if (SidebarBanners.Count == 0) return true;
                var shown = SidebarBanners.FirstOrDefault(b => b.Name == BannerName);
                return shown.Limited || (SidebarBanners.All(b => b.Name != BannerName)
                    && SidebarBanners[Math.Min(SelectedBanner, SidebarBanners.Count - 1)].Limited);
            }
        }
        private long _nextFrameId = 1;
        private readonly Dictionary<long, SceneInfo> _scenes = new();

        public void Reset()
        {
            CurrentCategory = GachaCategories.All[0];
            PageIndex = 0;
            Clicks.Clear();
            Captures = 0;
            Activations = 0;
            _transitionRemaining = 0;
        }

        public SceneInfo? SceneOf(long frameId) => _scenes.GetValueOrDefault(frameId);

        public PageSpec CurrentPage => Pools[CurrentCategory][Math.Min(PageIndex, Pools[CurrentCategory].Count - 1)];

        public FrameSnapshot Capture()
        {
            Captures++;
            var id = _nextFrameId++;
            if (_pendingBanner is { } pending && --_pendingFrames <= 0)
            {
                BannerName = pending.Name;
                BannerCategory = pending.Category;
                _pendingBanner = null;
            }
            if (_transitionRemaining > 0)
            {
                _transitionRemaining--;
                var blank = new byte[FrameW * FrameH * 4];
                Fill(blank, 0, 0, FrameW, FrameH, 15, 15, 15);
                _scenes[id] = new SceneInfo(CurrentCategory, new PageSpec(), UidText, [], "blank");
                return FrameOf(blank, id);
            }
            if (Screen == "detail")
            {
                // 观测详情（概率说明）弹窗：真实画面同样是亮色大面板（FindPanel 会命中），
                // 只是面板里是概率说明文字而不是历史记录表格——用于复现「把概率说明页当历史记录页解析」的缺陷。
                // DetailScroll=1 时模拟滚到页面底部：整页内容上移，画面像素明显变化 → SameVisual 判定"有滚动"继续读。
                var detail = PaintScene(new PageSpec { ArrowEnabled = DetailScroll == 1 });
                if (DetailScroll == 1)
                    Fill(detail, StagePanel.X, StagePanel.Y, StagePanel.X + StagePanel.Width,
                        StagePanel.Y + StagePanel.Height, 210, 210, 235);
                _scenes[id] = new SceneInfo(CurrentCategory, new PageSpec(), UidText, [], "detail");
                return FrameOf(detail, id);
            }
            if (Screen is "world" or "gacha" or "menu")
            {
                var backdrop = new byte[FrameW * FrameH * 4];
                Fill(backdrop, 0, 0, FrameW, FrameH, 25, 25, 25);
                if (Screen == "gacha" && SidebarBanners.Count > 0)
                {
                    // 左侧缩略图：按 GachaPoolSwitcher 的取样列 x 0.5%..4.2% 画出足够亮的横带，模拟可点击卡池。
                    for (var i = 0; i < SidebarBanners.Count && i < BannerRowYs.Length; i++)
                        Fill(backdrop, (int)(FrameW * 0.006), BannerRowYs[i] - 22,
                            (int)(FrameW * 0.040), BannerRowYs[i] + 22, 200, 200, 200);
                    // 右侧海报区（GachaPoolSwitcher.SwitchCheckRegion）：亮度随「当前显示的池」变化，
                    // 复刻真机换池后海报区必然变化 → SameRegion 可判定点击是否真的切了池（不看池名）。
                    var shown = SidebarBanners.FindIndex(b => b.Name == BannerName);
                    var shade = (byte)(70 + Math.Clamp(shown < 0 ? SelectedBanner : shown, 0, 3) * 45);
                    Fill(backdrop, (int)(FrameW * 0.36), (int)(FrameH * 0.62), (int)(FrameW * 0.90), (int)(FrameH * 0.78), shade, shade, shade);
                }
                _scenes[id] = new SceneInfo(CurrentCategory, new PageSpec(), UidText, [], Screen);
                return FrameOf(backdrop, id);
            }
            if (NoPanel || CurrentPage.HidePanel)
            {
                var dark = new byte[FrameW * FrameH * 4];
                Fill(dark, 0, 0, FrameW, FrameH, 25, 25, 25);
                return FrameOf(dark, id);
            }
            var page = CurrentPage;
            var pixels = PaintScene(page);
            _scenes[id] = new SceneInfo(CurrentCategory, page, UidText, BuildPageItems(page));
            return FrameOf(pixels, id);
        }

        /// <summary>模拟键盘：F3 从大世界打开观测；ESC 逐层关闭（观测详情→观测主界面→大世界，大世界↔ESC 菜单）。</summary>
        public void PressKey(GameKey key)
        {
            Keys.Add(key);
            if (key == GameKey.Gacha)
            {
                if (F3Enabled && Screen == "world")
                {
                    Screen = "gacha";
                    _transitionRemaining = KeyTransitionFrames;
                }
                return;
            }
            if (key != GameKey.Escape) return;
            Screen = Screen switch
            {
                "world" => "menu",
                "menu" => "world",
                "gacha" => "world",
                "detail" => "gacha",
                "history" => "gacha", // 真机：历史记录弹窗 ESC 关闭后回到观测主界面
                _ => Screen,
            };
        }

        public void Click(ClientPoint point)
        {
            Clicks.Add(point);
            if (ClickThrowsRemaining > 0)
            {
                ClickThrowsRemaining--;
                throw new InputUnavailableException("模拟窗口被遮挡");
            }
            if (Screen == "gacha")
            {
                // 左侧缩略图列：点击切换选中的卡池（GachaPoolSwitcher.ClickX≈0.045W）。
                if (SidebarBanners.Count > 0 && point.X <= FrameW * 0.07)
                {
                    var idx = -1;
                    var best = double.MaxValue;
                    for (var i = 0; i < SidebarBanners.Count && i < BannerRowYs.Length; i++)
                    {
                        var d = Math.Abs(point.Y - BannerRowYs[i]);
                        if (d < best) { best = d; idx = i; }
                    }
                    if (idx >= 0 && best < 60)
                    {
                        if (ClickNoSwitch) return; // 模拟真机 23:12：点击缩略图后池子没有切换（死点击）
                        if (idx == SelectedBanner) return; // 点在已选中池上：真机无任何画面变化
                        SelectedBanner = idx;
                        if (BannerSwitchDelayFrames > 0)
                        {
                            _pendingBanner = (SidebarBanners[idx].Name, SidebarBanners[idx].Category);
                            _pendingFrames = BannerSwitchDelayFrames;
                        }
                        else
                        {
                            BannerName = SidebarBanners[idx].Name;
                            BannerCategory = SidebarBanners[idx].Category;
                        }
                        return;
                    }
                }
                // 观测主界面：点左下角「观测详情」→ 观测详情（概率说明）页。
                if (point.X <= FrameW * 0.30 && point.Y >= FrameH * 0.84) Screen = "detail";
                return;
            }
            if (Screen == "detail")
            {
                // 观测详情页：点「历史记录」页签 → 历史记录弹窗。
                if (point.X >= FrameW * 0.38 && point.X <= FrameW * 0.82 && point.Y >= FrameH * 0.18 && point.Y <= FrameH * 0.42)
                {
                    Screen = "history";
                    CurrentCategory = GachaCategories.All[0];
                    PageIndex = 0;
                }
                return;
            }
            if (Screen != "history") return;
            var xRel = (point.X - StagePanel.X) / (double)StagePanel.Width;
            var yRel = (point.Y - StagePanel.Y) / (double)StagePanel.Height;
            if (xRel < 0.19)
            {
                var index = Math.Clamp((int)Math.Round((yRel - 0.256) / 0.099), 0, GachaCategories.All.Count - 1);
                var category = GachaCategories.All[index];
                if (Pools.ContainsKey(category))
                {
                    CurrentCategory = category;
                    PageIndex = 0;
                }
            }
            else if (xRel > 0.80 && yRel is > 0.70 and < 0.95)
            {
                PageIndex = Math.Min(PageIndex + 1, Pools[CurrentCategory].Count - 1);
            }
        }
    }

    private sealed class FakeGameSession(FakeGame game) : IGachaGameSession
    {
        public bool IsForeground => true;

        public Task<FrameSnapshot> CaptureAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(game.Capture());
        }

        public Task ActivateAsync(CancellationToken token)
        {
            game.Activations++;
            return Task.CompletedTask;
        }

        public Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
        {
            game.Click(point);
            return Task.CompletedTask;
        }

        public Task PressKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
        {
            game.PressKey(key);
            return Task.CompletedTask;
        }

        public Task MovePointerAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
        {
            game.MovePointer(point);
            return Task.CompletedTask;
        }

        public Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, CancellationToken token)
        {
            if (game.DragFailuresRemaining > 0)
            {
                game.DragFailuresRemaining--;
                throw new ObservationInvalidatedException(expiredBeforeInput: true);
            }
            if (game.Screen == "detail" && game.PointerInsideDetail && !game.OneScreenDetail)
            {
                // 从下往上拖 = 内容下翻；从上往下拖 = 内容上翻（复刻图志拖动翻页手势）。
                game.DetailScroll = from.Y > to.Y ? 1 : 0;
            }
            game.DragCalls++;
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    /// <summary>模拟真实输入层的帧新鲜度校验：点击/滚轮只接受最近一次 CaptureAsync 返回的帧，否则抛「画面过期」。</summary>
    private sealed class StrictFreshnessSession(IGachaGameSession inner) : IGachaGameSession
    {
        private long _latestId = -1;
        public bool IsForeground => inner.IsForeground;
        public async Task<FrameSnapshot> CaptureAsync(CancellationToken token)
        {
            var frame = await inner.CaptureAsync(token).ConfigureAwait(false);
            _latestId = frame.Id;
            return frame;
        }
        public Task ActivateAsync(CancellationToken token) => inner.ActivateAsync(token);
        public Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
        {
            if (frame.Id != _latestId) throw new InvalidOperationException("行动前画面过期，需要重新观察。");
            return inner.ClickAsync(frame, point, token);
        }
        public Task PressKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
        {
            if (frame.Id != _latestId) throw new InvalidOperationException("行动前画面过期，需要重新观察。");
            return inner.PressKeyAsync(frame, key, token);
        }
        public Task MovePointerAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
        {
            if (frame.Id != _latestId) throw new InvalidOperationException("行动前画面过期，需要重新观察。");
            return inner.MovePointerAsync(frame, point, token);
        }
        public Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, CancellationToken token)
        {
            if (frame.Id != _latestId) throw new InvalidOperationException("行动前画面过期，需要重新观察。");
            return inner.DragAsync(frame, from, to, token);
        }
        public void Dispose() => inner.Dispose();
    }

    /// <summary>详情页滚到底部时的 OCR：只露出四星卡 + 底部「详情说明」，顶部标题/五星已卷出；攀高的幼崽是新出现的第 4 张。</summary>
    private static List<GachaOcrItem> ProbabilityItemsBottom() =>
    [
        OcrItem(536.7, 300, 78.4, 12.4, "占四星出率的50%", 0.99),
        OcrItem(437.2, 361, 51.75, 17.25, "庭有时雨", 1.0),
        OcrItem(1060.5, 361, 75.75, 16.5, "汁石就是力量", 1.0),
        OcrItem(437.2, 470, 51.75, 17.25, "攀高的幼崽", 1.0),
        OcrItem(300, 545, 40, 12, "详情说明", 0.95),
    ];

    /// <summary>
    /// 概率说明页（观测详情 · 查看详情页签）的 OCR 结果：数值取自 2026-12-20 实拍 2560×1440 整帧（面板 279,307,1990,761）
    /// 的局部 OCR 行框 × 0.75 换算到 1920×1080，包括标题/页签/池名/概率提升对象/两条出率分类行/3 张 UP 卡名字。
    /// </summary>
    private static List<GachaOcrItem> ProbabilityItems(string poolName = "一刃入鞘") =>
    [
        OcrItem(345, 273, 48.75, 17.25, "概率说明", 1.0),
        OcrItem(776.7, 290.3, 48.4, 16.5, "查看详情", 1.0),
        OcrItem(1142.3, 289.9, 49.5, 18.4, "历史记录", 1.0),
        OcrItem(394.5, 344.7, 51.75, 13.9, "+" + poolName, 0.95),
        OcrItem(438.8, 390.4, 64.5, 13.9, "概率提升对象", 1.0),
        OcrItem(500.7, 444, 121.9, 12.75, "占五星出率的100%", 1.0),
        OcrItem(436.5, 504, 51.75, 17.25, "斩尽妖影", 1.0),
        OcrItem(536.7, 620.7, 78.4, 12.4, "占四星出率的50%", 1.0),
        OcrItem(437.2, 681, 51.75, 17.25, "庭有时雨", 1.0),
        OcrItem(1060.5, 681, 75.75, 16.5, "汁石就是力量", 1.0),
    ];

    private sealed class FakeSceneOcr(FakeGame game) : IGachaOcrEngine
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<GachaOcrItem>> ReadAsync(FrameSnapshot frame, PixelRegion region, int scale,
            OcrPreprocessing preprocessing, CancellationToken token)
        {
            Calls++;
            var scene = game.SceneOf(frame.Id);
            if (scene is null) return Task.FromResult<IReadOnlyList<GachaOcrItem>>([]);
            if (scene.Screen == "gacha")
            {
                // 左下角操作区「观测详情」按钮
                if (region.Y >= frame.Height * 0.80 && region.X == 0 && region.Width <= frame.Width * 0.45 && region.Height <= frame.Height * 0.25)
                    return Task.FromResult<IReadOnlyList<GachaOcrItem>>(
                        [OcrItem(frame.Width * 0.129, frame.Height * 0.936, 46, 13, "观测详情", 0.99)]);
                // 右侧卡池信息栏：大标题 + 类别徽标 + 时间说明行（常驻池无倒计时行 → 判定为非限定）
                if (region.X >= frame.Width * 0.78 && region.Y <= frame.Height * 0.10)
                {
                    var items = new List<GachaOcrItem>
                    {
                        OcrItem(frame.Width * 0.906, frame.Height * 0.186, 110, 37, game.BannerName, 0.99),
                        OcrItem(frame.Width * 0.914, frame.Height * 0.245, 40, 12, game.BannerCategory, 0.99),
                    };
                    if (game.CurrentLimited)
                        items.Add(OcrItem(frame.Width * 0.94, frame.Height * 0.310, 60, 11, "15天14小时", 0.98));
                    return Task.FromResult<IReadOnlyList<GachaOcrItem>>(items);
                }
                return Task.FromResult<IReadOnlyList<GachaOcrItem>>([]);
            }
            if (scene.Screen == "detail")
            {
                // 概率说明整页（GachaProbabilityReader 用 FindPanel 的面板区域做 OCR）：
                // 数值取自 2560×1440 实拍帧按 0.75 换算到 1920×1080（含池名、概率提升对象、两条出率分类行与 3 张 UP 卡名字）。
                if (region.X <= StagePanel.X + 30 && region.Y <= StagePanel.Y + 30
                    && region.Width >= StagePanel.Width - 60 && region.Height >= StagePanel.Height - 60)
                {
                    // 一屏完整页：标题 + 全部 UP + 底部「详情说明」同时可见（复刻真机 2026-12-20 21:05 截图）。
                    if (game.OneScreenDetail)
                    {
                        var one = ProbabilityItems(game.BannerName);
                        one.Add(OcrItem(300, 545, 40, 12, "详情说明", 0.95));
                        return Task.FromResult<IReadOnlyList<GachaOcrItem>>(one);
                    }
                    return Task.FromResult<IReadOnlyList<GachaOcrItem>>(
                        game.DetailScroll == 1 ? ProbabilityItemsBottom() : ProbabilityItems(game.BannerName));
                }
                // 观测详情（概率说明）页顶部页签
                if (region.X >= frame.Width * 0.30 && region.Y <= frame.Height * 0.15 && region.Width >= frame.Width * 0.40)
                    return Task.FromResult<IReadOnlyList<GachaOcrItem>>(
                    [
                        OcrItem(frame.Width * 0.45, frame.Height * 0.265, 40, 11, "概率说明", 0.98),
                        OcrItem(frame.Width * 0.61, frame.Height * 0.265, 40, 11, "历史记录", 0.98),
                    ]);
                // 面板底部区域（DetailFooterVisibleAsync 用，条带 = panel.Y + 0.72×panel.Height 起）：
                // 滚到底部时露出「详情说明」→ 判定读完整页；一屏完整页从一开始就可见。
                if ((game.DetailScroll == 1 || game.OneScreenDetail)
                    && region.Y >= StagePanel.Y + StagePanel.Height * 0.7 && region.Width >= StagePanel.Width * 0.5)
                    return Task.FromResult<IReadOnlyList<GachaOcrItem>>(
                        [OcrItem(300, region.Y + region.Height * 0.5, 40, 12, "详情说明", 0.95)]);
                // 面板正文：概率说明文字（无表头、无时间列、无页码）；带一行右列的「活动时间」也不能被当成表格
                if (region.Y >= frame.Height * 0.20 && region.Width >= StagePanel.Width * 0.5)
                    return Task.FromResult<IReadOnlyList<GachaOcrItem>>(
                    [
                        OcrItem(StagePanel.X + StagePanel.Width * 0.45, StagePanel.Y + StagePanel.Height * 0.30, 60, 10, "概率说明", 0.97),
                        OcrItem(StagePanel.X + StagePanel.Width * 0.50, StagePanel.Y + StagePanel.Height * 0.45, 110, 10, "四星及以上内容 概率 12.000%", 0.95),
                        OcrItem(StagePanel.X + StagePanel.Width * 0.50, StagePanel.Y + StagePanel.Height * 0.60, 100, 10, "指定灵子出现概率提升", 0.95),
                        OcrItem(StagePanel.X + StagePanel.Width * 0.78, StagePanel.Y + StagePanel.Height * 0.75, 80, 10, "2026/12/17 06:00", 0.92),
                    ]);
                return Task.FromResult<IReadOnlyList<GachaOcrItem>>([]);
            }
            if (scene.Screen != "history") return Task.FromResult<IReadOnlyList<GachaOcrItem>>([]);
            if (region.Y >= frame.Height * 0.80 && region.Width <= frame.Width * 0.45)
            {
                if (scene.UidText.Length == 0) return Task.FromResult<IReadOnlyList<GachaOcrItem>>([]);
                IReadOnlyList<GachaOcrItem> uid = [OcrItem(region.X + 40, region.Y + region.Height * 0.5, 120, 12, scene.UidText, 0.96)];
                return Task.FromResult(uid);
            }
            if (region.Height >= frame.Height * 0.35 && region.Width <= StagePanel.Width * 0.25)
            {
                var items = new List<GachaOcrItem>();
                for (var idx = 0; idx < GachaCategories.All.Count; idx++)
                {
                    var cy = StagePanel.Y + (0.256 + idx * 0.099) * StagePanel.Height;
                    items.Add(OcrItem(StagePanel.X + 0.09 * StagePanel.Width, cy, 46, 9, GachaCategories.All[idx], 0.92));
                }
                return Task.FromResult<IReadOnlyList<GachaOcrItem>>(items);
            }
            if (region.Width >= frame.Width * 0.30)
                return Task.FromResult<IReadOnlyList<GachaOcrItem>>(scene.Items);
            return Task.FromResult<IReadOnlyList<GachaOcrItem>>([]);
        }

        public Task<string> ReadLineAsync(FrameSnapshot frame, PixelRegion region, int scale,
            OcrPreprocessing preprocessing, CancellationToken token)
        {
            Calls++;
            var scene = game.SceneOf(frame.Id);
            if (scene is null) return Task.FromResult("");
            var relX = (region.X + region.Width / 2.0 - StagePanel.X) / StagePanel.Width;
            var relY = (region.Y - StagePanel.Y) / (double)StagePanel.Height;
            if (relY > 0.75 && region.Height < StagePanel.Height * 0.25)
            {
                if (scene.Page.Current is { } current && scene.Page.Total is { } total)
                    return Task.FromResult(relX < 0.567 ? current.ToString(CultureInfo.InvariantCulture)
                        : total.ToString(CultureInfo.InvariantCulture));
                return Task.FromResult("");
            }
            return Task.FromResult("");
        }

        public void Dispose() { }
    }

    private sealed class CaptureProgress : IProgress<string>
    {
        public List<string> Messages { get; } = [];
        public void Report(string value)
        {
            lock (Messages) Messages.Add(value);
        }
    }

    private static GachaWalkerOptions FastWalkerOptions() => new()
    {
        PageDelay = TimeSpan.FromMilliseconds(1),
        SwitchDelay = TimeSpan.FromMilliseconds(1),
        PanelTimeout = TimeSpan.FromMilliseconds(120),
    };

    private static GachaNavigatorOptions FastNavOptions(int maxSteps = 16) => new()
    {
        StepDelay = TimeSpan.Zero,
        KeyDelay = TimeSpan.Zero,
        ScreenWait = TimeSpan.FromMilliseconds(300),
        PanelWait = TimeSpan.FromMilliseconds(150),
        PollInterval = TimeSpan.FromMilliseconds(20),
        MaxSteps = maxSteps,
        // 既有导航用例只验证切到历史记录的按键路径；多池遍历由专门的用例打开（ScanSecondBanner = true）。
        ScanSecondBanner = false,
    };

    private static FakeGame BuildFullGame(string uid = "UID:123456789")
    {
        var game = new FakeGame { UidText = uid };
        var jd = new DateTime(2026, 11, 28, 3, 0, 0, DateTimeKind.Unspecified);
        var xd = MakeRecordPage("桃笺为契", jd, 0, 5, 1, 2);
        var xd2 = MakeRecordPage("桃笺为契", jd.AddMinutes(-5), 5, 2, 2, 2);
        game.Pools["弦定观测"] = [xd, xd2];
        var jdBase = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Unspecified);
        game.Pools["羁点观测"] = [MakeRecordPage("绯影入怀", jdBase, 1, 4, 1, 1)];
        game.Pools["新手观测"] = [MakeRecordPage("始源观测", jdBase.AddHours(-1), 2, 2, 1, 1)];
        game.Pools["角色常驻"] = [MakeRecordPage("恒常观测", jdBase.AddHours(-2), 3, 5, 1, 1)];
        game.Pools["灵子常驻"] = [MakeRecordPage("恒序观测", jdBase.AddHours(-3), 4, 3, 1, 1)];
        return game;
    }

    // ---------------- OCR 文本 / 词典 / 布局 / 解析 / 采集测试 ----------------

    private static void TestOcr(GachaMappings mappings)
    {
        TestOcrText(mappings);
        TestOcrLayout();
        TestOcrParser(mappings).GetAwaiter().GetResult();
        TestOcrWalker().GetAwaiter().GetResult();
        TestOcrCollector(mappings).GetAwaiter().GetResult();
        TestOcrNavigation().GetAwaiter().GetResult();
        TestDetailFlow().GetAwaiter().GetResult();
    }

    // ---------------- 查看详情页多帧读取 / 去重 / 角色图标 / 左侧卡池分带 ----------------

    private static async Task TestDetailFlow()
    {
        // D0：端到端验证「滚动到详情说明读全 4 张 UP」——复现 474 实拍下半页的攀高的幼崽。
        {
            var game = BuildFullGame();
            game.Screen = "detail";
            game.DetailScroll = 0;
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var logs = new List<string>();
            var full = await GachaDetailScanner.ScanAsync(session, ocr, game.Capture(), s => logs.Add(s), CancellationToken.None,
                new GachaDetailScanner.Options { ScrollDelayMs = 1 });
            Check(full is not null && full.Entries.Count == 4 && full.DetailFooterVisible
                  && full.Entries.Select(e => e.Name).Contains("攀高的幼崽"),
                $"滚动到详情说明读全 4 张 UP：entries={string.Join("/", full?.Entries.Select(e => e.Name) ?? [])} footer={full?.DetailFooterVisible} logs={string.Join(" | ", logs)}");
        }
        // D1：滚动前后两帧按角色名去重；「详情说明」出现后视为读完整页。
        var card = new PixelRegion(400, 600, 750, 137);
        var page1 = new GachaProbabilityReading("一刃入鞘", [new GachaUpEntry("斩尽妖影", 5, "100%", card)], false);
        var page2 = new GachaProbabilityReading("一刃入鞘",
            [new GachaUpEntry("斩尽妖影", 5, "100%", card), new GachaUpEntry("庭有时雨", 4, "50%", card)], true);
        var merged = GachaProbabilityReader.Merge([page1, page2]);
        Check(merged.PoolName == "一刃入鞘" && merged.Entries.Count == 2 && merged.DetailFooterVisible,
            $"查看详情跨帧合并去重 + 详情说明：pool={merged.PoolName} entries={merged.Entries.Count} footer={merged.DetailFooterVisible}");
        Check(GachaProbabilityReader.HasDetailFooter([OcrItem(200, 900, 60, 18, "详情说明", 0.99)])
              && !GachaProbabilityReader.HasDetailFooter([OcrItem(200, 500, 90, 18, "概率提升对象", 0.99)]),
            "只有露出「详情说明」才算读完整页");

        // 滚动到下半页：顶部标题与「概率提升对象」已被卷走，仍要读出所有四星角色并识别底部「详情说明」。
        var scrollPanel = new PixelRegion(209, 230, 1492, 571);
        List<GachaOcrItem> scrolled =
        [
            OcrItem(700, 300, 100, 9, "1占四星出率的50%", 0.99),
            OcrItem(520, 400, 60, 17, "庭有时雨", 0.99),
            OcrItem(1250, 400, 75, 17, "汁石就是力量", 0.99),
            OcrItem(520, 570, 60, 17, "攀高的幼崽", 0.99),
            OcrItem(300, 770, 40, 12, "详情说明", 0.95),
        ];
        var lower = GachaProbabilityReader.Interpret(FrameOf(new byte[FrameW * FrameH * 4], 9000), scrollPanel, scrolled, requireTitle: false);
        Check(lower is not null && lower.Entries.Count == 3 && lower.DetailFooterVisible
              && lower.Entries.All(e => e.Stars == 4) && lower.Entries.Select(e => e.Name).Contains("攀高的幼崽"),
            $"滚动后无标题仍读出下半页：entries={string.Join("/", lower?.Entries.Select(e => e.Name) ?? [])} footer={lower?.DetailFooterVisible}");
        Check(GachaProbabilityReader.Interpret(FrameOf(new byte[FrameW * FrameH * 4], 9003), scrollPanel, scrolled) is null,
            "首帧没有标题时不误判成概率说明页");

        // D2：角色图标 = 卡片右侧人像的方形区域（卡片 750×137 → 137×137），每个角色单独落盘。
        var avatarRoot = Path.Combine(Path.GetTempPath(), "gacha-avatar-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new GachaStore(avatarRoot);
            var frame = FrameOf(new byte[FrameW * FrameH * 4], 9001);
            var avatar = store.SaveBannerAvatar("斩尽妖影", frame, new PixelRegion(100, 200, 750, 137));
            var path = Path.Combine(store.AvatarsDirectory, avatar);
            var bytes = File.ReadAllBytes(path);
            var pngW = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            var pngH = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            Check(pngW == 274 && pngH == 137, $"角色头像为 2:1 人像横幅裁切（完整缩放可看到脸和身体）：{pngW}×{pngH} {path}");
        }
        finally { try { Directory.Delete(avatarRoot, true); } catch (IOException) { } }

        // D3：左侧卡池列表按亮度分带找缩略图中心（实拍 1920×1080：约 257 / 412 / 582 / 742）。
        var side = new byte[FrameW * FrameH * 4];
        Fill(side, 10, 200, 80, 315, 200, 200, 200);
        Fill(side, 10, 350, 80, 470, 200, 200, 200);
        var rows = GachaPoolSwitcher.DetectBannerRows(FrameOf(side, 9002));
        Check(rows.Count == 2 && Math.Abs(rows[0] - 257) <= 3 && Math.Abs(rows[1] - 410) <= 3,
            $"左侧卡池缩略图亮度分带：{string.Join("/", rows.Select(r => r.ToString("0")))}");

        // 实拍误检复现：一张海报被暗装饰切成两段（间隙 <2%H）→ 合并成 1 个缩略图，不能数出 2 个。
        var split = new byte[FrameW * FrameH * 4];
        Fill(split, 10, 200, 80, 265, 200, 200, 200);
        Fill(split, 10, 272, 80, 315, 200, 200, 200);   // 与上一段间隔 7px < 2%H(21.6px)
        Fill(split, 10, 350, 80, 470, 200, 200, 200);
        var splitRows = GachaPoolSwitcher.DetectBannerRows(FrameOf(split, 9003));
        Check(splitRows.Count == 2 && Math.Abs(splitRows[0] - 257) <= 6 && Math.Abs(splitRows[1] - 410) <= 3,
            $"海报内暗装饰切段合并：{string.Join("/", splitRows.Select(r => r.ToString("0")))}");
        await Task.CompletedTask;
    }

    // ---------------- 自动导航 + 卡池名/图标自动读取测试 ----------------

    private static async Task TestOcrNavigation()
    {
        // B1：右侧信息栏 OCR 结果 → 卡池名/类别/图标区域（数值取自 1920×1080 实机截图实测：
        //     标题「一刃入鞘」盒 237×73，徽标「羁点观测」盒 79×23，时间行「15天14小时」盒 95×21）
        {
            var frame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.Now, FrameW, FrameH, 0, 0, new byte[FrameW * FrameH * 4]);
            List<GachaOcrItem> items =
            [
                OcrItem(1737, 201, 118.75, 36.75, "一刃入鞘", 0.99),
                OcrItem(1773, 264, 39.5, 11.5, "羁点观测", 0.99),
                OcrItem(1790, 320, 47.5, 10.5, "15天14小时", 0.99),
                OcrItem(1706, 356, 144.25, 11.5, "4次观测必定获得四星及以上内容", 0.99),
                OcrItem(1753, 386, 97.25, 11.5, "指定灵子出现概率提升", 0.99),
            ];
            var reading = GachaBannerReader.Interpret(frame, items);
            Check(reading is not null && reading.Name == "一刃入鞘" && reading.Category == "羁点观测" && reading.IsLimited,
                $"卡池读取（实机数值）：name={reading?.Name} category={reading?.Category} limited={reading?.IsLimited}");
            Check(reading is not null && reading.IconRegion.X == (int)(FrameW * 0.812) && reading.IconRegion.Y == (int)(FrameH * 0.390)
                  && reading.IconRegion.Width > 200 && reading.IconRegion.Height > 60 && reading.IconRegion.Y + reading.IconRegion.Height <= FrameH,
                $"卡池图标截图区域：{reading?.IconRegion}");
            // 倒计时 → 限定；常驻类别/无倒计时 → 非限定（恒序/恒常没有倒计时）。
            Check(GachaBannerReader.IsCountdownText("15天10小时") && GachaBannerReader.IsCountdownText("23小时")
                  && !GachaBannerReader.IsCountdownText("2026-12-03 19:38") && !GachaBannerReader.IsCountdownText("羁点观测"),
                "倒计时文本识别：15天10小时/23小时算限定，时间点与类别徽标不算");
        }
        // B2：常驻池标题「始源观测」不能被误当类别徽标；类别徽标取小字行「角色常驻」
        {
            var frame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.Now, FrameW, FrameH, 0, 0, new byte[FrameW * FrameH * 4]);
            List<GachaOcrItem> items =
            [
                OcrItem(1737, 201, 118, 37, "始源观测", 0.99),
                OcrItem(1770, 264, 40, 11, "角色常驻", 0.99),
                OcrItem(1750, 320, 95, 11, "剩余 10天12小时", 0.98),
            ];
            var reading = GachaBannerReader.Interpret(frame, items);
            Check(reading is not null && reading.Name == "始源观测" && reading.Category == "角色常驻" && !reading.IsLimited,
                $"常驻池标题/徽标区分、类别优先于倒计时：name={reading?.Name} category={reading?.Category} limited={reading?.IsLimited}");
        }
        // B3：只有小字说明行、没有大标题 → 不误读为卡池名
        {
            var frame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.Now, FrameW, FrameH, 0, 0, new byte[FrameW * FrameH * 4]);
            List<GachaOcrItem> items =
            [
                OcrItem(1773, 264, 39.5, 12, "羁点观测", 0.99),
                OcrItem(1790, 320, 47.5, 11, "15天14小时", 0.99),
                OcrItem(1710, 85, 70, 12, "观测详情", 0.98),
            ];
            Check(GachaBannerReader.Interpret(frame, items) is null, "无大标题时不误读卡池名");
        }
        // B4：被 OCR 拆开的标题拼回；装饰括号被去掉
        {
            var frame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.Now, FrameW, FrameH, 0, 0, new byte[FrameW * FrameH * 4]);
            List<GachaOcrItem> items =
            [
                OcrItem(1680, 200, 45, 36, "「朧月", 0.96),
                OcrItem(1790, 200, 45, 36, "綺影」", 0.96),
                OcrItem(1773, 264, 40, 11, "弦定观测", 0.99),
            ];
            var reading = GachaBannerReader.Interpret(frame, items);
            Check(reading is not null && reading.Name == "朧月綺影" && reading.Category == "弦定观测",
                $"拆分标题拼接：name={reading?.Name} category={reading?.Category}");
        }
        // B5：动态登记新卡池名（不修改 mappings.json）：OCR 误读「一刀入鞘」可被纠错到新池名并反推分类
        {
            var fresh = GachaMappings.Load();
            Check(fresh.CategoryForPoolName("一刃入鞘") is null && fresh.FixPoolName("一刀入鞘") != "一刃入鞘",
                "登记前：新池名不在静态 mappings 中");
            Check(fresh.RegisterPool("一刃入鞘", "羁点观测"), "RegisterPool 接受合法池名与分类");
            Check(fresh.CategoryForPoolName("一刃入鞘") == "羁点观测" && fresh.FixPoolName("一刀入鞘") == "一刃入鞘"
                  && fresh.PoolNames.Contains("一刃入鞘") && fresh.PoolForCategory("羁点观测") == "绯影入怀",
                $"登记后：分类={fresh.CategoryForPoolName("一刃入鞘")} 纠错={fresh.FixPoolName("一刀入鞘")} 静态池保序={fresh.PoolForCategory("羁点观测")}");
            Check(!fresh.RegisterPool("新池名", "不存在分类") && !fresh.RegisterPool("桃笺为契", "羁点观测")
                  && fresh.CategoryForPoolName("桃笺为契") == "弦定观测",
                "非法分类 / 与静态表冲突的池名被拒绝");
        }
        // B6：左侧列表选中项缩略图定位（实机 2560×1440 → 1920 参考帧实测：标题「刀入鞘」盒 x 177..297、中心 y 312.6，
        //     缩略图 x 9..184、y 253..358）——按左侧标题 OCR 结果自适应，选中项换位置也能定位
        {
            var frame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.Now, FrameW, FrameH, 0, 0, new byte[FrameW * FrameH * 4]);
            List<GachaOcrItem> items =
            [
                OcrItem(85, 47, 40, 22, "观测", 0.99),
                OcrItem(237, 313, 60, 21, "刀入鞘", 0.88), // OCR 漏了首字「一」
            ];
            var icon = GachaBannerReader.LocateIconFromItems(frame, "一刃入鞘", items);
            var okX = icon is { } r1 && r1.X >= 6 && r1.X <= 10 && Math.Abs(r1.X + r1.Width - 175) <= 3;
            var okY = icon is { } r2 && Math.Abs(r2.Y - 253) <= 2 && Math.Abs(r2.Y + r2.Height - 358) <= 2;
            Check(icon is not null && okX && okY, $"左侧选中卡池缩略图定位：{icon}");
            Check(GachaBannerReader.LocateIconFromItems(frame, "一刃入鞘", [OcrItem(85, 47, 40, 22, "观测", 0.99)]) is null,
                "左侧没有匹配的池名标题时不乱截");
        }

        var temp = Path.Combine(Path.GetTempPath(), "gacha-nav-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            // N1：从大世界（ESC 菜单层）开始 → Esc+F3 打开观测 → 读卡池名+截图 → 观测详情 → 历史记录 → 完整采集
            {
                var game = BuildFullGame();
                game.Screen = "world";
                var jdBase = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Unspecified);
                game.Pools["羁点观测"] = [MakeRecordPage("一刀入鞘", jdBase, 1, 4, 1, 1)]; // OCR 误读，应被新池名纠错
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n1"));
                var mappings = GachaMappings.Load();
                var progress = new CaptureProgress();
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", progress, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), navigatorOptions: FastNavOptions());
                Check(outcome.Uid == "123456789" && outcome.Added == 21 && outcome.Valid == 21 && outcome.CompletePools.Count == 5,
                    $"从大世界自动导航后完整采集：added={outcome.Added} complete={outcome.CompletePools.Count} screen={game.Screen}");
                Check(game.Screen == "history"
                      && game.Keys.SequenceEqual([GameKey.Escape, GameKey.Gacha, GameKey.Escape, GameKey.Gacha])
                      && game.Clicks.Any(c => c.X <= FrameW * 0.30 && c.Y >= FrameH * 0.84)
                      && game.Clicks.Any(c => c.X >= FrameW * 0.38 && c.X <= FrameW * 0.82 && c.Y >= FrameH * 0.18 && c.Y <= FrameH * 0.42),
                    $"大世界起手用原生导航（Esc+F3 打开观测）再点观测详情/历史记录：keys=[{string.Join(",", game.Keys)}] clicks={game.Clicks.Count}");
                Check(outcome.BannerName == "一刃入鞘" && outcome.BannerCategory == "羁点观测",
                    $"采集结果带出当前卡池：{outcome.BannerName}/{outcome.BannerCategory}");
                Check(mappings.CategoryForPoolName("一刃入鞘") == "羁点观测" && mappings.FixPoolName("一刀入鞘") == "一刃入鞘",
                    "采集过程中已把新卡池登记进映射表");
                var jd = store.Load("123456789").Records.Where(r => r.PoolCategory == "羁点观测").ToList();
                Check(jd.Count == 4 && jd.All(r => r.PoolName == "一刃入鞘"),
                    $"历史表格里的误读池名「一刀入鞘」被纠错为新池名：{string.Join("/", jd.Select(r => r.PoolName).Distinct())}");
                var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
                var entry = catalog.Pools.FirstOrDefault();
                Check(entry is not null && entry.Name == "一刃入鞘" && entry.Category == "羁点观测" && entry.Icon.Length > 0,
                    $"卡池目录已落盘：{entry?.Name}/{entry?.Category}/{entry?.Icon}/{entry?.Updated}");
                var iconPath = Path.Combine(store.BannerIconsDirectory, entry?.Icon ?? "");
                var iconBytes = File.Exists(iconPath) ? File.ReadAllBytes(iconPath) : [];
                Check(iconBytes.Length > 100 && iconBytes[0] == 0x89 && iconBytes[1] == 0x50 && iconBytes[2] == 0x4E && iconBytes[3] == 0x47,
                    $"卡池截图图标 PNG 已保存：{iconBytes.Length} 字节");
                Check(progress.Messages.Any(m => m.Contains("自动打开")), "进度提示包含自动导航");
            }
            // N2：已在观测主界面 → 无需按键（不按 F3 / Esc）：先按位置遍历缩略图（当前池=第一个缩略图，
            // 概率说明由遍历读取落盘），再点击观测详情 → 历史记录
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.BannerName = "朧月綺影";
                game.BannerCategory = "弦定观测";
                game.SidebarBanners.Add(("朧月綺影", "弦定观测", true));
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n2"));
                var mappings = GachaMappings.Load();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), navigatorOptions: fastNav);
                Check(outcome.Added == 21 && game.Screen == "history" && game.Keys.Count == 1,
                    $"已在观测主界面：遍历（含访问后回主界面的 ESC）后导航历史记录：added={outcome.Added} keys={game.Keys.Count}");
                Check(outcome.BannerName == "朧月綺影" && outcome.BannerCategory == "弦定观测"
                      && mappings.FixPoolName("胧月绮影") != "" && GachaBannerCatalog.Load(store.PoolCatalogPath).Pools.Any(p => p.Name == "朧月綺影"),
                    $"第二个新卡池也被读取并落盘：{outcome.BannerName}/{outcome.BannerCategory}");
            }
            // N3：起点已在观测详情（概率说明）页 → 第一步先 ESC 退回观测主界面（退出初始化路径），
            //     再按位置遍历缩略图：第一个（当前池）也正常点击读取，不再被「预读标记 visited」跳过
            //     （旧流程在这里预读当前池导致真机 23:12「又跳过第一个」）；
            //     类别由遍历途中信息栏徽标绑定，不再出现「待确认」。
            {
                var game = BuildFullGame();
                game.Screen = "detail";
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                game.SidebarBanners.Add(("恒序观测", "灵子常驻", false));
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n3"));
                var mappings = GachaMappings.Load();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), navigatorOptions: fastNav);
                var entry = GachaBannerCatalog.Load(store.PoolCatalogPath).Find("一刃入鞘");
                // 起点详情页 → ESC 回主界面（1 次）；限定池「一刃入鞘」进详情读完 → ESC 回主界面（1 次）；
                // 常驻池「恒序观测」在主界面信息栏即判定常驻跳过（不进详情，不按 ESC）。
                Check(outcome.Added == 21 && game.Keys.SequenceEqual([GameKey.Escape, GameKey.Escape])
                      && entry is not null && entry.Category == "羁点观测"
                      && entry.Up5.Count == 1 && entry.Up4.Count == 3 && outcome.ProbabilitySummary.Contains("斩尽妖影"),
                    $"概率说明页起点先退主界面再按位置遍历（第一个缩略图正常读取）：added={outcome.Added} keys=[{string.Join(",", game.Keys)}] category={entry?.Category} up5={entry?.Up5.Count} up4={entry?.Up4.Count}");
                var standard = GachaBannerCatalog.Load(store.PoolCatalogPath).Find("恒序观测");
                Check(standard is null || (standard.Up5.Count == 0 && standard.Up4.Count == 0),
                    $"常驻池不落盘 UP 名单（目录条目只含池名/类别/图标）：up5={standard?.Up5.Count ?? 0} up4={standard?.Up4.Count ?? 0}");
            }
            // N3b：起点详情页显示的是常驻池「恒序观测」（无倒计时）→ 先退回主界面再遍历，
            //     常驻池在遍历中读概率说明但不提取/不落盘 UP。复现线上 17:03 把「灵子常驻观测规则说明」当成 UP 角色落盘的错误。
            {
                var game = BuildFullGame();
                game.Screen = "detail";
                game.BannerName = "恒序观测";
                game.SidebarBanners.Add(("恒序观测", "灵子常驻", false));
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n3b"));
                var mappings = GachaMappings.Load();
                var logs = new List<string>();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => logs.Add(s), navigatorOptions: fastNav);
                var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
                var standardB = catalog.Find("恒序观测");
                Check((standardB is null || (standardB.Up5.Count == 0 && standardB.Up4.Count == 0))
                      && outcome.ProbabilitySummary.Length == 0 && outcome.Added == 21
                      && logs.Any(s => s.Contains("恒序观测") && s.Contains("常驻池")),
                    $"常驻池详情页不落盘 UP、直接历史记录：catalog UP={standardB?.Up5.Count ?? 0}/{standardB?.Up4.Count ?? 0} summary='{outcome.ProbabilitySummary}' added={outcome.Added} log={string.Join(" | ", logs.Where(s => s.Contains("常驻")))}");
                Check(GachaBannerReader.IsStandardCategory(mappings.CategoryForPoolName("恒序观测"))
                      && GachaBannerReader.IsStandardCategory(mappings.CategoryForPoolName("恒常观测"))
                      && !GachaBannerReader.IsStandardCategory(mappings.CategoryForPoolName("一刃入鞘") ?? ""),
                    "恒序/恒常反推为常驻类别，限定池不会误判");
            }
            // N3c：观测主界面侧栏有多个卡池（2 限定 + 1 常驻）→ 遍历所有限定池逐个提取，常驻池跳过，按角色名跨池去重。
            // 复现「只处理当前池 + 灵子常驻两个、其余限定池漏掉」的缺陷。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));   // 限定池 A
                game.SidebarBanners.Add(("绯影入怀", "弦定观测", true));   // 限定池 B（与 A 有相同 UP 角色名 → 头像去重）
                game.SidebarBanners.Add(("恒序观测", "灵子常驻", false));  // 常驻池 → 跳过
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n3c"));
                var mappings = GachaMappings.Load();
                var logs = new List<string>();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true; // 打开多池遍历
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => logs.Add(s), navigatorOptions: fastNav);
                var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
                var poolA = catalog.Find("一刃入鞘");
                var poolB = catalog.Find("绯影入怀");
                var standardC = catalog.Find("恒序观测");
                Check(poolA is not null && poolA.Up5.Count == 1 && poolA.Up4.Count == 3
                      && poolB is not null && poolB.Up5.Count == 1 && poolB.Up4.Count == 3
                      && (standardC is null || (standardC.Up5.Count == 0 && standardC.Up4.Count == 0)),
                    $"多池遍历：一刃入鞘 UP={poolA?.Up5.Count}/{poolA?.Up4.Count} 绯影入怀 UP={poolB?.Up5.Count}/{poolB?.Up4.Count} 常驻池 UP 落盘={standardC?.Up5.Count ?? 0}/{standardC?.Up4.Count ?? 0}");
                // 空目录首次采集：主界面读到的类别徽标必须落到目录里，不能因为 mappings 没注册新池名而记成「待确认」
                //（真机 2026-12-20 22:36：一刃入鞘明明读到羁点观测，最后却按待确认保存）。
                Check(poolA?.Category == "羁点观测" && poolB?.Category == "弦定观测",
                    $"空目录首次采集类别不丢：A={poolA?.Category} B={poolB?.Category}（不得为待确认）");
                Check(logs.Any(s => s.Contains("检出 3 个缩略图")) && logs.Any(s => s.Contains("恒序观测") && s.Contains("常驻")),
                    $"多池遍历日志：{string.Join(" | ", logs.Where(s => s.Contains("缩略图") || s.Contains("常驻")))}");
                Check(outcome.Added == 21, $"多池遍历后仍完成历史记录采集：added={outcome.Added}");
            }
            // N3d：点击缩略图后信息栏延迟切换（真机实测的时序缺陷）→ 等池名真正变了再判倒计时，两个限定池都要提取。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.BannerSwitchDelayFrames = 2;            // 点击后前两帧仍显示旧池名/旧倒计时
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                game.SidebarBanners.Add(("绯影入怀", "弦定观测", true));
                game.SidebarBanners.Add(("恒序观测", "灵子常驻", false));
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n3d"));
                var mappings = GachaMappings.Load();
                var logs = new List<string>();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => logs.Add(s), navigatorOptions: fastNav);
                var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
                var standardD = catalog.Find("恒序观测");
                Check(catalog.Find("一刃入鞘") is { Up4.Count: 3 } && catalog.Find("绯影入怀") is { Up4.Count: 3 }
                      && (standardD is null || (standardD.Up5.Count == 0 && standardD.Up4.Count == 0)),
                    $"延迟切换：限定池仍逐个提取（A={catalog.Find("一刃入鞘")?.Up4.Count} B={catalog.Find("绯影入怀")?.Up4.Count}），常驻池 UP 落盘={standardD?.Up5.Count ?? 0}/{standardD?.Up4.Count ?? 0}");
                Check(logs.Count(s => s.Contains("缩略图") && s.Contains("类别=") && s.Contains("倒计时=")) == 3
                      && logs.Any(s => s.Contains("恒序观测") && s.Contains("常驻池")),
                    $"逐缩略图信息栏读取日志（含常驻池跳过）：{string.Join(" | ", logs.Where(s => s.Contains("缩略图") && (s.Contains("类别=") || s.Contains("常驻池"))))}");
            }
            // N3e：滚轮输入偶发「行动前画面过期」→ 扫描器重抓帧重试后仍读全；初始界面（当前池）不再被重复点击。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                game.SidebarBanners.Add(("绯影入怀", "弦定观测", true));
                game.SidebarBanners.Add(("恒序观测", "灵子常驻", false));
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n3e"));
                var mappings = GachaMappings.Load();
                var logs = new List<string>();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => logs.Add(s), navigatorOptions: fastNav);
                var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
                Check(game.DragCalls > 0 && catalog.Find("一刃入鞘") is { Up4.Count: 3 }
                      && catalog.Find("绯影入怀") is { Up4.Count: 3 },
                    $"拖动翻页读全两个限定池：dragCalls={game.DragCalls} A={catalog.Find("一刃入鞘")?.Up4.Count} B={catalog.Find("绯影入怀")?.Up4.Count}");
                Check(game.PointerMoves >= 1 && game.PointerInsideDetail,
                    $"滚动前光标已移入详情弹窗（滚轮落在光标位置）：pointerMoves={game.PointerMoves} inside={game.PointerInsideDetail}");
                // 按位置遍历（2026-12-20 用户拍板）：所有缩略图位置都要点击，第一个（当前池）也不例外；
                // 起点不再预读当前池（旧预读会把第一个缩略图标成「重复池」跳过——真机 23:12「又跳过第一个」），
                // 侧栏三个池互不重复，本轮不应出现任何「本轮已读过概率说明」跳过。
                // 3 个位置各点击一次 + 第一个位置本来就是选中池（海报画面不变 → 补点重试一次）= 4 次侧栏点击。
                Check(game.Clicks.Count(c => c.X <= FrameW * 0.07) == 4
                      && logs.Count(s => s.Contains("本轮已读过概率说明")) == 0
                      && logs.Count(s => s.Contains("画面未变化")) == 1
                      && logs.Count(s => s.Contains("补点后海报区画面仍未变化")) == 1,
                    $"按位置遍历全部缩略图、无预读跳过（侧栏点击={game.Clicks.Count(c => c.X <= FrameW * 0.07)}，重复跳过={logs.Count(s => s.Contains("本轮已读过概率说明"))}，选中池补点重试={logs.Count(s => s.Contains("画面未变化"))}/{logs.Count(s => s.Contains("仍未变化"))}）");
            }
            // N3f：单个卡池扫描彻底失败（滚轮连续过期）→ 该池跳过但遍历继续、历史记录照常采集。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                game.SidebarBanners.Add(("绯影入怀", "弦定观测", true));
                game.SidebarBanners.Add(("恒序观测", "灵子常驻", false));
                game.DragFailuresRemaining = 100; // 所有拖动全失败
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n3f"));
                var mappings = GachaMappings.Load();
                var logs = new List<string>();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => logs.Add(s), navigatorOptions: fastNav);
                Check(outcome.Added == 21 && logs.Any(s => s.Contains("检出 3 个缩略图"))
                      && logs.Any(s => s.Contains("处理失败") && s.Contains("继续下一个卡池")),
                    $"单池滚动失败不中断遍历：added={outcome.Added} log={string.Join(" | ", logs.Where(s => s.Contains("处理失败") || s.Contains("检出")))}");
            }
            // N3h：查看详情页用手势=拖动（真机滚轮在弹窗上无效）→ 拖动翻页读全两个限定池。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                game.SidebarBanners.Add(("绯影入怀", "弦定观测", true));
                game.SidebarBanners.Add(("恒序观测", "灵子常驻", false));
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n3h"));
                var mappings = GachaMappings.Load();
                var logs = new List<string>();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => logs.Add(s), navigatorOptions: fastNav);
                var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
                Check(game.DragCalls > 0 && catalog.Find("一刃入鞘") is { Up4.Count: 3 }
                      && catalog.Find("绯影入怀") is { Up4.Count: 3 }
                      && logs.Any(s => s.Contains("详情说明=True")),
                    $"拖动翻页读全两个限定池：dragCalls={game.DragCalls} A={catalog.Find("一刃入鞘")?.Up4.Count} B={catalog.Find("绯影入怀")?.Up4.Count}");
            }
            // N3i：一屏完整页（真机 2026-12-20 21:05 胧月绮影形态：详情说明一开始就可见、页面不可滚）
            // → 必须直接读出，不触发任何翻页手势。
            {
                var game = BuildFullGame();
                game.Screen = "detail";
                game.OneScreenDetail = true;
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var logs = new List<string>();
                var reading = await GachaDetailScanner.ScanAsync(session, ocr, await session.CaptureAsync(CancellationToken.None),
                    log: s => logs.Add(s), CancellationToken.None);
                Check(reading is { Entries.Count: 3, DetailFooterVisible: true } && game.DragCalls == 0,
                    $"一屏完整页免手势直接读出：entries={reading?.Entries.Count} footer={reading?.DetailFooterVisible} dragCalls={game.DragCalls}");
            }
            // N3j：类别自愈——目录里「待确认」占位（首次同步时没读到徽标）的池，遍历途中读到类别徽标后回填。
            // 复刻真机 2026-12-20 22:20：一刃入鞘在 catalog 里永远显示「待确认」，因为「UP 已同步，跳过」路径不更新类别。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.BannerName = "绯影入怀"; // 当前池是另一个限定池，一刃入鞘作为遍历目标
                game.SidebarBanners.Add(("绯影入怀", "弦定观测", true));
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                game.SidebarBanners.Add(("恒序观测", "灵子常驻", false));
                var store = new GachaStore(Path.Combine(temp, "n3j"));
                // 预置目录：一刃入鞘 已同步 UP（卡片图文件存在）但类别是「待确认」。
                var upDir = Path.Combine(store.BannerUpDirectory, "一刃入鞘");
                Directory.CreateDirectory(upDir);
                foreach (var name in new[] { "斩尽妖影", "庭有时雨", "汁石就是力量" })
                    await File.WriteAllTextAsync(Path.Combine(upDir, name + ".png"), "stub");
                var catalog = new GachaBannerCatalog();
                catalog.Note("一刃入鞘", GachaBannerCatalog.PendingCategory, "", "2026-12-20T21:58:45+08:00");
                catalog.NoteProbability("一刃入鞘",
                    [new GachaUpInfo { Name = "斩尽妖影", Rate = "100%", Image = "一刃入鞘/斩尽妖影.png" }],
                    [new GachaUpInfo { Name = "庭有时雨", Rate = "50%", Image = "一刃入鞘/庭有时雨.png" },
                     new GachaUpInfo { Name = "汁石就是力量", Rate = "50%", Image = "一刃入鞘/汁石就是力量.png" }],
                    "2026-12-20T21:58:45+08:00");
                catalog.Save(store.PoolCatalogPath);
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var mappings = GachaMappings.Load();
                var logs = new List<string>();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => logs.Add(s), navigatorOptions: fastNav);
                var after = GachaBannerCatalog.Load(store.PoolCatalogPath).Find("一刃入鞘");
                Check(after is { Category: "羁点观测" }
                      && logs.Any(s => s.Contains("一刃入鞘") && (s.Contains("更正为「羁点观测」") || s.Contains("UP 数据已同步过")))
                      && logs.Any(s => s.Contains("已收录过（重复），停止遍历去读抽卡记录")),
                    $"遍历读到徽标后类别由待确认回填：{after?.Category}");
            }
            // N3k：死点击（真机 2026-12-20 23:12：点击缩略图后池子完全不切换）→ 每个位置海报区画面都没变化、
            //     读到的都是当前池：靠「本轮已读过概率说明」幂等跳过，不误读数据、不中断遍历与历史记录采集。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.ClickNoSwitch = true;
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                game.SidebarBanners.Add(("绯影入怀", "弦定观测", true));
                game.SidebarBanners.Add(("恒序观测", "灵子常驻", false));
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n3k"));
                var mappings = GachaMappings.Load();
                var logs = new List<string>();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => logs.Add(s), navigatorOptions: fastNav);
                var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
                Check(logs.Count(s => s.Contains("画面未变化")) == 3
                      && logs.Count(s => s.Contains("本轮已读过概率说明")) == 2
                      && catalog.Find("一刃入鞘") is not null && catalog.Find("绯影入怀") is null
                      && outcome.Added == 21,
                    $"死点击不误读不中断：未变化参考={logs.Count(s => s.Contains("画面未变化"))} 重复跳过={logs.Count(s => s.Contains("本轮已读过概率说明"))} 绯影入怀落盘={catalog.Find("绯影入怀") is not null} added={outcome.Added}");
            }
            // N3l：识别新卡池执行一次就够了（用户拍板 2026-12-21 00:46）：首个缩略图「一刃入鞘」本地已收录（UP 已同步、
            //      卡片图齐全）→ 读到概率说明即判定重复，停止遍历（排后面的新池不再读），直接去历史记录页采集抽卡记录。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.BannerName = "一刃入鞘";
                game.BannerCategory = "羁点观测";
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                game.SidebarBanners.Add(("绯影入怀", "弦定观测", true));
                var store = new GachaStore(Path.Combine(temp, "n3l"));
                var upDir = Path.Combine(store.BannerUpDirectory, "一刃入鞘");
                Directory.CreateDirectory(upDir);
                foreach (var name in new[] { "斩尽妖影", "庭有时雨", "汁石就是力量", "攀高的幼崽" })
                    await File.WriteAllTextAsync(Path.Combine(upDir, name + ".png"), "stub");
                var seed = new GachaBannerCatalog();
                seed.Note("一刃入鞘", "羁点观测", "", "2026-12-21T00:43:00+08:00");
                seed.NoteProbability("一刃入鞘",
                    [new GachaUpInfo { Name = "斩尽妖影", Rate = "100%", Image = "一刃入鞘/斩尽妖影.png" }],
                    [new GachaUpInfo { Name = "庭有时雨", Rate = "50%", Image = "一刃入鞘/庭有时雨.png" },
                     new GachaUpInfo { Name = "汁石就是力量", Rate = "50%", Image = "一刃入鞘/汁石就是力量.png" },
                     new GachaUpInfo { Name = "攀高的幼崽", Rate = "50%", Image = "一刃入鞘/攀高的幼崽.png" }],
                    "2026-12-21T00:43:00+08:00");
                seed.Save(store.PoolCatalogPath);
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var mappings = GachaMappings.Load();
                var logs = new List<string>();
                var fastNav = FastNavOptions();
                fastNav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => logs.Add(s), navigatorOptions: fastNav);
                var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
                Check(catalog.Find("绯影入怀") is null
                      && logs.Any(s => s.Contains("卡池「一刃入鞘」已收录过（重复），停止遍历去读抽卡记录"))
                      && logs.Any(s => s.Contains("检测到已收录卡池（重复），停止遍历，直接去读抽卡记录"))
                      && logs.Count(s => s.Contains("查看详情读全=True")) == 1
                      && outcome.Added == 21 && game.Screen == "history",
                    $"重复池停止遍历直接读抽卡记录（后面的新池不再读）：绯影入怀落盘={catalog.Find("绯影入怀") is not null} 详情读取次数={logs.Count(s => s.Contains("查看详情读全=True"))} added={outcome.Added} screen={game.Screen}");
            }
            // N4：无法打开观测界面 → 在限定步数内停止并给出明确原因
            {
                var game = BuildFullGame();
                game.Screen = "world";
                game.F3Enabled = false;
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n4"));
                var mappings = GachaMappings.Load();
                var message = "";
                try
                {
                    await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                        session, ocr, FastWalkerOptions(), navigatorOptions: FastNavOptions(maxSteps: 3));
                }
                catch (InvalidOperationException ex) { message = ex.Message; }
                Check(message.Contains("观测记录面板") && message.Contains("Esc+F3") && game.Keys.Count == 12,
                    $"导航失败给出步骤与原因（回主界面 3 次 Esc+F3 + 导航 3 次 Esc+F3）：keys={game.Keys.Count} {message}");
            }
            // N5：登录态已在历史记录页 → 第一步先 ESC 退回观测主界面（退出初始化路径，新流程一律先复位），
            //     再重新导航到历史记录完成采集
            {
                var game = BuildFullGame();
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n5"));
                var mappings = GachaMappings.Load();
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), navigatorOptions: FastNavOptions());
                Check(outcome.Added == 21 && game.Keys.SequenceEqual([GameKey.Escape])
                      && outcome.BannerName == "一刃入鞘" && GachaBannerCatalog.Load(store.PoolCatalogPath).Pools.Any(p => p.Name == "一刃入鞘"),
                    $"历史记录页起点先退主界面再重新导航：added={outcome.Added} keys=[{string.Join(",", game.Keys)}] banner={outcome.BannerName}");
            }
            // N6：按 F3 后观测界面经过几帧转场才出现（旧实现固定延迟只抓一帧过渡画面 → 误判未识别 → 反复 Esc+F3 死循环）→ 轮询等待后一次成功
            {
                var game = BuildFullGame();
                game.Screen = "world";
                game.KeyTransitionFrames = 4;
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n6"));
                var mappings = GachaMappings.Load();
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), navigatorOptions: FastNavOptions());
                Check(outcome.Added == 21 && game.Screen == "history" && game.Keys.SequenceEqual([GameKey.Escape, GameKey.Gacha, GameKey.Escape, GameKey.Gacha]),
                    $"F3 后转场帧识别不到观测界面时轮询等待、不重复按 Esc+F3：added={outcome.Added} keys=[{string.Join(",", game.Keys)}]");
            }
            // N7：始终打不开观测界面 → Esc+F3 有次数上限（3 次），不会一直反复进入抽卡界面
            {
                var game = BuildFullGame();
                game.Screen = "world";
                game.F3Enabled = false;
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "n7"));
                var mappings = GachaMappings.Load();
                var message = "";
                try
                {
                    await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                        session, ocr, FastWalkerOptions(), navigatorOptions: FastNavOptions(maxSteps: 16));
                }
                catch (InvalidOperationException ex) { message = ex.Message; }
                Check(message.Contains("Esc + F3") && game.Keys.Count(k => k == GameKey.Escape) == 6 && game.Keys.Count(k => k == GameKey.Gacha) == 6,
                    $"导航失败时 Esc+F3 有次数上限（回主界面 3 次 + 导航 3 次，不无限反复）：esc={game.Keys.Count(k => k == GameKey.Escape)} f3={game.Keys.Count(k => k == GameKey.Gacha)} msg={message}");
            }
            // N8：观测详情弹窗停在「概率说明」页签时也是亮色大面板（FindPanel 命中）→ 必须验证内容不是历史记录表格，
            //     继续点击「历史记录」页签，不能把概率说明文字当抽卡记录解析（线上 time_unverified 五池全 0 行的根因）
            {
                var game = BuildFullGame();
                game.Screen = "detail";
                using var ocr = new FakeSceneOcr(game);
                var detailFrame = game.Capture();
                var detailPanel = GachaPanelLayout.FindPanel(detailFrame);
                var detailIsHistory = detailPanel is { } dp
                    && await GachaPageParser.LooksLikeHistoryAsync(detailFrame, dp, ocr, CancellationToken.None);
                game.Screen = "history";
                game.CurrentCategory = GachaCategories.All[0];
                game.PageIndex = 0;
                var historyFrame = game.Capture();
                var historyPanel = GachaPanelLayout.FindPanel(historyFrame);
                var historyIsHistory = historyPanel is { } hp
                    && await GachaPageParser.LooksLikeHistoryAsync(historyFrame, hp, ocr, CancellationToken.None);
                Check(detailPanel is not null && !detailIsHistory && historyPanel is not null && historyIsHistory,
                    $"历史记录内容判定：概率说明弹窗 FindPanel={(detailPanel is null ? "null" : "hit")} 判为历史={detailIsHistory}；历史记录页判为历史={historyIsHistory}");

                using var session = new FakeGameSession(game);
                var store = new GachaStore(Path.Combine(temp, "n8"));
                var mappings = GachaMappings.Load();
                game.Screen = "detail";
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), navigatorOptions: FastNavOptions());
                Check(outcome.Added == 21 && outcome.CompletePools.Count == 5 && game.Screen == "history"
                      && game.Clicks.Any(c => c.X >= FrameW * 0.38 && c.X <= FrameW * 0.82 && c.Y >= FrameH * 0.18 && c.Y <= FrameH * 0.42),
                    $"概率说明弹窗不再当成历史记录页：改为点击历史记录页签后完整采集 added={outcome.Added} screen={game.Screen} clicks={game.Clicks.Count}");
            }
            // P1：概率说明页「概率提升对象」解析——数值取自 2560×1440 实拍帧（面板 279,307,1990,761，局部 OCR scale 1）：
            //     池名「+一刃入鞘」→ 一刃入鞘；五星「斩尽妖影」100%、四星「庭有时雨」「汁石就是力量」50%；
            //     卡片矩形实拍：斩尽妖影 (494,622)-(1244,759)、庭有时雨 (495,858)-(1245,995)、汁石就是力量 (1294,858)-(2044,995)
            {
                var frame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.Now, 2560, 1440, 0, 0, new byte[2560 * 1440 * 4]);
                var panel = new PixelRegion(279, 307, 1990, 761);
                List<GachaOcrItem> items =
                [
                    OcrItem(460, 364, 65, 23, "概率说明", 1.0),
                    OcrItem(1035.5, 387, 64.5, 22, "查看详情", 1.0),
                    OcrItem(1523, 386.5, 66, 24.5, "历史记录", 1.0),
                    OcrItem(526, 459.5, 69, 18.5, "+一刃入鞘", 0.96),
                    OcrItem(585, 520.5, 86, 18.5, "概率提升对象", 1.0),
                    OcrItem(667.5, 592, 162.5, 17, "占五星出率的100%", 1.0),
                    OcrItem(582, 672, 69, 23, "斩尽妖影", 1.0),
                    OcrItem(634.5, 713.5, 46.25, 23, "**", 0.63),
                    OcrItem(715.5, 827.5, 104.5, 16.5, "1占四星出率的50%", 0.99),
                    OcrItem(583, 908, 69, 23, "庭有时雨", 1.0),
                    OcrItem(1414, 908.25, 101, 22.25, "汁石就是力量", 1.0),
                    OcrItem(555.5, 951.5, 33.5, 19.75, "4**4", 0.66),
                ];
                var reading = GachaProbabilityReader.Interpret(frame, panel, items);
                Check(reading is not null && reading.PoolName == "一刃入鞘" && reading.Entries.Count == 3,
                    $"概率说明解析：pool={reading?.PoolName} entries={reading?.Entries.Count}");
                var up5 = reading?.Entries.Where(e => e.Stars == 5).ToList() ?? [];
                var up4 = reading?.Entries.Where(e => e.Stars == 4).ToList() ?? [];
                Check(up5.Count == 1 && up5[0].Name == "斩尽妖影" && up5[0].Rate == "100%",
                    $"五星 UP：{string.Join("/", up5.Select(e => $"{e.Name} {e.Rate}"))}");
                Check(up4.Count == 2 && up4[0].Name == "庭有时雨" && up4[1].Name == "汁石就是力量" && up4.All(e => e.Rate == "50%"),
                    $"四星 UP：{string.Join("/", up4.Select(e => $"{e.Name} {e.Rate}"))}");
                static bool Near(PixelRegion r, int x, int y, int w, int h) =>
                    Math.Abs(r.X - x) <= 2 && Math.Abs(r.Y - y) <= 2 && Math.Abs(r.Width - w) <= 2 && Math.Abs(r.Height - h) <= 2;
                Check(up5.Count == 1 && Near(up5[0].Card, 494, 622, 750, 137)
                      && up4.Count == 2 && Near(up4[0].Card, 495, 858, 750, 137) && Near(up4[1].Card, 1294, 858, 750, 137),
                    $"UP 卡片矩形（实拍 494/622、495/858、1294/858，750×137）：{up5.FirstOrDefault()?.Card} {up4.FirstOrDefault()?.Card} {up4.LastOrDefault()?.Card}");
                Check(GachaProbabilityReader.Interpret(frame, panel,
                        [OcrItem(460, 364, 65, 23, "概率说明", 1.0), OcrItem(585, 520.5, 86, 18.5, "四星及以上内容 概率 12.000%", 0.95)]) is null,
                    "只有概率说明正文、没有「概率提升对象」时不当成概率提升页");
                // 实机概率说明帧 FindPanel=null（弹窗右侧与主界面白底信息栏连成一片，亮色大块填充率 0.69）→ 比例回退区域，
                // 按实拍面板 (279,307)-(2269,1068) 换算应得 (279,307,1989,762)
                Check(GachaProbabilityReader.PanelRegion(frame) == new PixelRegion(279, 307, 1989, 762),
                    $"概率说明回退区域与实拍面板一致：{GachaProbabilityReader.PanelRegion(frame)}");
            }
            // P2：新卡池完整流程——观测主界面读到池名并登记目录 → 点「观测详情」进入概率说明页 →
            //     自动读取 UP 名单与卡片图落盘（data/gacha/banner-up/<池名>/<角色>.png + banner-catalog.json up5/up4）→ 再切历史记录采集
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.BannerName = "一刃入鞘";
                game.BannerCategory = "羁点观测";
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "p2"));
                var mappings = GachaMappings.Load();
                var p2Nav = FastNavOptions();
                p2Nav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), navigatorOptions: p2Nav);
                var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
                var entry = catalog.Find("一刃入鞘");
                Check(outcome.Added == 21 && entry is not null && entry.Up5.Count == 1 && entry.Up5[0].Name == "斩尽妖影"
                      && entry.Up5[0].Rate == "100%" && entry.Up4.Count == 3 && entry.Up4[0].Name == "庭有时雨"
                      && entry.Up4[1].Name == "汁石就是力量" && entry.Up4[2].Name == "攀高的幼崽" && entry.Up4[0].Rate == "50%",
                    $"概率说明 UP 写入卡池目录：up5={string.Join("/", entry?.Up5.Select(u => u.Name) ?? [])} up4={string.Join("/", entry?.Up4.Select(u => u.Name) ?? [])}");
                var imagesOk = entry is not null && entry.Up5.Concat(entry.Up4).All(up =>
                    up.Image.Length > 0 && File.Exists(Path.Combine(store.BannerUpDirectory, up.Image.Replace('/', Path.DirectorySeparatorChar))));
                Check(imagesOk && outcome.ProbabilitySummary.Contains("斩尽妖影") && outcome.ProbabilitySummary.Contains("汁石就是力量"),
                    $"UP 卡片图已按池保存 + 结果摘要：images={imagesOk} summary={outcome.ProbabilitySummary}");
                Check(outcome.BannerName == "一刃入鞘" && outcome.BannerCategory == "羁点观测",
                    $"新卡池名/类别仍照常登记：{outcome.BannerName}/{outcome.BannerCategory}");

                // 再次从观测主界面采集同一个已同步的池：已有 UP 数据且卡片图都在 → 跳过同步，且重新读取卡池名不会清空 UP 名单
                game.Screen = "gacha";
                game.CurrentCategory = GachaCategories.All[0];
                game.PageIndex = 0;
                game.Clicks.Clear();
                game.Keys.Clear();
                var againNav = FastNavOptions();
                againNav.ScanSecondBanner = true;
                var againLogs = new List<string>();
                var again = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), log: s => againLogs.Add(s), navigatorOptions: againNav);
                var reloaded = GachaBannerCatalog.Load(store.PoolCatalogPath).Find("一刃入鞘");
                Check(again.ProbabilitySummary.Length == 0 && reloaded is not null && reloaded.Up5.Count == 1 && reloaded.Up4.Count == 3
                      && againLogs.Any(s => s.Contains("已收录过（重复），停止遍历去读抽卡记录"))
                      && againLogs.Any(s => s.Contains("检测到已收录卡池（重复），停止遍历，直接去读抽卡记录")),
                    $"已同步池再次采集跳过 UP 同步且不丢 UP 名单、检测重复即停止遍历：summary='{again.ProbabilitySummary}' up5={reloaded?.Up5.Count} up4={reloaded?.Up4.Count}");
            }
            // P3：池名已登记但 UP 为空（上次失败只写了池名/图标）→ 必须重新走查看详情提取，不能当旧池跳过。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.BannerName = "一刃入鞘";
                game.BannerCategory = "羁点观测";
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "p3"));
                var mappings = GachaMappings.Load();
                // 预置「池名已登记、UP 为空、图标已存」——正是 16:44 那次失败留下的状态。
                var seed = new GachaBannerCatalog();
                seed.Note("一刃入鞘", "羁点观测", "一刃入鞘.png", "2026-12-20T16:44:43+08:00");
                seed.Save(store.PoolCatalogPath);
                var p3Nav = FastNavOptions();
                p3Nav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), navigatorOptions: p3Nav);
                var entry = GachaBannerCatalog.Load(store.PoolCatalogPath).Find("一刃入鞘");
                Check(outcome.ProbabilitySummary.Contains("斩尽妖影") && entry is not null && entry.Up5.Count == 1 && entry.Up4.Count == 3,
                    $"已登记但 UP 为空时重新提取查看详情：summary='{outcome.ProbabilitySummary}' up5={entry?.Up5.Count} up4={entry?.Up4.Count}");
            }
            // P4：严格帧新鲜度（模拟真实输入层只接受最近抓取帧）——新池流程不能因「行动前画面过期」被跳过。
            {
                var game = BuildFullGame();
                game.Screen = "gacha";
                game.BannerName = "一刃入鞘";
                game.BannerCategory = "羁点观测";
                game.SidebarBanners.Add(("一刃入鞘", "羁点观测", true));
                using var raw = new FakeGameSession(game);
                using var session = new StrictFreshnessSession(raw);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "p4"));
                var mappings = GachaMappings.Load();
                var p4Nav = FastNavOptions();
                p4Nav.ScanSecondBanner = true;
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions(), navigatorOptions: p4Nav);
                var entry = GachaBannerCatalog.Load(store.PoolCatalogPath).Find("一刃入鞘");
                Check(entry is not null && entry.Up5.Count == 1 && entry.Up5[0].Name == "斩尽妖影",
                    $"严格帧校验下新池 UP 仍同步成功：up5={string.Join("/", entry?.Up5.Select(u => u.Name) ?? [])}");
            }
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void TestOcrText(GachaMappings mappings)
    {
        Check(GachaOcrText.Normalize("　抽卡　时间：１／２") == "抽卡时间:1/2", "Normalize 全角转半角并去空白");
        var s1 = GachaOcrText.SplitStars("焰境之灵(3星)");
        Check(s1.Name == "焰境之灵" && s1.Stars == 3, $"SplitStars 焰境之灵(3星) → {s1.Name}/{s1.Stars}");
        var s2 = GachaOcrText.SplitStars("寒悠悠（４星）");
        Check(s2.Name == "寒悠悠" && s2.Stars == 4, $"SplitStars 全角括号 → {s2.Name}/{s2.Stars}");
        var s3 = GachaOcrText.SplitStars("涂山小玉");
        Check(s3.Name == "涂山小玉" && s3.Stars == 0, $"SplitStars 无星级后缀 → {s3.Name}/{s3.Stars}");
        var s4 = GachaOcrText.SplitStars("枫糖(4星");
        Check(s4.Name == "枫糖" && s4.Stars == 4, $"SplitStars 漏右括号 → {s4.Name}/{s4.Stars}");

        // 旧档案修复：OCR 漏右括号留下的「枫糖(4星」读档时还原为「枫糖」
        {
            var repairRoot = Path.Combine(Path.GetTempPath(), "gacha-repair-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new GachaStore(repairRoot);
                store.Save(new GachaArchive
                {
                    Uid = "1",
                    Records =
                    [
                        new GachaRecord { PoolCategory = "弦定观测", Name = "枫糖(4星", Type = "角色", Stars = 4, Time = "2026-12-03 19:38", Source = "ocr", RawName = "枫糖(4星" },
                        new GachaRecord { PoolCategory = "弦定观测", Name = "枫糖", Type = "角色", Stars = 5, Time = "2026-12-03 19:37", Source = "ocr", RawName = "枫糖(5星)" },
                    ],
                }, "1");
                var loaded = store.Load("1");
                Check(loaded.Records[0].Name == "枫糖" && loaded.Records[1].Name == "枫糖",
                    $"GachaStore.Load 修复残留星级后缀：{loaded.Records[0].Name} / {loaded.Records[1].Name}");
            }
            finally
            {
                if (Directory.Exists(repairRoot)) Directory.Delete(repairRoot, true);
            }
        }

        Check(GachaOcrText.NormalizeTime("2026-11-28 02:48") == "2026-11-28 02:48", "NormalizeTime 标准格式");
        Check(GachaOcrText.NormalizeTime("2026/11/28 02:48") == "2026-11-28 02:48", "NormalizeTime 斜杠日期");
        Check(GachaOcrText.NormalizeTime("2026.1.2 3:04") == "2026-01-02 03:04", "NormalizeTime 补零");
        Check(GachaOcrText.NormalizeTime("2026112802:48") == "2026-11-28 02:48", "NormalizeTime 紧凑日期");
        Check(GachaOcrText.NormalizeTime("2026-02-30 10:00") == "" && GachaOcrText.NormalizeTime("昨天 10:00") == "",
            "NormalizeTime 非法日期/文本返回空串");
        Check(GachaOcrText.IsValidTime("2026-11-28 02:48") && !GachaOcrText.IsValidTime("2026-11-28"), "IsValidTime 校验格式");

        Check(GachaOcrText.ReadUid("UID:123456789") == "123456789" && GachaOcrText.ReadUid("ｕｉｄ：987654321") == "987654321"
              && GachaOcrText.ReadUid("账号 123456789") == "", "ReadUid 识别全角/半角 UID，忽略无 UID 文本");
        Check(GachaOcrText.ParsePageFraction("3/12") == (3, 12) && GachaOcrText.ParsePageFraction("3／12") == (3, 12)
              && GachaOcrText.ParsePageFraction("0/5") is null && GachaOcrText.ParsePageFraction("6/5") is null
              && GachaOcrText.ParsePageFraction("abc") is null, "ParsePageFraction 合法/越界/非法");

        Check(Math.Abs(GachaOcrText.Similarity("abc", "abd") - 2.0 / 3.0) < 1e-6, "Similarity abc/abd = 0.6667");
        Check(Math.Abs(GachaOcrText.Similarity("ab", "ba") - 0.5) < 1e-6, "Similarity ab/ba = 0.5（difflib 最长匹配规则）");
        Check(Math.Abs(GachaOcrText.Similarity("焰境之灵", "岚境之灵") - 0.75) < 1e-6, "Similarity 焰境之灵/岚境之灵 = 0.75");
        Check(GachaOcrText.Similarity("", "") == 1.0 && GachaOcrText.Similarity("", "x") == 0.0, "Similarity 空串边界");

        Check(mappings.FixCategory("弦定观侧") == "弦定观测" && mappings.FixCategory("乱写") == "乱写"
              && mappings.FixCategory("弦定观测") == "弦定观测", "FixCategory 纠错阈值 0.55 且不误改");
        Check(mappings.FixPoolName("桃笺为要") == "桃笺为契" && mappings.FixPoolName("完全不沾边") == "完全不沾边",
            "FixPoolName 纠错阈值 0.5 且不误改");
        Check(mappings.ItemStars("寒悠悠") == 4 && mappings.ItemStars("魂引") == 3 && mappings.ItemStars("涂山小玉") == 5,
            "ItemStars 目录星级");

        var fix1 = mappings.FixItemName("嘟噜的自我修养x");
        Check(fix1.Name == "嘟噜的自我修养" && !fix1.Suspect, $"FixItemName 高相似唯一时纠错：{fix1.Name}/{fix1.Suspect}");
        var nearA = mappings.FixItemName("森境之灵");
        var nearB = mappings.FixItemName("焰境之灵");
        Check(nearA.Name == "森境之灵" && !nearA.Suspect && nearB.Name == "焰境之灵" && !nearB.Suspect, "FixItemName 近名各自保留");
        var typo = mappings.FixItemName("岚境之铃");
        Check(typo.Name == "岚境之铃" && typo.Suspect, $"FixItemName 低相似保持原样并标记可疑：{typo.Name}/{typo.Suspect}");
        var empty = mappings.FixItemName("");
        Check(empty.Name == "" && empty.Suspect, "FixItemName 空串标记可疑");
    }

    private static void TestOcrLayout()
    {
        var page = MakeRecordPage("桃笺为契", new DateTime(2026, 11, 28, 3, 0, 0), 0, 5, 1, 2);
        page.GoldRows = [2];
        var frame = MakeSceneFrame(page);
        var found = GachaPanelLayout.FindPanel(frame);
        Check(found is not null && Math.Abs(found.Value.X - StagePanel.X) <= 8 && Math.Abs(found.Value.Y - StagePanel.Y) <= 8
              && Math.Abs(found.Value.Width - StagePanel.Width) <= 12 && Math.Abs(found.Value.Height - StagePanel.Height) <= 12,
            $"FindPanel 定位合成面板：{(found is null ? "null" : $"{found.Value}")}");
        if (found is null) return;
        var panel = found.Value;

        var dark = MakeFrameAllDark();
        Check(GachaPanelLayout.FindPanel(dark) is null, "FindPanel 无面板返回 null");

        var itemsAbs = BuildPageItems(page);
        var relative = ToPanelRelative(itemsAbs, panel);
        var (cols, headerY) = GachaPanelLayout.DetectHeader(relative, panel.Width);
        Check(cols is not null && headerY is not null
              && Math.Abs(cols[0] - OcrCols[0]) < 0.01 && Math.Abs(cols[1] - OcrCols[1]) < 0.01
              && Math.Abs(cols[2] - OcrCols[2]) < 0.01 && Math.Abs(cols[3] - OcrCols[3]) < 0.01
              && Math.Abs(headerY.Value - 0.295 * panel.Height + 9) <= 6,
            $"DetectHeader 反推列中心与表头 y：cols={(cols is null ? "null" : string.Join(",", cols.Select(v => v.ToString("0.000"))))} headerY={headerY:0.0}");

        var noHeader = relative.Where(i => !OcrHeaders.Contains(i.Text)).ToList();
        var (colsNull, headerNull) = GachaPanelLayout.DetectHeader(noHeader, panel.Width);
        Check(colsNull is null && headerNull is null, "DetectHeader 缺表头时返回 null（走兜底列）");

        // 解析器只把面板 y<0.77 的条目交给 GroupRows（页码等在下方向外）；再额外放一个左侧菜单文字和一个表头上方文字，均应过滤
        var extra = relative.Where(i => i.Cy < 0.77 * panel.Height).ToList();
        extra.Add(OcrItem(0.10 * panel.Width, 0.45 * panel.Height, 40, 9, "弦定观测", 0.9));
        extra.Add(OcrItem(OcrCols[1] * panel.Width, headerY!.Value - 2, 40, 9, "观测记录说明", 0.9));
        var rows = GachaPanelLayout.GroupRows(extra, panel.Width, cols!, headerY);
        Check(rows.Count == 5, $"GroupRows 聚出 5 行（过滤侧栏与表头）：{rows.Count}");
        var okCells = rows.Count == 5 && rows.Select((r, i) => r.Cells[1] == page.Rows[i].Name && r.Cells[3] == page.Rows[i].Time
            && r.Cells[0] == page.Rows[i].Type && r.Cells[2] == page.Rows[i].Pool).All(v => v);
        Check(okCells, "GroupRows 四列文本正确");
        var okScores = rows.Count == 5 && Math.Abs(rows[0].Scores[3] - 0.91) < 1e-9 && Math.Abs(rows[0].Scores[1] - 0.95) < 1e-9;
        Check(okScores, $"GroupRows 每列取最小置信度：{(rows.Count > 0 ? rows[0].Scores[3] : 0)}");
        var okBoxes = rows.Count == 5 && rows.All(r => r.CellBoxes.All(b => b is not null));
        Check(okBoxes, "GroupRows 每行四列均有单元格框");

        // EnsureCellBoxes 补缺失列框
        var partial = new GachaRowGroup
        {
            Cells = ["", "x", "", ""],
            Scores = [0, 0.9, 0, 0],
            CellBoxes = [null, null, null, null],
            Bbox = new GachaOcrBox(200, 300, 800, 320),
            Cy = 310,
        };
        GachaPanelLayout.EnsureCellBoxes(partial, cols!, panel.Width);
        Check(partial.CellBoxes.All(b => b is not null) && partial.CellBoxes[0]!.Value.X0 == panel.Width * 0.19
              && partial.CellBoxes[3]!.Value.X1 == panel.Width * 0.95,
            $"EnsureCellBoxes 补边界框：{partial.CellBoxes[0]} .. {partial.CellBoxes[3]}");

        // RowBgColor / GuessStarsByColor（金底第 3 行）
        var colorRows = GachaPanelLayout.GroupRows(relative.Where(i => i.Cy < 0.77 * panel.Height).ToList(), panel.Width, cols!, headerY);
        if (colorRows.Count == 5)
        {
            var gold = GachaPanelLayout.RowBgColor(frame, panel, colorRows[2].Bbox);
            var normal = GachaPanelLayout.RowBgColor(frame, panel, colorRows[1].Bbox);
            Check(GachaPanelLayout.GuessStarsByColor(gold) == 5 && GachaPanelLayout.GuessStarsByColor(normal) == 0,
                $"RowBgColor 金底识别：gold=({gold.B},{gold.G},{gold.R}) normal=({normal.B},{normal.G},{normal.R})");
        }
        else Check(false, "RowBgColor 前置：GroupRows 行数不为 5");

        // TextRowCenters（独立笔画数行）
        using (var full = GachaPanelLayout.ToBgrMat(frame))
        using (var panelMat = new OpenCvSharp.Mat(full, new OpenCvSharp.Rect(panel.X, panel.Y, panel.Width, panel.Height)))
        {
            var centers = GachaPanelLayout.TextRowCenters(panelMat, headerY);
            var expected = OcrRowCenters.Select(rel => StagePanel.Y + rel * StagePanel.Height - panel.Y).ToList();
            var aligned = centers.Count == 5 && centers.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) <= 6);
            Check(aligned, $"TextRowCenters 找到 5 行中心：{string.Join(",", centers.Select(v => v.ToString("0.0")))}");
        }

        // ArrowScore：可用亮 / 禁用暗
        var scoreOn = GachaPanelLayout.ArrowScore(frame, panel, 0.930, 0.841, 0.028);
        var disabledPage = new PageSpec { Current = 1, Total = 2, Rows = page.Rows, ArrowEnabled = false };
        var disabledFrame = MakeSceneFrame(disabledPage, 2);
        var disabledPanel = GachaPanelLayout.FindPanel(disabledFrame) ?? panel;
        var scoreOff = GachaPanelLayout.ArrowScore(disabledFrame, disabledPanel, 0.930, 0.841, 0.028);
        Check(scoreOn > 200 && scoreOff is >= 100 and < 150, $"ArrowScore 可用 {scoreOn:0.0} / 禁用 {scoreOff:0.0}");
    }

    private static FrameSnapshot MakeFrameAllDark()
    {
        var pixels = new byte[FrameW * FrameH * 4];
        Fill(pixels, 0, 0, FrameW, FrameH, 25, 25, 25);
        return FrameOf(pixels, 99);
    }

    private static async Task TestOcrParser(GachaMappings mappings)
    {
        // 1) 正常整页：目录星级、时间规整、置信度、页码位置
        {
            var page = new PageSpec
            {
                Current = 1,
                Total = 2,
                GoldRows = [2],
                Rows =
                [
                    new RowSpec("灵子", "魂引(3星)", "桃笺为契", "2026-11-28 02:48"),
                    new RowSpec("灵子", "黯星花(3星)", "桃笺为契", "2026-11-28 02:47"),
                    new RowSpec("角色", "涂山小玉(5星)", "桃笺为契", "2026-11-28 02:46"),
                    new RowSpec("角色", "寒悠悠(4星)", "桃笺为契", "2026-11-28 02:45"),
                    new RowSpec("角色", "莉莉(4星)", "桃笺为契", "2026-11-28 02:44"),
                ],
            };
            var frame = MakeSceneFrame(page, 10);
            var panel = GachaPanelLayout.FindPanel(frame);
            Check(panel is not null, "解析测试前置：找到面板");
            if (panel is null) return;
            var ocr = new ScriptedOcr { OnRead = _ => BuildPageItems(page) };
            var parsed = await GachaPageParser.ParseAsync(frame, panel.Value, mappings, ocr, 1, "弦定观测", CancellationToken.None);
            var expectedStars = new[] { 3, 3, 5, 4, 4 };
            var starsOk = parsed.Rows.Count == 5 && parsed.Rows.Select(r => r.Stars).SequenceEqual(expectedStars);
            Check(parsed.Position == (1, 2) && !parsed.HeaderFallback && parsed.RowCountVerified && parsed.Error is null,
                $"ParseAsync 正常页：position={parsed.Position} fallback={parsed.HeaderFallback} verified={parsed.RowCountVerified} err={parsed.Error}");
            Check(starsOk, $"ParseAsync 普通行星级走目录：{string.Join(",", parsed.Rows.Select(r => r.Stars))}");
            var row0 = parsed.Rows[0];
            Check(row0.PoolCategory == "弦定观测" && row0.PoolName == "桃笺为契" && row0.Name == "魂引" && row0.Source == "ocr"
                  && row0.Time == "2026-11-28 02:48" && row0.Page == 1 && row0.Row == 1 && row0.OcrConfidence > 0.90
                  && !row0.Suspect && !row0.GoldConflict && !row0.RarityUnverified && row0.OcrRetries == 0,
                $"ParseAsync 首行字段：{row0.PoolCategory}/{row0.PoolName}/{row0.Name}/{row0.Time}/{row0.Stars}/{row0.OcrConfidence:0.00}");
            var row2 = parsed.Rows[2];
            Check(row2.Name == "涂山小玉" && row2.Stars == 5 && !row2.GoldConflict, "ParseAsync 金底+目录+文字一致为 5 星且无冲突");
            Check(parsed.Rows.All(r => !r.GoldConflict && !r.RarityUnverified && !r.Suspect), "ParseAsync 正常页无需复核");
        }

        // 2) 目录纠正普通误读 + 边界冲突单行重读 + 金底与目录冲突 + 星级无法核验
        {
            var page = new PageSpec
            {
                Current = 1,
                Total = 2,
                Rows =
                [
                    new RowSpec("角色", "寒悠悠(3星)", "桃笺为契", "2026-11-28 02:48"),   // 3 vs 目录 4 → 目录纠正并标可疑
                    new RowSpec("角色", "寒悠悠(5星)", "桃笺为契", "2026-11-28 02:47"),   // 5 边界冲突 → 重读 cell → 重读得到 4 星
                    new RowSpec("灵子", "魂引(3星)", "桃笺为契", "2026-11-28 02:46"),     // 金底但目录/文字 3 星 → GoldConflict
                    new RowSpec("灵子", "谜之物体", "桃笺为契", "2026-11-28 02:45"),      // 无目录无星无金底 → RarityUnverified
                    new RowSpec("角色", "寒悠悠(4星)", "桃笺为契", "2026-11-28 02:44"),
                ],
                GoldRows = [2],
            };
            var frame = MakeSceneFrame(page, 11);
            var panel = GachaPanelLayout.FindPanel(frame);
            if (panel is null) { Check(false, "解析保护用例前置：找到面板"); return; }
            var rereadByColumn = new List<PixelRegion>();
            var ocr = new ScriptedOcr
            {
                OnRead = _ => BuildPageItems(page),
                OnLine = region =>
                {
                    rereadByColumn.Add(region);
                    // 只有第 2 行（0.47h）的名称单元格重读命中返回；第 4 行待核验单元格返回空串
                    var relY = (region.Y + region.Height / 2.0 - StagePanel.Y) / StagePanel.Height;
                    return relY is > 0.40 and < 0.53 ? "寒悠悠(4星)" : "";
                },
            };
            var parsed = await GachaPageParser.ParseAsync(frame, panel.Value, mappings, ocr, 1, "弦定观测", CancellationToken.None);
            Check(parsed.Rows.Count == 5, $"ParseAsync 保护用例仍输出 5 行：{parsed.Rows.Count}");
            if (parsed.Rows.Count == 5)
            {
                var r0 = parsed.Rows[0];
                Check(r0.Stars == 4 && r0.Suspect && !r0.GoldConflict && !r0.RarityUnverified,
                    $"目录纠正普通 OCR 误读：stars={r0.Stars} suspect={r0.Suspect}");
                var r1 = parsed.Rows[1];
                Check(r1.Stars == 4 && !r1.GoldConflict && r1.OcrRetries >= 1,
                    $"边界冲突重读同格后采纳 4 星：stars={r1.Stars} retries={r1.OcrRetries}");
                var r2 = parsed.Rows[2];
                Check(r2.Stars == 3 && r2.GoldConflict && r2.Suspect && !r2.RarityUnverified,
                    $"金底与目录冲突：stars={r2.Stars} goldConflict={r2.GoldConflict}");
                var r3 = parsed.Rows[3];
                Check(r3.Name == "谜之物体" && r3.Stars == 0 && r3.RarityUnverified && r3.Suspect,
                    $"星级无法核验：name={r3.Name} stars={r3.Stars} unverified={r3.RarityUnverified}");
                Check(parsed.Rows.All(r => r.PoolCategory == "弦定观测") && parsed.Rows.All(r => r.Source == "ocr"),
                    "ParseAsync 分类由池名反推为弦定观测");
            }
            Check(ocr.LineCalls > 0, $"ParseAsync 异常字段触发单行重读：{ocr.LineCalls} 次");
        }

        // 3) 非末页漏行 → 5 个「未识别条目」占位
        {
            var page = MakeRecordPage("桃笺为契", new DateTime(2026, 11, 28, 4, 0, 0), 0, 4, 1, 2);
            var frame = MakeSceneFrame(page, 12);
            var panel = GachaPanelLayout.FindPanel(frame);
            if (panel is null) { Check(false, "占位用例前置：找到面板"); return; }
            var ocr = new ScriptedOcr { OnRead = _ => BuildPageItems(page) };
            var parsed = await GachaPageParser.ParseAsync(frame, panel.Value, mappings, ocr, 1, "羁点观测", CancellationToken.None);
            var placeholders = parsed.Rows.Count == 5 && parsed.Rows.All(r => r.Name == "未识别条目" && r.Stars == 0
                && r.RarityUnverified && r.Suspect && r.Page == 1 && r.PoolCategory == "羁点观测")
                && parsed.Rows.Select(r => r.Row).SequenceEqual([1, 2, 3, 4, 5]);
            Check(placeholders && parsed.RowCountVerified, $"非末页漏行保留 5 个未知槽位：rows={parsed.Rows.Count} verified={parsed.RowCountVerified}");
        }

        // 4) 无表头 → 兜底列；页码由分区域单行识别拼出
        {
            var page = MakeRecordPage("绯影入怀", new DateTime(2026, 11, 27, 10, 0, 0), 1, 5, 2, 3);
            page.NoHeader = true;
            page.IncludeFraction = false;
            var frame = MakeSceneFrame(page, 13);
            var panel = GachaPanelLayout.FindPanel(frame);
            if (panel is null) { Check(false, "兜底用例前置：找到面板"); return; }
            var ocr = new ScriptedOcr
            {
                OnRead = _ => BuildPageItems(page),
                OnLine = region =>
                {
                    var relX = (region.X + region.Width / 2.0 - StagePanel.X) / StagePanel.Width;
                    return relX < 0.567 ? "第 2 页" : "共 3 页";
                },
            };
            var parsed = await GachaPageParser.ParseAsync(frame, panel.Value, mappings, ocr, 1, "羁点观测", CancellationToken.None);
            Check(parsed.HeaderFallback && parsed.Position == (2, 3) && parsed.Rows.Count == 5,
                $"无表头走兜底列 + 分区单行读页码：fallback={parsed.HeaderFallback} position={parsed.Position} rows={parsed.Rows.Count}");
            Check(parsed.Rows.Count == 5 && parsed.Rows[0].PoolCategory == "羁点观测" && parsed.Rows[0].PoolName == "绯影入怀"
                  && !parsed.Rows[0].Suspect, $"兜底列行解析：pool={parsed.Rows.FirstOrDefault()?.PoolName} cat={parsed.Rows.FirstOrDefault()?.PoolCategory}");
        }

        // 4b) 页脚斜线被吞：整块 OCR 读成「18」时，分区重读只取数字并拼回 1/8
        {
            var page = MakeRecordPage("恒序观测", new DateTime(2026, 12, 19, 21, 19, 0), 0, 5, 1, 8);
            page.IncludeFraction = false;
            var frame = MakeSceneFrame(page, 131);
            var panel = GachaPanelLayout.FindPanel(frame);
            if (panel is null) { Check(false, "页脚分区用例前置：找到面板"); return; }
            var ocr = new ScriptedOcr
            {
                OnRead = _ => BuildPageItems(page),
                OnLine = region =>
                {
                    var relX = (region.X + region.Width / 2.0 - StagePanel.X) / StagePanel.Width;
                    return relX < 0.567 ? "1" : "V8";
                },
            };
            var parsed = await GachaPageParser.ParseAsync(frame, panel.Value, mappings, ocr, 1, "灵子常驻", CancellationToken.None);
            Check(parsed.Position == (1, 8) && parsed.Rows.Count == 5,
                $"页脚分区读页码（斜线被吞）：position={parsed.Position} rows={parsed.Rows.Count}");
        }

        // 5) ReadUidAsync
        {
            var pixels = PaintScene(new PageSpec { Current = 1, Total = 1, Rows = [] });
            var frame = FrameOf(pixels, 14);
            var ocr = new ScriptedOcr
            {
                OnRead = region => region.Y >= frame.Height * 0.8
                    ? [OcrItem(region.X + 50, region.Y + 40, 100, 12, "UID:123456789", 0.95)]
                    : [],
            };
            var uid = await GachaPageParser.ReadUidAsync(frame, ocr, CancellationToken.None);
            Check(uid == "123456789", $"ReadUidAsync 左下角识别 UID：{uid}");
            var emptyOcr = new ScriptedOcr { OnRead = _ => [] };
            Check(await GachaPageParser.ReadUidAsync(frame, emptyOcr, CancellationToken.None) == "", "ReadUidAsync 无文本返回空串");
        }
    }

    private static async Task TestOcrWalker()
    {
        // W1：两页完整扫描 → last_page / FullScan
        {
            var game = new FakeGame();
            var pool = "弦定观测";
            var t = new DateTime(2026, 11, 28, 3, 0, 0);
            game.Pools[pool] = [MakeRecordPage("桃笺为契", t, 0, 5, 1, 2), MakeRecordPage("桃笺为契", t.AddMinutes(-5), 5, 2, 2, 2)];
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W1 前置：找到面板"); return; }
            var walker = new GachaWalker(mappings: GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, [pool], null, CancellationToken.None);
            var scan = scans[pool];
            Check(scan.FullScan && scan.Reason == "last_page" && scan.Rows.Count == 7 && scan.RejectedPage is null,
                $"Walker 两页完整扫描：full={scan.FullScan} reason={scan.Reason} rows={scan.Rows.Count}");
            Check(scan.Rows.Select(r => r.Page).SequenceEqual([1, 1, 1, 1, 1, 2, 2])
                  && scan.Rows.Select(r => r.Row).SequenceEqual([1, 2, 3, 4, 5, 1, 2])
                  && scan.Rows.All(r => r.PositionVerified),
                $"Walker 行位置/序号/位置可信：pages=[{string.Join(",", scan.Rows.Select(r => r.Page))}]");
            Check(game.Clicks.Count == 2 && game.Activations == 2, $"Walker 点击侧栏+下一页各一次：clicks={game.Clicks.Count} act={game.Activations}");
        }

        // W2：点击时窗口短暂不可用 → 重试一次成功
        {
            var game = new FakeGame { ClickThrowsRemaining = 1 };
            var t = new DateTime(2026, 11, 27, 10, 0, 0);
            game.Pools["弦定观测"] = [MakeRecordPage("桃笺为契", t, 0, 3, 1, 1)];
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W2 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, ["弦定观测"], null, CancellationToken.None);
            var scan = scans["弦定观测"];
            Check(scan.FullScan && scan.Reason == "last_page" && scan.Rows.Count == 3 && game.Clicks.Count == 2 && game.Activations == 2,
                $"Walker InputUnavailable 重试一次后成功：full={scan.FullScan} clicks={game.Clicks.Count} act={game.Activations}");
        }

        // W3：页码不连续 → page_gap 立即停止，不接收跳页
        {
            var game = new FakeGame();
            var t = new DateTime(2026, 11, 28, 3, 0, 0);
            game.Pools["弦定观测"] = [MakeRecordPage("桃笺为契", t, 0, 5, 1, 3), MakeRecordPage("桃笺为契", t.AddMinutes(-5), 5, 2, 3, 3)];
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W3 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, ["弦定观测"], null, CancellationToken.None);
            var scan = scans["弦定观测"];
            Check(!scan.FullScan && scan.Reason == "page_gap" && scan.Rows.Count == 5,
                $"Walker 页码不连续：full={scan.FullScan} reason={scan.Reason} rows={scan.Rows.Count}");
        }

        // W4：翻页后画面未变化 → 原地重读 2 次后 page_not_changed，不重复计数
        {
            var game = new FakeGame();
            var t = new DateTime(2026, 11, 28, 3, 0, 0);
            var stuck = MakeRecordPage("桃笺为契", t, 0, 5, 1, 3);
            game.Pools["弦定观测"] = [MakeRecordPage("桃笺为契", t, 0, 5, 1, 3), MakeRecordPage("桃笺为契", t, 0, 5, 1, 3)];
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W4 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, ["弦定观测"], null, CancellationToken.None);
            var scan = scans["弦定观测"];
            Check(!scan.FullScan && scan.Reason == "page_not_changed" && scan.Rows.Count == 5,
                $"Walker 翻页无效重读两次后停止：full={scan.FullScan} reason={scan.Reason} rows={scan.Rows.Count}");
        }

        // W5：切换分类后画面没有面板 → panel_not_found（并验证超时）
        {
            var game = new FakeGame();
            game.Pools["弦定观测"] = [MakeRecordPage("桃笺为契", new DateTime(2026, 11, 28, 3, 0, 0), 0, 5, 1, 1)];
            game.Pools["羁点观测"] = [new PageSpec { Current = 1, Total = 1, HidePanel = true }];
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W5 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scan = await walker.ScanPoolAsync("羁点观测", initial, panel.Value, new Dictionary<string, double>(), null, CancellationToken.None);
            Check(!scan.FullScan && scan.Reason == "panel_not_found" && game.Clicks.Count == 1,
                $"Walker 切池后面板消失：full={scan.FullScan} reason={scan.Reason} clicks={game.Clicks.Count}");
        }

        // W6：待核验页原地重读 2 次后保留占位并继续翻页 → incomplete_scan
        {
            var game = new FakeGame();
            var t = new DateTime(2026, 11, 28, 3, 0, 0);
            var page1 = MakeRecordPage("桃笺为契", t, 0, 5, 1, 2);
            page1.Rows[2] = new RowSpec("灵子", "谜之物体", "桃笺为契", t.AddMinutes(-2).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            page1.GoldRows.Clear();
            var page2 = MakeRecordPage("桃笺为契", t.AddMinutes(-5), 5, 2, 2, 2);
            game.Pools["弦定观测"] = [page1, page2];
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W6 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, ["弦定观测"], null, CancellationToken.None);
            var scan = scans["弦定观测"];
            var unknown = scan.Rows.FirstOrDefault(r => r.Name == "谜之物体");
            Check(!scan.FullScan && scan.Reason == "incomplete_scan" && scan.RejectedPage == 1 && scan.Rows.Count == 7
                  && unknown is not null && unknown.Stars == 0 && unknown.RarityUnverified,
                $"Walker 待核验页拒绝后继续扫描但标记不完整：reason={scan.Reason} rejected={scan.RejectedPage} rows={scan.Rows.Count}");
        }

        // W7：时间顺序异常 → 清空该页时间并标可疑，保留位置后判不完整
        {
            var game = new FakeGame();
            var page = new PageSpec
            {
                Current = 1,
                Total = 1,
                Rows =
                [
                    new RowSpec("灵子", "魂引(3星)", "桃笺为契", "2026-11-28 02:40"),
                    new RowSpec("角色", "寒悠悠(4星)", "桃笺为契", "2026-11-28 02:45"),
                    new RowSpec("角色", "莉莉(4星)", "桃笺为契", "2026-11-28 02:44"),
                ],
            };
            game.Pools["弦定观测"] = [page];
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W7 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, ["弦定观测"], null, CancellationToken.None);
            var scan = scans["弦定观测"];
            Check(scan.Reason == "incomplete_scan" && !scan.FullScan && scan.RejectedPage == 1
                  && scan.Rows.Count == 3 && scan.Rows.All(r => r.Time == "" && r.Suspect),
                $"Walker 时间顺序异常：reason={scan.Reason} rejected={scan.RejectedPage} times=[{string.Join("|", scan.Rows.Select(r => r.Time))}]");
        }

        // W8：已有档案时遇到旧记录头部 → overlap 立即停，不再往后翻旧页
        {
            var game = new FakeGame();
            var pool = "弦定观测";
            var t = new DateTime(2026, 11, 28, 3, 0, 0);
            var page1 = MakeRecordPage("桃笺为契", t, 0, 5, 1, 2);
            var page2 = MakeRecordPage("桃笺为契", t.AddMinutes(-5), 5, 2, 2, 2);
            game.Pools[pool] = [page1, page2];
            var oldFingerprints = page1.Rows.Select(row =>
            {
                var (name, stars) = GachaOcrText.SplitStars(row.Name);
                return $"{row.Time}|{row.Type}|{name}|{stars}";
            }).ToList();
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W8 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, [pool], null, CancellationToken.None,
                new Dictionary<string, IReadOnlyList<string>> { [pool] = oldFingerprints });
            var scan = scans[pool];
            Check(!scan.FullScan && scan.Reason == "overlap" && scan.Rows.Count == 5 && game.Clicks.Count == 1,
                $"Walker 重叠边界增量停：reason={scan.Reason} rows={scan.Rows.Count} clicks={game.Clicks.Count}");
        }

        // W12：同一分钟的旧指纹不构成可靠边界；继续翻页以免丢失同分钟后续新抽。
        // 复现线上：弦定观测最新 7 条全是 12-03 19:38，重复采集把 22 页读完后才发现新增只有 5 条。
        {
            var game = new FakeGame();
            var pool = "弦定观测";
            var t = new DateTime(2026, 12, 3, 19, 38, 0);
            // 档案 = 12-03 19:38 的 7 条（用不同灵子名区分），当前游戏第 1 页就是这 7 条里的前 5 条。
            var names = new[] { "屋嘟娃娃", "宵祝", "淳朴之音", "传承", "小小木雕", "水境之灵", "残局" };
            var stamp = t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var oldFingerprints = names.Select(name => $"{stamp}|灵子|{name}|3").ToList();
            var page1 = new PageSpec
            {
                Current = 1, Total = 2,
                Rows = names[..5].Select(n => new RowSpec("灵子", n + "(3星)", "桃笺为契", stamp)).ToList(),
            };
            var page2 = new PageSpec
            {
                Current = 2, Total = 2,
                Rows = names[5..].Select(n => new RowSpec("灵子", n + "(3星)", "桃笺为契", stamp)).ToList(),
            };
            game.Pools[pool] = [page1, page2];
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W12 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, [pool], null, CancellationToken.None,
                new Dictionary<string, IReadOnlyList<string>> { [pool] = oldFingerprints });
            var scan = scans[pool];
            Check(scan.Reason == "last_page" && scan.FullScan && scan.Rows.Count == 7 && game.Clicks.Count == 2,
                $"Walker 同一分钟记录不提前截断：reason={scan.Reason} rows={scan.Rows.Count} clicks={game.Clicks.Count}");
        }

        // W9：空池（暂无记录）→ reason=empty，不当作失败、不重读
        {
            var game = new FakeGame();
            game.Pools["弦定观测"] = [MakeRecordPage("桃笺为契", new DateTime(2026, 11, 28, 3, 0, 0), 0, 5, 1, 1)];
            game.Pools["灵子常驻"] = [new PageSpec { Empty = true }];
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W9 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scan = await walker.ScanPoolAsync("灵子常驻", initial, panel.Value, new Dictionary<string, double>(), null, CancellationToken.None);
            Check(!scan.FullScan && scan.Reason == "empty" && scan.Rows.Count == 0 && scan.RejectedPage is null && game.Clicks.Count == 1,
                $"Walker 空池识别为 empty：reason={scan.Reason} rows={scan.Rows.Count} clicks={game.Clicks.Count}");
        }

        // W10：总页数被 OCR 读大（6 页显示 6/8），第 6 页箭头置灰 → 仍按末页收尾并判完整
        {
            var game = new FakeGame();
            var t = new DateTime(2026, 11, 28, 3, 0, 0);
            var pages = new List<PageSpec>();
            for (var p = 1; p <= 6; p++)
            {
                var page = MakeRecordPage("桃笺为契", t.AddMinutes(-5 * (p - 1)), (p - 1) * 3, 5, p, 8);
                if (p == 6) page.ArrowEnabled = false;
                pages.Add(page);
            }
            game.Pools["弦定观测"] = pages;
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W10 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, ["弦定观测"], null, CancellationToken.None);
            var scan = scans["弦定观测"];
            Check(scan.FullScan && scan.Reason == "last_page" && scan.Rows.Count == 30 && game.Clicks.Count == 6,
                $"Walker 总页数读大但箭头置灰按末页结束（侧栏1次+翻页5次，不点第6页箭头）：full={scan.FullScan} reason={scan.Reason} rows={scan.Rows.Count} clicks={game.Clicks.Count}");
        }

        // W11：增量边界页页码读不到（position=null）但指纹已重叠 → 仍按 overlap 接受该页，不打回 incomplete_scan
        {
            var game = new FakeGame();
            var pool = "弦定观测";
            var t = new DateTime(2026, 11, 28, 3, 0, 0);
            var page1 = MakeRecordPage("桃笺为契", t, 0, 5, 1, 2);
            var page2 = MakeRecordPage("桃笺为契", t.AddMinutes(-5), 2, 2, 2, 2);
            page2.IncludeFraction = false; // 页码 OCR 失败
            game.Pools[pool] = [page1, page2];
            var oldFingerprints = page2.Rows.Select(row =>
            {
                var (name, stars) = GachaOcrText.SplitStars(row.Name);
                return $"{row.Time}|{row.Type}|{name}|{stars}";
            }).ToList();
            using var session = new FakeGameSession(game);
            using var ocr = new FakeSceneOcr(game);
            var initial = game.Capture();
            var panel = GachaPanelLayout.FindPanel(initial);
            if (panel is null) { Check(false, "walker W11 前置：找到面板"); return; }
            var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
            var scans = await walker.ScanAllAsync(initial, panel.Value, [pool], null, CancellationToken.None,
                new Dictionary<string, IReadOnlyList<string>> { [pool] = oldFingerprints });
            var scan = scans[pool];
            Check(scan.Reason == "overlap" && !scan.FullScan && scan.Rows.Count == 7,
                $"Walker 边界页缺页码仍按 overlap 收尾并接受整页：reason={scan.Reason} full={scan.FullScan} rows={scan.Rows.Count}");
        }
    }

    private static async Task TestOcrCollector(GachaMappings mappings)
    {
        var temp = Path.Combine(Path.GetTempPath(), "gacha-ocr-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            // C1：五池完整采集 + 指纹合并 + 连续抽卡序号 + ScanResults 落盘
            {
                var game = BuildFullGame();
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "c1"));
                var progress = new CaptureProgress();
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", progress, CancellationToken.None,
                    session, ocr, FastWalkerOptions());
                Check(outcome.Uid == "123456789" && outcome.Parsed == 21 && outcome.Valid == 21 && outcome.Added == 21
                      && outcome.AlreadyPresent == 0 && outcome.Skipped == 0,
                    $"Collector 首次完整采集：uid={outcome.Uid} parsed={outcome.Parsed} valid={outcome.Valid} added={outcome.Added} skipped={outcome.Skipped}");
                Check(outcome.CompletePools.Count == 5 && outcome.IncompletePools.Count == 0
                      && outcome.CompletePools.All(p => outcome.PoolReasons[p] == "last_page"),
                    $"Collector 五池均完整：complete=[{string.Join(",", outcome.CompletePools)}] incomplete=[{string.Join(",", outcome.IncompletePools)}]");
                lock (progress.Messages)
                {
                    Check(progress.Messages.Any(m => m.Contains("合并抽卡记录")) && progress.Messages.Count > 5,
                        $"Collector 进度汇报：{progress.Messages.Count} 条，含「{progress.Messages.FirstOrDefault(m => m.Contains("合并抽卡记录"))}」");
                }
                var archive = store.Load("123456789");
                Check(archive.Records.Count == 21 && archive.Records.All(r => r.Source == "ocr" && !r.Suspect && !r.RarityUnverified),
                    $"Collector 档案 21 条均为有效 OCR 记录：{archive.Records.Count}");
                var perPool = archive.Records.GroupBy(r => r.PoolCategory).ToDictionary(g => g.Key, g => g.ToList());
                var countsOk = perPool.GetValueOrDefault("弦定观测")?.Count == 7 && perPool.GetValueOrDefault("羁点观测")?.Count == 4
                    && perPool.GetValueOrDefault("新手观测")?.Count == 2 && perPool.GetValueOrDefault("角色常驻")?.Count == 5
                    && perPool.GetValueOrDefault("灵子常驻")?.Count == 3;
                Check(countsOk, $"Collector 各池条数：{string.Join(" / ", perPool.Select(p => $"{p.Key}={p.Value.Count}"))}");
                var seqOk = perPool.Values.All(list =>
                {
                    var ordered = list.OrderBy(r => r.DrawIndex).ToList();
                    return ordered.Select(r => r.DrawIndex).SequenceEqual(Enumerable.Range(1, list.Count))
                        && ordered.Zip(ordered.Skip(1)).All(pair => string.CompareOrdinal(pair.First.Time, pair.Second.Time) < 0)
                        && ordered.Select(r => r.Time).Distinct().Count() == list.Count;
                });
                Check(seqOk, "Collector 完整池重建连续 draw_index（时间旧→新 1..N）");
                var xd = perPool.GetValueOrDefault("弦定观测") ?? [];
                Check(xd.FirstOrDefault(r => r.Time == "2026-11-28 02:54")?.DrawIndex == 1
                      && xd.FirstOrDefault(r => r.Time == "2026-11-28 03:00")?.DrawIndex == 7,
                    "Collector 弦定观测：最早 02:54 为第 1 抽，最新 03:00 为第 7 抽");
                var scanResults = archive.ScanResults;
                Check(scanResults is not null && scanResults.Count == 5
                      && scanResults.Values.All(v => v.Complete && v.View == "archive" && v.HistoryStartKnown),
                    $"Collector ScanResults 标记完整：{string.Join(" / ", scanResults?.Select(kv => $"{kv.Key}:{kv.Value.View}:{kv.Value.Complete}") ?? [])}");
                var fileText = File.ReadAllText(store.RecordsPath("123456789"));
                Check(fileText.Contains("\"scan_results\"") && fileText.Contains("\"history_start_known\": true"),
                    "Collector records.json 落盘包含 scan_results / history_start_known");

                // C2：重复采集全部指纹去重，序号保持连续
                game.Reset();
                using var session2 = new FakeGameSession(game);
                using var ocr2 = new FakeSceneOcr(game);
                var second = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session2, ocr2, FastWalkerOptions());
                Check(second.Added == 0 && second.AlreadyPresent == 19 && second.Valid == 19 && second.Skipped == 0,
                    $"Collector 重复采集增量停到重叠边界且全部去重：parsed={second.Parsed} added={second.Added} already={second.AlreadyPresent}");
                Check(second.IncrementalPools.Count == 5 && second.CompletePools.Count == 0 && second.IncompletePools.Count == 0
                      && second.PoolReasons.Values.All(reason => reason == "overlap"),
                    $"Collector 二次采集走重叠边界增量：incremental=[{string.Join(",", second.IncrementalPools)}] reasons=[{string.Join(",", second.PoolReasons.Values.Distinct())}]");
                // 新流程（2026-12-20 用户拍板）：起点先退回主界面复位，再重新导航到历史记录 →
                // 比旧流程多「观测详情」+「历史记录」2 次导航点击，但历史翻页仍只走增量（5 次侧栏切换）。
                Check(game.Clicks.Count == 7, $"Collector 二次采集只点侧栏不翻旧页：clicks={game.Clicks.Count}");
                var archive2 = store.Load("123456789");
                var againOk = archive2.Records.Count == 21 && archive2.Records.GroupBy(r => r.PoolCategory)
                    .All(g => g.OrderBy(r => r.DrawIndex).Select(r => r.DrawIndex).SequenceEqual(Enumerable.Range(1, g.Count())));
                Check(againOk, $"Collector 重复采集后仍 21 条且各池序号连续：{archive2.Records.Count}");
                Check(archive2.ScanResults is not null && archive2.ScanResults.Values.All(v => v.Complete && v.View == "archive"
                      && v.HistoryStartKnown && v.Reason == "overlap"),
                    $"Collector 增量采集不降级完整标记并记录停因 overlap：{string.Join(" / ", archive2.ScanResults?.Select(kv => $"{kv.Key}:{kv.Value.Complete}:{kv.Value.Reason}") ?? [])}");
                var backups = Directory.Exists(store.BackupsDirectory("123456789"))
                    ? Directory.GetFiles(store.BackupsDirectory("123456789"), "records-*.json").Length : 0;
                Check(backups >= 1, $"Collector 二次保存前生成备份：{backups} 份");
            }

            // C3：某池有待核验行 → 该池跳过、标记 scan 视图、序号不重建；其余池照常完整
            {
                var game = BuildFullGame();
                var bad = game.Pools["羁点观测"][0];
                bad.Rows[3] = new RowSpec("灵子", "谜之物体", "绯影入怀", "2026-11-27 09:56");
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "c3"));
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions());
                Check(outcome.Parsed == 21 && outcome.Valid == 20 && outcome.Skipped == 1 && outcome.Added == 20,
                    $"Collector 跳过待核验行：parsed={outcome.Parsed} valid={outcome.Valid} skipped={outcome.Skipped} added={outcome.Added}");
                Check(outcome.CompletePools.Count == 4 && !outcome.CompletePools.Contains("羁点观测")
                      && outcome.IncompletePools.SequenceEqual(["羁点观测"])
                      && outcome.PoolReasons["羁点观测"] == "incomplete_scan",
                    $"Collector 不完整池归类：complete=[{string.Join(",", outcome.CompletePools)}] reason={outcome.PoolReasons.GetValueOrDefault("羁点观测")}");
                var archive = store.Load("123456789");
                var jd = archive.Records.Where(r => r.PoolCategory == "羁点观测").ToList();
                var xd = archive.Records.Where(r => r.PoolCategory == "弦定观测").OrderBy(r => r.DrawIndex).ToList();
                Check(jd.Count == 3 && jd.All(r => r.DrawIndex == 0) && xd.Count == 7
                      && xd.Select(r => r.DrawIndex).SequenceEqual(Enumerable.Range(1, 7)),
                    $"Collector 不完整池不重建序号、完整池仍 1..N：jd={jd.Count}/{jd.FirstOrDefault()?.DrawIndex} xd={xd.Count}/{xd.LastOrDefault()?.DrawIndex}");
                var status = archive.ScanResults?.GetValueOrDefault("羁点观测");
                Check(status is not null && !status.Complete && status.View == "scan" && !status.HistoryStartKnown
                      && status.Reason == "incomplete_scan",
                    $"Collector 不完整池 ScanResults 记录停因：complete={status?.Complete} view={status?.View} reason={status?.Reason}");

                // C3b：修正画面后重采 → 未完整池不做增量、完整重扫成功，其余完整池走增量
                game.Pools["羁点观测"] = [MakeRecordPage("绯影入怀", new DateTime(2026, 11, 27, 10, 0, 0), 1, 4, 1, 1)];
                game.Reset();
                var retry = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions());
                Check(retry.CompletePools.SequenceEqual(["羁点观测"]) && retry.IncrementalPools.Count == 4
                      && retry.IncompletePools.Count == 0 && retry.PoolReasons["羁点观测"] == "last_page"
                      && retry.Added == 1 && retry.AlreadyPresent == 18 && retry.Parsed == 19,
                    $"Collector 未完整池完整重扫、其余池增量：complete=[{string.Join(",", retry.CompletePools)}] incremental=[{string.Join(",", retry.IncrementalPools)}] added={retry.Added} already={retry.AlreadyPresent} parsed={retry.Parsed}");
                var archiveRetry = store.Load("123456789");
                var jdRetry = archiveRetry.Records.Where(r => r.PoolCategory == "羁点观测").OrderBy(r => r.DrawIndex).ToList();
                Check(jdRetry.Count == 4 && jdRetry.Select(r => r.DrawIndex).SequenceEqual(Enumerable.Range(1, 4))
                      && archiveRetry.ScanResults?["羁点观测"] is { Complete: true, View: "archive", HistoryStartKnown: true } jdStatus
                      && jdStatus.Reason == "last_page",
                    $"Collector 未完整池补全后重编序号 1..N：{string.Join(",", jdRetry.Select(r => r.DrawIndex))} reason={archiveRetry.ScanResults?["羁点观测"]?.Reason}");
            }

            // C6：某池没有记录（暂无记录）→ 正常归类为无记录，不算失败、不进未完整
            {
                var game = BuildFullGame();
                game.Pools["灵子常驻"] = [new PageSpec { Empty = true }];
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "c6"));
                var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions());
                Check(outcome.EmptyPools.SequenceEqual(["灵子常驻"]) && outcome.CompletePools.Count == 4
                      && outcome.IncompletePools.Count == 0 && outcome.PoolReasons["灵子常驻"] == "empty",
                    $"Collector 空池归类为无记录而非失败：empty=[{string.Join(",", outcome.EmptyPools)}] incomplete=[{string.Join(",", outcome.IncompletePools)}]");
                var archive = store.Load("123456789");
                var status = archive.ScanResults?.GetValueOrDefault("灵子常驻");
                Check(archive.Records.Count == 18 && status is not null && !status.Complete && status.Reason == "empty",
                    $"Collector 空池不写入记录并记录停因 empty：records={archive.Records.Count} reason={status?.Reason}");
            }

            // C7：复采遇到新抽卡（羁点观测顶部 1 条新记录）→ 增量加入并重编序号，完整状态保留
            {
                var game = BuildFullGame();
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "c7"));
                var firstOutcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions());
                game.Reset();
                var pool = "羁点观测";
                var oldPage = game.Pools[pool][0];
                var newRows = new List<RowSpec> { new("角色", "佩佩(5星)", "绯影入怀", "2026-11-28 10:00") };
                newRows.AddRange(oldPage.Rows);
                game.Pools[pool] = [new PageSpec { Current = 1, Total = 1, Rows = newRows, GoldRows = { 0 } }];
                using var session2 = new FakeGameSession(game);
                using var ocr2 = new FakeSceneOcr(game);
                var second = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session2, ocr2, FastWalkerOptions());
                Check(firstOutcome.Added == 21 && second.Added == 1 && second.AlreadyPresent == 19 && second.Valid == 20
                      && second.IncrementalPools.Contains("羁点观测") && second.IncompletePools.Count == 0,
                    $"Collector 已有档案增量采集新记录：added={second.Added} already={second.AlreadyPresent} incremental=[{string.Join(",", second.IncrementalPools)}]");
                var archive = store.Load("123456789");
                var jd = archive.Records.Where(r => r.PoolCategory == pool).OrderBy(r => r.DrawIndex).ToList();
                Check(jd.Count == 5 && jd.Select(r => r.DrawIndex).SequenceEqual(Enumerable.Range(1, 5))
                      && jd[^1].Name == "佩佩" && jd[^1].DrawIndex == 5,
                    $"Collector 新增记录顺延为最新序号并重编 1..N：{string.Join(",", jd.Select(r => $"{r.DrawIndex}:{r.Name}"))}");
                var status = archive.ScanResults?.GetValueOrDefault(pool);
                Check(status is not null && status.Complete && status.View == "archive" && status.HistoryStartKnown && status.Reason == "overlap",
                    $"Collector 增量后保留完整标记：complete={status?.Complete} reason={status?.Reason}");
            }

            // C8：已有完整档案的池遇到一次不完整/失败扫描（待核验行）→ 不降级原完整状态，序号仍连续
            {
                var game = BuildFullGame();
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "c8"));
                var first = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions());
                game.Reset();
                var bad = game.Pools["羁点观测"][0];
                bad.Rows[3] = new RowSpec("灵子", "谜之物体", "绯影入怀", "2026-11-27 09:56");
                var second = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions());
                var archive = store.Load("123456789");
                var status = archive.ScanResults?.GetValueOrDefault("羁点观测");
                var jd = archive.Records.Where(r => r.PoolCategory == "羁点观测").OrderBy(r => r.DrawIndex).ToList();
                Check(first.Added == 21 && second.IncompletePools.Contains("羁点观测")
                      && status is { Complete: true, View: "archive", HistoryStartKnown: true }
                      && jd.Count == 4 && jd.Select(r => r.DrawIndex).SequenceEqual(Enumerable.Range(1, 4)),
                    $"Collector 失败扫描不降级已完整池：complete={status?.Complete} view={status?.View} reason={status?.Reason} idx=[{string.Join(",", jd.Select(r => r.DrawIndex))}]");
            }

            // C9：旧版失败扫描把完整池降级（scan_results=scan/false 但记录序号 1..N 连续）→ 采集时自愈回完整
            {
                var game = BuildFullGame();
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "c9"));
                var first = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions());
                var damaged = store.Load("123456789");
                foreach (var s in damaged.ScanResults!.Values)
                {
                    s.Complete = false;
                    s.View = "scan";
                    s.HistoryStartKnown = false;
                    s.Reason = "time_unverified";
                }
                store.Save(damaged, "123456789");
                game.Reset();
                var second = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                    session, ocr, FastWalkerOptions());
                var archive = store.Load("123456789");
                Check(first.Added == 21 && second.Added == 0 && archive.ScanResults is not null
                      && archive.ScanResults.Values.All(v => v.Complete && v.View == "archive" && v.HistoryStartKnown),
                    $"Collector 连续序号自愈旧版降级状态：{string.Join(" / ", archive.ScanResults?.Select(kv => $"{kv.Key}:{kv.Value.Complete}:{kv.Value.View}:{kv.Value.Reason}") ?? [])}");
            }

            // C4：画面没有面板 → 明确报错
            {
                var game = BuildFullGame();
                game.NoPanel = true;
                using var session = new FakeGameSession(game);
                using var ocr = new FakeSceneOcr(game);
                var store = new GachaStore(Path.Combine(temp, "c4"));
                var message = "";
                try
                {
                    await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None, session, ocr,
                        FastWalkerOptions(), navigatorOptions: FastNavOptions(maxSteps: 3));
                }
                catch (InvalidOperationException ex) { message = ex.Message; }
                Check(message.Contains("观测记录面板"), $"Collector 自动导航失败后报错：{message}");
            }

            // C5：UID 识别失败时忽略已选账号并报错；取消令牌继续传播。
            {
                var game = BuildFullGame(uid: "");
                using (var session = new FakeGameSession(game))
                using (var ocr = new FakeSceneOcr(game))
                {
                    var store = new GachaStore(Path.Combine(temp, "c5a"));
                    var message = "";
                    try
                    {
                        await GachaOcrCollector.CollectAsync(store, mappings, " 999888 ", null,
                            CancellationToken.None, session, ocr, FastWalkerOptions());
                    }
                    catch (InvalidOperationException ex) { message = ex.Message; }
                    Check(message.Contains("未能识别 UID") && store.Load("999888").Records.Count == 0,
                        "Collector UID 未识别时不回退到已选账号，不导入记录");
                }
                game.Reset();
                using (var session = new FakeGameSession(game))
                using (var ocr = new FakeSceneOcr(game))
                {
                    var store = new GachaStore(Path.Combine(temp, "c5b"));
                    var message = "";
                    try
                    {
                        await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None, session, ocr, FastWalkerOptions());
                    }
                    catch (InvalidOperationException ex) { message = ex.Message; }
                    Check(message.Contains("未能识别 UID"), $"Collector 无 UID 报错：{message}");
                    var badMessage = "";
                    try
                    {
                        await GachaOcrCollector.CollectAsync(store, mappings, "中文账号", null, CancellationToken.None, session, ocr, FastWalkerOptions());
                    }
                    catch (InvalidOperationException ex) { badMessage = ex.Message; }
                    Check(badMessage.Contains("未能识别 UID"), $"Collector 非法 UID 回退值报错：{badMessage}");
                }
                game.Reset();
                using (var session = new FakeGameSession(game))
                using (var ocr = new FakeSceneOcr(game))
                {
                    var store = new GachaStore(Path.Combine(temp, "c5c"));
                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    var canceled = false;
                    try
                    {
                        await GachaOcrCollector.CollectAsync(store, mappings, "", null, cts.Token, session, ocr, FastWalkerOptions());
                    }
                    catch (OperationCanceledException) { canceled = true; }
                    Check(canceled, "Collector 取消令牌立即传播");
                }
            }
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
