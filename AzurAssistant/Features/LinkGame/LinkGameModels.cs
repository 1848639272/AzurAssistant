using AzurAssistant.Contracts;

namespace AzurAssistant.Features.LinkGame;

/// <summary>Reference layout constants for the 1920x1080 奇波好伙伴 board.</summary>
public static class LinkGameLayout
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;

    // Wooden board interior where tiles are placed.
    public const int BoardLeft = 520;
    public const int BoardRight = 1400;
    public const int BoardTop = 205;
    public const int BoardBottom = 888;

    // Board tan background RGB(202, 173, 120).
    public const int BoardBgR = 202;
    public const int BoardBgG = 173;
    public const int BoardBgB = 120;
}

public sealed record LinkGridGeometry(int Rows, int Cols, double OriginCenterX, double OriginCenterY,
    double StepX, double StepY, int TileWidth, int TileHeight)
{
    public ClientPoint GetCellCenter(int row, int col) => new(
        (int)Math.Round(OriginCenterX + col * StepX),
        (int)Math.Round(OriginCenterY + row * StepY));

    public (int Left, int Top, int Width, int Height) GetCellRect(int row, int col)
    {
        var center = GetCellCenter(row, col);
        return (center.X - TileWidth / 2, center.Y - TileHeight / 2, TileWidth, TileHeight);
    }
}

public sealed record LinkTile(int Row, int Col, int TypeId, ClientPoint Center, bool IsSelected, bool IsHovered);

public sealed record LinkBoardSnapshot(LinkGridGeometry Grid, IReadOnlyList<LinkTile> Tiles, int[,] TypeGrid)
{
    public int SelectedCount => Tiles.Count(tile => tile.IsSelected);

    public bool HasTileAt(int row, int col) =>
        row >= 0 && row < Grid.Rows && col >= 0 && col < Grid.Cols && TypeGrid[row, col] >= 0;
}

public sealed record LinkPair(LinkTile First, LinkTile Second, int Turns, int ManhattanDistance)
{
    public (int R1, int C1, int R2, int C2) CanonicalKey =>
        First.Row < Second.Row || (First.Row == Second.Row && First.Col <= Second.Col)
            ? (First.Row, First.Col, Second.Row, Second.Col)
            : (Second.Row, Second.Col, First.Row, First.Col);
}

/// <summary>Human-like pacing and contention detection parameters (~25-45s for a 52-tile board).</summary>
public sealed record LinkGameTiming
{
    public TimeSpan IdleProbeInterval { get; init; } = TimeSpan.FromMilliseconds(450);
    public int InitialScanMinMs { get; init; } = 650;
    public int InitialScanMaxMs { get; init; } = 1150;
    public int AdjacentThinkMinMs { get; init; } = 220;
    public int AdjacentThinkMaxMs { get; init; } = 420;
    public int EasyThinkMinMs { get; init; } = 340;
    public int EasyThinkMaxMs { get; init; } = 650;
    public int HardThinkMinMs { get; init; } = 520;
    public int HardThinkMaxMs { get; init; } = 950;
    public int InterClickMinMs { get; init; } = 70;
    public int InterClickMaxMs { get; init; } = 160;
    public int PostPairSettleMinMs { get; init; } = 140;
    public int PostPairSettleMaxMs { get; init; } = 220;
    public int RescanPauseMinMs { get; init; } = 350;
    public int RescanPauseMaxMs { get; init; } = 750;
    public int PointerContentionPixels { get; init; } = 16;
    public HumanClickOptions ClickOptions { get; init; } = HumanClickOptions.Default;

    public static LinkGameTiming Default { get; } = new();
}
