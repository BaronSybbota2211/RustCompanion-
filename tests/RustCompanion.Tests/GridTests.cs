using RustCompanion.Core.RustPlus;
using Xunit;

namespace RustCompanion.Tests;

/// <summary>Проверка квадратов карты по формуле игры (PositionToGridCoord): клетка 1024/7 м, столбец = floor(x/клетка), строка = floor((размер − y)/клетка), номера сверху вниз с 0.</summary>
public class GridFormulaTests
{
    private static string Reference(double x, double y, int size)
    {
        var col = (int)Math.Floor(x * 7.0 / 1024.0);
        var row = (int)Math.Floor((size - y) * 7.0 / 1024.0);
        return RpGrid.Letters(col) + row;
    }

    [Fact] public void CellSize_IsExactlyOneSeventhOf1024() => Assert.Equal(1024.0 / 7.0, RpGrid.CellSize, 12);

    [Theory]
    [InlineData(0, "A")] [InlineData(25, "Z")] [InlineData(26, "AA")] [InlineData(27, "AB")] [InlineData(51, "AZ")] [InlineData(52, "BA")]
    public void Letters_AreBijectiveBase26(int index, string expected) => Assert.Equal(expected, RpGrid.Letters(index));

    [Fact]
    public void PointsOnA4500Map_FollowTheTopLeftAnchoredGrid()
    {
        Assert.Equal("AA3", RpGrid.Cell(26 * RpGrid.CellSize + 1, 3999, 4500));     // 501 м от верхнего края = 3-й ряд (floor 3,42)
        Assert.Equal("AA0", RpGrid.Cell(26 * RpGrid.CellSize + 1, 4499, 4500));
        Assert.Equal("A0", RpGrid.Cell(1, 3999, 4000));
        Assert.Equal("K12", RpGrid.Cell(10 * RpGrid.CellSize + 5, 4000 - (12 * RpGrid.CellSize + 5), 4000));
    }

    [Fact]
    public void MapCorners_AndEdges_AreInsideTheGrid()
    {
        const int size = 4000; var last = (int)Math.Ceiling(size / RpGrid.CellSize) - 1;            // 28 клеток: A…AB, ряды 0…27 (последняя клетка неполная)
        Assert.Equal("A0", RpGrid.Cell(0, size, size));                                              // левый верхний угол
        Assert.Equal(RpGrid.Letters(last) + "0", RpGrid.Cell(size, size, size));                    // правый верхний
        Assert.Equal("A" + last, RpGrid.Cell(0, 0, size));                                           // левый нижний
        Assert.Equal(RpGrid.Letters(last) + last, RpGrid.Cell(size, 0, size));                      // правый нижний
        Assert.Equal("AB27", RpGrid.Cell(size - 0.01, 0.01, size));
    }

    [Fact]
    public void OutsidePoints_AndMissingData_GiveNull()
    {
        Assert.Null(RpGrid.Cell(-0.001, 10, 4000)); Assert.Null(RpGrid.Cell(10, -0.001, 4000));
        Assert.Null(RpGrid.Cell(4000.001, 10, 4000)); Assert.Null(RpGrid.Cell(10, 4000.001, 4000));
        Assert.Null(RpGrid.Cell(10, 10, 0)); Assert.Null(RpGrid.Cell(10, 10, -5)); Assert.Null(RpGrid.Cell(null, null, 4000));
    }

    [Fact]
    public void CellsJustInsideAndOutsideABoundary_DifferByOne()
    {
        const int size = 4000; var c = RpGrid.CellSize;
        Assert.Equal("C5", RpGrid.Cell(3 * c - 0.01, size - (5 * c + 0.01), size));
        Assert.Equal("D5", RpGrid.Cell(3 * c + 0.01, size - (5 * c + 0.01), size));
        Assert.Equal("D4", RpGrid.Cell(3 * c + 0.01, size - (5 * c - 0.01), size));
    }

    [Fact]
    public void MatchesTheGameFormula_OnManySizesAndPoints()
    {
        foreach (var size in new[] { 1000, 2000, 3000, 3500, 4000, 4250, 4500, 5000, 6000 })
            for (var x = 0.7; x < size; x += 83.3)
                for (var y = 0.9; y <= size; y += 79.1)
                    Assert.Equal(Reference(x, y, size), RpGrid.Cell(x, y, size));
    }
}
