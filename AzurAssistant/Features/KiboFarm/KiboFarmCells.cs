namespace AzurAssistant.Features.KiboFarm;

/// <summary>
/// 奇波栏位的点击坐标，全部按固定几何算，**不做「现在停在顶部还是底部」的识别**。
/// 依据两条实机确认的游戏机制：
/// 1. 点击右侧奇波图标后，左侧上阵列表必定停在该奇波所在小屋的顶部；
/// 2. 在列表内往上拖一次（四分之一屏以上）必定夹在底部，之后不再移动。
/// 于是坐标只有两套，都由实测得出：
/// · 顶部状态：格子中心 y = FirstCellY + 行 × RowStep，覆盖 1–20 号栏位；
/// · 底部状态：最后一行都落在 BottomLastCellY（819），往上每行减一个 RowStep，共 5 行。
/// 21–30 号栏位落在底部状态，具体行号取决于本页奇波占了几行（见 <see cref="CellPoint"/>）。
/// 运行时唯一还要看像素的地方是「这一格是不是空底座」，用来跳过没有奇波的栏位。
/// </summary>
public static class KiboFarmCells
{
    /// <summary>顶部状态能点到的最后一栏（5 行 × 5 列，实机顶部只露出 4 行，这里按 5 行留足）。</summary>
    public const int TopAnchorLastCell = KiboFarmPlan.Columns * 4;
    /// <summary>满 6 行时，底部状态最后一行的第一栏。</summary>
    public const int BottomLastRowFirstCell = KiboFarmPlan.SlotsPerPage - KiboFarmPlan.Columns + 1;
    /// <summary>本页满 6 行时，21–25 号是底部状态的倒数第二行。</summary>
    public const int FullPageRows = 6;

    /// <summary>顶部状态：第 (cell−1)/5 行。</summary>
    public static (int X, int Y) TopAnchoredCell(KiboFarmGrid grid, int cell)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cell, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cell, TopAnchorLastCell);
        return (ColumnX(grid, cell), grid.FirstCellY + (cell - 1) / KiboFarmPlan.Columns * grid.RowStep);
    }

    /// <summary>底部状态：最后一行在 <see cref="KiboFarmGrid.BottomLastCellY"/>，往上每行减一个行距。</summary>
    public static (int X, int Y) BottomAnchoredCell(KiboFarmGrid grid, int cell)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cell, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cell, KiboFarmPlan.SlotsPerPage);
        var rowsFromBottom = (KiboFarmPlan.SlotsPerPage - cell) / KiboFarmPlan.Columns;
        return (ColumnX(grid, cell), grid.BottomLastCellY - rowsFromBottom * grid.RowStep);
    }

    /// <summary>底部状态最后一行的格子中心 y。</summary>
    public static int BottomLastRowY(KiboFarmGrid grid) => grid.BottomLastCellY;

    /// <summary>底部状态倒数第二行的格子中心 y。</summary>
    public static int BottomSecondLastRowY(KiboFarmGrid grid) => grid.BottomLastCellY - grid.RowStep;

    /// <summary>
    /// 某栏位的点击坐标；<paramref name="rows"/> 是本页奇波占的行数。
    /// 返回 null 表示这一栏在本页根本不存在（本页奇波不够填到这一栏）。
    /// </summary>
    public static (int X, int Y)? CellPoint(KiboFarmGrid grid, int cell, int rows)
    {
        if (cell is < 1 or > KiboFarmPlan.SlotsPerPage) return null;
        // 本页连这一栏都没有：奇波是 1、2、3… 顺序填的，所以只要行数不够就一定是空的。
        if ((cell - 1) / KiboFarmPlan.Columns >= rows) return null;
        if (cell <= TopAnchorLastCell) return TopAnchoredCell(grid, cell);
        // 满 6 行：底部状态的最后一行是 26–30，21–25 在倒数第二行。
        if (rows >= FullPageRows) return BottomAnchoredCell(grid, cell);
        // 只有 5 行（或更少）：本页最后一行就是第 rows 行，21–25 号就落在最后一行；
        // 26–30 号只会在 6 行时才存在，上面已经拦掉了。
        return (ColumnX(grid, cell), grid.BottomLastCellY - (rows - 1 - (cell - 1) / KiboFarmPlan.Columns) * grid.RowStep);
    }

    private static int ColumnX(KiboFarmGrid grid, int cell) =>
        grid.FirstCellX + (cell - 1) % KiboFarmPlan.Columns * grid.ColumnStep;
}
