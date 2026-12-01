using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace SamaLcd.Themes;

/// <summary>
/// A block of text laid out in rows and columns (LCARS number panels, tables, readouts) drawn as one layer.
/// <see cref="Text"/> holds one line per row; cells on a line are separated by spaces.
/// A cell can show a live value with a token such as {CPULOAD} or {GPUTEMP}.
/// X/Y is the top-left corner. Rows and columns are numbered from 1.
///
/// Script functions (all row/column numbers start at 1):
///   setCell(row, col, value)   getCell(row, col)
///   setRowColor(row, color)    setCellColor(row, col, color)   color null = back to normal
///   clearColors()              scramble(count)                  rows, columns
/// </summary>
public sealed class GridElement : Element
{
    /// <summary>One line per row, cells separated by spaces.</summary>
    public string Text { get; set; } = "";
    public FontSpec Font { get; set; } = new();
    /// <summary>How text sits inside each column.</summary>
    public TextAlign ColumnAlign { get; set; } = TextAlign.Right;
    /// <summary>Space between columns in pixels.</summary>
    public float ColumnGap { get; set; } = 16;
    /// <summary>Every column this wide (pixels); empty = as wide as its widest cell.</summary>
    public float? ColumnWidth { get; set; }
    /// <summary>Extra space between rows in pixels (negative = tighter).</summary>
    public float RowGap { get; set; }
    /// <summary>Rows drawn in <see cref="HighlightColor"/>, e.g. "4-6, 9".</summary>
    public string? HighlightRows { get; set; }
    public string? HighlightColor { get; set; }

    // ---- set by scripts while the theme runs (not saved)

    [JsonIgnore] public Dictionary<int, string> RowColors { get; } = [];
    [JsonIgnore] public Dictionary<(int Row, int Col), string> CellColors { get; } = [];

    // ---- cells (parsed from Text, cached)

    private string? _parsedText;
    private List<string[]> _cells = [];

    /// <summary>The cells, row by row (0-based).</summary>
    public IReadOnlyList<string[]> Cells()
    {
        if (!ReferenceEquals(_parsedText, Text))
        {
            _parsedText = Text;
            _cells = (Text ?? "").Replace("\r", "").Split('\n')
                .Select(l => l.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                .ToList();
            // drop trailing empty lines
            while (_cells.Count > 0 && _cells[^1].Length == 0) _cells.RemoveAt(_cells.Count - 1);
        }
        return _cells;
    }

    [JsonIgnore] public int Rows => Cells().Count;
    [JsonIgnore] public int Columns => Cells().Count == 0 ? 0 : Cells().Max(r => r.Length);

    public string GetCell(int row, int col)
    {
        var cells = Cells();
        return row >= 1 && row <= cells.Count && col >= 1 && col <= cells[row - 1].Length ? cells[row - 1][col - 1] : "";
    }

    public void SetCell(int row, int col, object? value)
    {
        if (row < 1 || col < 1 || row > 500 || col > 100) return;
        string text = value switch
        {
            null => "",
            double d when d == Math.Floor(d) && Math.Abs(d) < 1e15 => d.ToString("0", CultureInfo.InvariantCulture),
            double d => d.ToString("0.##", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
        // spaces would split the cell; a no-break space looks the same
        text = text.Replace(' ', ' ').Replace('\t', ' ').Replace("\r", "").Replace('\n', ' ');
        if (text.Length == 0) text = " ";

        var rows = Cells().Select(r => r.ToList()).ToList();
        while (rows.Count < row) rows.Add([]);
        var cells = rows[row - 1];
        while (cells.Count < col) cells.Add(" ");
        cells[col - 1] = text;
        SetRows(rows);
    }

    private void SetRows(List<List<string>> rows)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.AppendJoin(' ', rows[i]);
        }
        Text = sb.ToString();
    }

    public void SetRowColor(int row, string? color)
    {
        if (string.IsNullOrEmpty(color)) RowColors.Remove(row);
        else RowColors[row] = color;
    }

    public void SetCellColor(int row, int col, string? color)
    {
        if (string.IsNullOrEmpty(color)) CellColors.Remove((row, col));
        else CellColors[(row, col)] = color;
    }

    public void ClearColors()
    {
        RowColors.Clear();
        CellColors.Clear();
    }

    /// <summary>Replace the digits of <paramref name="count"/> random cells with new random digits
    /// (same length, so the layout stays put). Cells with live values ({...}) are left alone.</summary>
    public void Scramble(int count)
    {
        var rows = Cells().Select(r => r.ToList()).ToList();
        var candidates = new List<(int R, int C)>();
        for (int r = 0; r < rows.Count; r++)
            for (int c = 0; c < rows[r].Count; c++)
                if (!rows[r][c].Contains('{') && rows[r][c].Any(char.IsAsciiDigit)) candidates.Add((r, c));
        if (candidates.Count == 0) return;
        for (int i = 0; i < count; i++)
        {
            var (r, c) = candidates[Random.Shared.Next(candidates.Count)];
            var chars = rows[r][c].ToCharArray();
            for (int k = 0; k < chars.Length; k++)
                if (char.IsAsciiDigit(chars[k])) chars[k] = (char)('0' + Random.Shared.Next(10));
            rows[r][c] = new string(chars);
        }
        SetRows(rows);
    }

    /// <summary>Is row (1-based) listed in <see cref="HighlightRows"/>?</summary>
    public bool IsHighlighted(int row)
    {
        if (string.IsNullOrWhiteSpace(HighlightRows)) return false;
        foreach (var part in HighlightRows.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split('-');
            if (ends.Length == 1 && int.TryParse(ends[0], out var one) && one == row) return true;
            if (ends.Length == 2 && int.TryParse(ends[0], out var a) && int.TryParse(ends[1], out var b)
                && row >= Math.Min(a, b) && row <= Math.Max(a, b)) return true;
        }
        return false;
    }

    /// <summary>Color of a cell (1-based): cell color, then row color, then highlight, then font color.</summary>
    public string CellColor(int row, int col) =>
        CellColors.TryGetValue((row, col), out var cc) ? cc
        : RowColors.TryGetValue(row, out var rc) ? rc
        : HighlightColor != null && IsHighlighted(row) ? HighlightColor
        : Font.Color;
}
