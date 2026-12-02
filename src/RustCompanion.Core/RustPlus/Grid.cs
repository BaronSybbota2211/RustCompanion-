using System.Text;

namespace RustCompanion.Core.RustPlus;

/// <summary>
/// Квадраты карты Rust. Формула игры (PositionToGridCoord): клетка = 1024/7 ≈ 146,2857 м; столбец = floor(x / клетка) (буквы A…Z, AA… слева направо),
/// строка = floor((размер − y) / клетка), то есть номера идут сверху вниз начиная с 0, а сетка привязана к левому верхнему углу мира.
/// Последняя неполная клетка (остаток карты) тоже считается клеткой, поэтому число клеток = округление вверх.
/// </summary>
public static class RpGrid
{
    public const double CellSize = 1024.0 / 7.0;

    public static string Letters(int index)
    {
        var sb = new StringBuilder(); index++;
        while (index > 0) { index--; sb.Insert(0, (char)('A' + index % 26)); index /= 26; }
        return sb.ToString();
    }

    /// <summary>Квадрат вида «K12» или null, если координат/размера карты нет либо точка вне карты.</summary>
    public static string? Cell(double? x, double? y, int? mapSize)
    {
        if (x is null || y is null || mapSize is not > 0) return null;
        if (x < 0 || y < 0 || x > mapSize || y > mapSize) return null;
        var cells = (int)Math.Ceiling(mapSize.Value / CellSize);
        var col = Math.Clamp((int)Math.Floor(x.Value / CellSize), 0, cells - 1);
        var row = Math.Clamp((int)Math.Floor((mapSize.Value - y.Value) / CellSize), 0, cells - 1);
        return Letters(col) + row;
    }
}
