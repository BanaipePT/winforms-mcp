using System;
using System.Collections.Generic;
using System.Linq;

public static class GridPage
{
    public static Dictionary<string, object?> Read(int totalRows, int totalColumns, int start, int count,
        int[]? columns, IReadOnlyList<string> headers, Func<int, int, string?> cell)
    {
        if (start < 0 || count < 0 || count > 50) throw new ArgumentOutOfRangeException(nameof(start), "Use non-negative start and 0–50 rows.");
        var selected = columns ?? Enumerable.Range(0, Math.Min(totalColumns, 20)).ToArray();
        if (selected.Length > 20 || selected.Any(c => c < 0 || c >= totalColumns))
            throw new ArgumentOutOfRangeException(nameof(columns), "Select up to 20 valid columns.");
        if ((long)selected.Length * count > 250)
            throw new ArgumentOutOfRangeException(nameof(count), "A page may contain at most 250 cells.");
        var rows = new List<Dictionary<string, object?>>();
        for (int r = start; r < Math.Min((long)start + count, totalRows); r++)
            rows.Add(new() { ["rowIndex"] = r, ["cells"] = selected.Select(c => cell(r, c)).ToArray() });
        return new() {
            ["rowCount"] = totalRows, ["columnCount"] = totalColumns,
            ["headers"] = headers, ["columnIndices"] = selected, ["rows"] = rows,
            ["nextRow"] = start + rows.Count < totalRows ? start + rows.Count : null,
            ["access"] = "GridPattern"
        };
    }
}
