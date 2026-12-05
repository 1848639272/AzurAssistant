using AzurAssistant.Contracts;

namespace AzurAssistant.Features.LinkGame;

/// <summary>
/// Exact Lianliankan solver (at most 2 turns, outer empty ring allowed) with human-like pair scoring.
/// </summary>
public static class LinkGameSolver
{
    public static List<LinkPair> FindValidPairs(LinkBoardSnapshot board)
    {
        var rows = board.Grid.Rows;
        var cols = board.Grid.Cols;
        var occupied = new bool[rows + 2, cols + 2];
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
                occupied[r + 1, c + 1] = board.TypeGrid[r, c] >= 0;

        var byType = new Dictionary<int, List<LinkTile>>();
        foreach (var tile in board.Tiles)
        {
            if (!byType.TryGetValue(tile.TypeId, out var list))
                byType[tile.TypeId] = list = [];
            list.Add(tile);
        }

        var pairs = new List<LinkPair>();
        foreach (var group in byType.Values)
        {
            for (var i = 0; i < group.Count; i++)
            {
                var a = group[i];
                for (var j = i + 1; j < group.Count; j++)
                {
                    var b = group[j];
                    var turns = MinimumTurns(occupied, rows + 2, cols + 2, a.Row + 1, a.Col + 1, b.Row + 1, b.Col + 1);
                    if (turns >= 0)
                    {
                        var dist = Math.Abs(a.Row - b.Row) + Math.Abs(a.Col - b.Col);
                        pairs.Add(new LinkPair(a, b, turns, dist));
                    }
                }
            }
        }
        return pairs;
    }

    /// <summary>
    /// Chooses a pair that mimics human visual scanning: prefers adjacent / 0-turn / nearby pairs
    /// close to the last cursor position, with gentle randomness so the sequence feels organic.
    /// </summary>
    public static LinkPair? ChooseHumanPair(IReadOnlyList<LinkPair> candidates, LinkGridGeometry grid,
        ClientPoint? lastCursor, IReadOnlySet<(int, int, int, int)>? excludedPairs = null, Random? random = null)
    {
        var rng = random ?? Random.Shared;
        LinkPair? best = null;
        var bestScore = double.MaxValue;
        var tileSpan = Math.Max(1.0, (grid.StepX + grid.StepY) / 2.0);

        foreach (var pair in candidates)
        {
            if (excludedPairs is not null && excludedPairs.Contains(pair.CanonicalKey))
                continue;

            var turnCost = pair.Turns switch { 0 => 0.0, 1 => 1.8, _ => 4.2 };
            var pairDistCost = pair.ManhattanDistance * 0.55;
            double cursorCost = 0;
            if (lastCursor is { } cursor)
            {
                var d1 = double.Hypot(pair.First.Center.X - cursor.X, pair.First.Center.Y - cursor.Y) / tileSpan;
                var d2 = double.Hypot(pair.Second.Center.X - cursor.X, pair.Second.Center.Y - cursor.Y) / tileSpan;
                cursorCost = Math.Min(d1, d2) * 0.35;
            }
            // If one tile in the pair is already clicked/selected, strongly favor completing it.
            var selectedBonus = (pair.First.IsSelected || pair.Second.IsSelected) ? -6.0 : 0.0;
            var score = turnCost + pairDistCost + cursorCost + selectedBonus + rng.NextDouble() * 2.2;
            if (score < bestScore)
            {
                bestScore = score;
                best = pair;
            }
        }

        if (best is null) return null;

        // Order clicks naturally: if one tile is already selected keep it first; otherwise click closer to cursor first.
        if (best.Second.IsSelected && !best.First.IsSelected)
            return best with { First = best.Second, Second = best.First };
        if (!best.First.IsSelected && lastCursor is { } c)
        {
            var d1 = double.Hypot(best.First.Center.X - c.X, best.First.Center.Y - c.Y);
            var d2 = double.Hypot(best.Second.Center.X - c.X, best.Second.Center.Y - c.Y);
            if (d2 + 12 < d1)
                return best with { First = best.Second, Second = best.First };
        }
        return best;
    }

    private static int MinimumTurns(bool[,] occupied, int height, int width, int r1, int c1, int r2, int c2)
    {
        // 0 turns: direct horizontal or vertical line.
        if ((r1 == r2 && ClearHorizontal(occupied, r1, c1, c2))
            || (c1 == c2 && ClearVertical(occupied, c1, r1, r2)))
            return 0;

        // 1 turn: L-shaped path through either corner.
        if (r1 != r2 && c1 != c2)
        {
            if (!occupied[r1, c2] && ClearHorizontal(occupied, r1, c1, c2) && ClearVertical(occupied, c2, r1, r2))
                return 1;
            if (!occupied[r2, c1] && ClearVertical(occupied, c1, r1, r2) && ClearHorizontal(occupied, r2, c1, c2))
                return 1;
        }

        // 2 turns: horizontal bridge row r in [0..height-1].
        for (var r = 0; r < height; r++)
        {
            if (r == r1 || r == r2) continue;
            if (!occupied[r, c1] && !occupied[r, c2]
                && ClearVertical(occupied, c1, r1, r)
                && ClearVertical(occupied, c2, r2, r)
                && ClearHorizontal(occupied, r, c1, c2))
                return 2;
        }

        // 2 turns: vertical bridge col c in [0..width-1].
        for (var c = 0; c < width; c++)
        {
            if (c == c1 || c == c2) continue;
            if (!occupied[r1, c] && !occupied[r2, c]
                && ClearHorizontal(occupied, r1, c1, c)
                && ClearHorizontal(occupied, r2, c2, c)
                && ClearVertical(occupied, c, r1, r2))
                return 2;
        }

        return -1;
    }

    private static bool ClearHorizontal(bool[,] occupied, int row, int c1, int c2)
    {
        var lo = Math.Min(c1, c2);
        var hi = Math.Max(c1, c2);
        for (var c = lo + 1; c < hi; c++)
            if (occupied[row, c]) return false;
        return true;
    }

    private static bool ClearVertical(bool[,] occupied, int col, int r1, int r2)
    {
        var lo = Math.Min(r1, r2);
        var hi = Math.Max(r1, r2);
        for (var r = lo + 1; r < hi; r++)
            if (occupied[r, col]) return false;
        return true;
    }
}
