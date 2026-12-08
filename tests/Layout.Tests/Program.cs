using System;
using System.Linq;
using Flow.Launcher.Plugin.WindowManager.Helpers;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
static LayoutSpec Parse(string command)
{
    Check(LayoutSpec.TryParse(command, out var spec), command);
    return spec;
}
var work = new LayoutRect(-1921, -30, 0, 1019);
foreach (int n in new[] {2, 3, 4, 5})
{
    var cells = Parse($"Columns {n}").Cells(work, n);
    Check(cells.Count == n && cells.First().Left == work.Left && cells.Last().Right == work.Right, "Column coverage");
    Check(cells.All(c => c.Top == work.Top && c.Bottom == work.Bottom), "Full height");
    Check(cells.Zip(cells.Skip(1)).All(pair => pair.First.Right == pair.Second.Left), "No pixel gaps");
    Check(cells.Max(c => c.Width) - cells.Min(c => c.Width) <= 1, "Equal widths");
}
var rows = Parse("rows auto").Cells(work, 4);
Check(rows.Count == 4 && rows.All(c => c.Width == work.Width) && rows.Last().Bottom == work.Bottom, "Rows auto");
Check(rows.Zip(rows.Skip(1)).All(p => p.First.Bottom == p.Second.Top), "Row continuity");
Check(Parse("columns auto").Cells(work, 7).Count == 7, "Auto columns");
Check(Parse("grid 2x3").Cells(work, 8).Count == 6, "Grid capacity");
var grid = Parse("grid 2 × 3").Cells(work, 6);
Check(grid[0].Right == grid[1].Left && grid[0].Bottom == grid[2].Top && grid[5].Bottom == work.Bottom, "Grid order");
Check(Parse("columns 4").Cells(work, 2).Count == 2, "Empty cells");
Check(Parse("columns auto").Cells(work, 0).Count == 0, "Empty desktop");
Check(Parse("layout restore").Restore, "Undo");
foreach (string invalid in new[] {"grid 0x3", "grid 20x20", "columns -1", "rows 101", "columns 3 extra", "grid 2x", "restore"})
    Check(!LayoutSpec.TryParse(invalid, out _), $"Rejected {invalid}");
try { Parse("columns 3").Cells(new(0, 0, 2, 5), 3); throw new Exception("Tiny work area accepted"); }
catch (ArgumentOutOfRangeException) { }
// Synthetic physical monitor coordinates and measured resize borders at common DPI scales.
// The layout fraction must not change with DPI, only the invisible border compensation.
foreach (int scale in new[] {100, 125, 150, 175, 200})
{
    int border = 8 * scale / 100;
    var scaledWork = new LayoutRect(-2560, 40, 0, 1400);
    var visible = new LayoutRect(-2500, 60, -1800, 700);
    var outer = new LayoutRect(visible.Left - border, visible.Top, visible.Right + border, visible.Bottom + border);
    foreach (string command in new[] {"columns 3", "columns 4", "rows 3", "rows 4", "grid 3x2", "grid 2x3"})
    {
        var spec = Parse(command);
        var cells = spec.Cells(scaledWork, spec.Columns * spec.Rows);
        Check(cells.Sum(c => (long)c.Width * c.Height) == (long)scaledWork.Width * scaledWork.Height, "Full physical work area");
        foreach (var cell in cells)
        {
            var target = cell.OuterBoundsFor(outer, visible);
            Check(target.Left + border == cell.Left && target.Top == cell.Top &&
                target.Right - border == cell.Right && target.Bottom - border == cell.Bottom, $"Frame compensation {scale}%");
        }
    }
    var requested = new LayoutRect(-2560, 40, -1920, 1400);
    Check(requested.Matches(new(-2559, 40, -1920, 1399)), "Rounding tolerance");
    Check(!requested.Matches(new(-2560, 40, -1800, 1400)), "Reject min-size overflow");
}
// Regression: a fixed layout does not require the exact number of open windows.
foreach (int n in new[] {4, 5})
{
    var request = Parse($"columns {n}");
    var requested = request.Cells(work, 3);
    Check(requested.Count == 3 && requested[2].Right < work.Right, "Unused columns remain empty");
    var compact = request.CompactAlternative(3);
    Check(compact.HasValue && compact.Value.Columns == 3, "Compact retry after size rejection");
    Check(compact.Value.Cells(work, 3).Last().Right == work.Right, "Retry covers screen");
    Check(Parse($"rows {n}").CompactAlternative(3)?.Rows == 3, "Rows retry");
}
Check(Parse("columns 3").CompactAlternative(3) == null, "Do not compact full layout");
Check(Parse("grid 2x3").CompactAlternative(3) == null, "Preserve explicit grid shape");
Check(Parse("columns auto").CompactAlternative(3) == null, "Do not retry auto");
// Custom-frame applications need not advertise WS_THICKFRAME.
Check(LayoutVisibility.IsApplication(0, 0, false, true, false), "Titled custom-frame background application");
Check(!LayoutVisibility.IsApplication(0, 0x80, false, true, false), "Exclude tool windows");
Check(!LayoutVisibility.IsApplication(0x40000000, 0, false, true, false), "Exclude child windows");
Check(!LayoutVisibility.IsApplication(0, 0, true, true, false), "Exclude owned background dialogs");
Check(LayoutVisibility.IsApplication(0, 0x40000, true, false, false), "Explicit app window");
Check(LayoutVisibility.IsCurrent(null, false, false), "COM failure with known uncloaked window");
Check(LayoutVisibility.IsCurrent(true, null, false), "DWM failure with verified current desktop");
Check(!LayoutVisibility.IsCurrent(false, false, true), "Do not override other desktop");
Check(!LayoutVisibility.IsCurrent(true, true, true), "Do not include cloaked window");
Check(!LayoutVisibility.IsCurrent(null, null, false), "Fail closed when both checks unavailable");
Check(LayoutVisibility.IsCurrent(null, null, true), "Foreground fallback");
var targetCell = new LayoutRect(0, 0, 400, 900);
Check(new LayoutRect(3, 0, 395, 900).Fits(targetCell), "Accept contained non-exact frame");
Check(!new LayoutRect(0, 0, 500, 900).Fits(targetCell), "Reject real overflow");
Check(!new LayoutRect(100, 0, 300, 900).Fits(targetCell), "Reject misplaced frame");
Check(Parse("here columns 5").OnLauncherMonitor, "Explicit launcher monitor");
Check(Parse("here columns 5").CompactAlternative(3)?.OnLauncherMonitor == true, "Preserve explicit monitor on retry");
Check(Parse("here layout restore").Restore && Parse("here layout restore").OnLauncherMonitor, "Explicit monitor undo");
Check(LayoutVisibility.IsApplication(0x40000, 0, false, false, false), "Titleless resizable app");
Console.WriteLine("All layout, DPI and window discovery regression tests passed.");
