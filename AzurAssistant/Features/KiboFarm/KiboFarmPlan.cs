namespace AzurAssistant.Features.KiboFarm;

/// <summary>
/// 星临图志奇波主动技速刷的纯计算部分：栏位网格、区间枚举、分组、点击坐标与小屋名称解析。
/// 这里不碰画面与输入，便于单独校验。
/// </summary>
public static class KiboFarmPlan
{
    /// <summary>奇波小屋每面 5 列。</summary>
    public const int Columns = 5;
    /// <summary>奇波小屋每面 6 行。</summary>
    public const int Rows = 6;
    /// <summary>每面最多 30 个栏位。</summary>
    public const int SlotsPerPage = Columns * Rows;
    /// <summary>一组最多 3 只奇波，分别上阵到 1、2、3 号位。</summary>
    public const int GroupSize = 3;
    /// <summary>格子行距（实机实测 145–146）。</summary>
    public const int RowStepY = 146;
    public const int MaxPage = 99;
    public const int MinRounds = 1;
    public const int MaxRounds = 50;
    /// <summary>小屋标题的固定前缀；用户改动小屋名称后无法判断当前面。</summary>
    public const string PageNamePrefix = "奇波小屋";

    /// <summary>一个栏位：第几面（小屋号）的第几个格子，栏位编号从 1 开始。</summary>
    public readonly record struct FarmSlot(int Page, int Slot)
    {
        /// <summary>跨面连续编号，便于计算区间长度。</summary>
        public int GlobalIndex => (Page - 1) * SlotsPerPage + Slot;
    }

    /// <summary>把跨面连续编号还原成（面, 栏位）。</summary>
    public static FarmSlot FromGlobalIndex(int index)
    {
        if (index < 1) throw new ArgumentOutOfRangeException(nameof(index), "栏位编号从 1 开始。");
        return new((index - 1) / SlotsPerPage + 1, (index - 1) % SlotsPerPage + 1);
    }

    /// <summary>枚举从起始栏位到结束栏位的全部栏位，含两端。</summary>
    public static IReadOnlyList<FarmSlot> Range(int startPage, int startSlot, int endPage, int endSlot)
    {
        var start = new FarmSlot(startPage, startSlot).GlobalIndex;
        var end = new FarmSlot(endPage, endSlot).GlobalIndex;
        if (end < start) throw new ArgumentOutOfRangeException(nameof(endSlot), "结束栏位不能早于起始栏位。");
        var slots = new List<FarmSlot>(end - start + 1);
        for (var index = start; index <= end; index++) slots.Add(FromGlobalIndex(index));
        return slots;
    }

    /// <summary>按每组 3 个栏位切分；末组可以不足 3 个。</summary>
    public static IReadOnlyList<IReadOnlyList<FarmSlot>> Batches(IReadOnlyList<FarmSlot> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);
        var batches = new List<IReadOnlyList<FarmSlot>>((slots.Count + GroupSize - 1) / GroupSize);
        for (var start = 0; start < slots.Count; start += GroupSize)
            batches.Add(slots.Skip(start).Take(GroupSize).ToArray());
        return batches;
    }

    /// <summary>栏位在面上的行列，均从 0 开始：先从左到右，再从上到下。</summary>
    public static (int Column, int Row) Cell(int slot)
    {
        if (slot is < 1 or > SlotsPerPage) throw new ArgumentOutOfRangeException(nameof(slot), $"栏位应在 1 至 {SlotsPerPage}。");
        return ((slot - 1) % Columns, (slot - 1) / Columns);
    }

    /// <summary>栏位格子的中心点，由首格中心与行列间距换算。</summary>
    public static (int X, int Y) CellCenter(int slot, int firstX, int firstY, int columnStep, int rowStep)
    {
        var (column, row) = Cell(slot);
        return (firstX + column * columnStep, firstY + row * rowStep);
    }

    /// <summary>从「奇波小屋 N号」标题里读出 N；前缀不符或没有数字时返回 null。</summary>
    public static int? ParsePageName(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var compact = new string(title.Where(c => !char.IsWhiteSpace(c) && c != '\u00A0').ToArray());
        if (!compact.StartsWith(PageNamePrefix, StringComparison.Ordinal)) return null;
        var digits = 0;
        var value = 0;
        foreach (var raw in compact.AsSpan(PageNamePrefix.Length))
        {
            // 文字识别偶尔给出全角数字，一并接受。
            var c = raw is >= '\uFF10' and <= '\uFF19' ? (char)(raw - '\uFF10' + '0') : raw;
            if (c is < '0' or > '9') break;
            digits++;
            value = value * 10 + (c - '0');
            if (value > MaxPage) return null;
        }
        return digits == 0 || value < 1 ? null : value;
    }

    /// <summary>校验区间与轮次；返回错误提示，null 表示可用。</summary>
    public static string? Validate(int startPage, int startSlot, int endPage, int endSlot, int rounds)
    {
        if (startPage is < 1 or > MaxPage || endPage is < 1 or > MaxPage) return $"小屋号应在 1 至 {MaxPage}。";
        if (startSlot is < 1 or > SlotsPerPage || endSlot is < 1 or > SlotsPerPage) return $"栏位应在 1 至 {SlotsPerPage}。";
        if (new FarmSlot(endPage, endSlot).GlobalIndex < new FarmSlot(startPage, startSlot).GlobalIndex)
            return "结束栏位不能早于起始栏位。";
        if (rounds is < MinRounds or > MaxRounds) return $"单只刷取轮次应在 {MinRounds} 至 {MaxRounds}。";
        return null;
    }
}
