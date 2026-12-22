using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Flow.Launcher.Plugin.WindowManager.Helpers;

internal readonly record struct LayoutRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;

    public LayoutRect OuterBoundsFor(LayoutRect outer, LayoutRect visible) => new(
        Left - (visible.Left - outer.Left), Top - (visible.Top - outer.Top),
        Right + (outer.Right - visible.Right), Bottom + (outer.Bottom - visible.Bottom));

    public bool Fits(LayoutRect cell, int tolerance = 8) =>
        Width > 0 && Height > 0 &&
        Math.Abs(Left - cell.Left) <= tolerance && Math.Abs(Top - cell.Top) <= tolerance &&
        Right <= cell.Right + tolerance && Bottom <= cell.Bottom + tolerance;

    public bool Matches(LayoutRect other, int tolerance = 2) =>
        Math.Abs(Left - other.Left) <= tolerance && Math.Abs(Top - other.Top) <= tolerance &&
        Math.Abs(Right - other.Right) <= tolerance && Math.Abs(Bottom - other.Bottom) <= tolerance;
}

internal readonly record struct LayoutSpec(int Columns, int Rows, bool Auto = false, bool Restore = false, bool OnLauncherMonitor = false)
{
    public const int MaxWindows = 100;
    public static bool TryParse(string text, out LayoutSpec spec)
    {
        spec = default;
        text = text.Trim().ToLowerInvariant();
        bool here = text.StartsWith("here ", StringComparison.Ordinal);
        if (here) text = text[5..].TrimStart();
        if (text == "layout restore") { spec = new(0, 0, Restore: true, OnLauncherMonitor: here); return true; }
        var match = Regex.Match(text, @"^(columns|rows)\s+(auto|[0-9]{1,3})$");
        if (match.Success)
        {
            bool columns = match.Groups[1].Value == "columns";
            var size = match.Groups[2].Value;
            if (size == "auto") { spec = new(columns ? 0 : 1, columns ? 1 : 0, true, OnLauncherMonitor: here); return true; }
            if (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1 || n > MaxWindows) return false;
            spec = new(columns ? n : 1, columns ? 1 : n, OnLauncherMonitor: here);
            return true;
        }
        match = Regex.Match(text, @"^grid\s+([0-9]{1,3})\s*[x×]\s*([0-9]{1,3})$");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int c) ||
            !int.TryParse(match.Groups[2].Value, out int r) || c < 1 || r < 1 || c * r > MaxWindows) return false;
        spec = new(c, r, OnLauncherMonitor: here);
        return true;
    }

    // Only reduce unused cells if an application actually refuses the requested size.
    public LayoutSpec? CompactAlternative(int count)
    {
        if (Auto || Restore || count <= 0) return null;
        if (Rows == 1 && count < Columns) return new(count, 1, OnLauncherMonitor: OnLauncherMonitor);
        if (Columns == 1 && count < Rows) return new(1, count, OnLauncherMonitor: OnLauncherMonitor);
        return null;
    }

    public IReadOnlyList<LayoutRect> Cells(LayoutRect work, int count)
    {
        if (Restore || count <= 0) return Array.Empty<LayoutRect>();
        if (Auto && count > MaxWindows) throw new ArgumentOutOfRangeException(nameof(count));
        int c = Columns == 0 ? count : Columns;
        int r = Rows == 0 ? count : Rows;
        if (c < 1 || r < 1 || c > work.Width || r > work.Height || c * r > MaxWindows)
            throw new ArgumentOutOfRangeException(nameof(work), "Layout does not fit the work area.");
        var result = new List<LayoutRect>(Math.Min(count, c * r));
        for (int i = 0; i < Math.Min(count, c * r); i++)
        {
            int x = i % c, y = i / c;
            result.Add(new(
                work.Left + (int)((long)work.Width * x / c),
                work.Top + (int)((long)work.Height * y / r),
                work.Left + (int)((long)work.Width * (x + 1) / c),
                work.Top + (int)((long)work.Height * (y + 1) / r)));
        }
        return result;
    }
}

internal static class LayoutVisibility
{
    // An explicit negative result is authoritative; a failed desktop query is not.
    // If both desktop and cloak information are unavailable, only the foreground
    // window is known to be on the active desktop.
    public static bool IsCurrent(bool? onDesktop, bool? cloaked, bool foreground) =>
        onDesktop != false && cloaked != true &&
        (onDesktop == true || cloaked == false || foreground);

    public static bool IsApplication(int style, int exStyle, bool owned, bool hasTitle, bool foreground)
    {
        const int child = 0x40000000, thickFrame = 0x00040000, tool = 0x80, noActivate = 0x08000000, appWindow = 0x00040000;
        if ((style & child) != 0 || (exStyle & (tool | noActivate)) != 0) return false;
        bool explicitApp = (exStyle & appWindow) != 0;
        return (!owned || explicitApp || foreground) && (hasTitle || explicitApp || foreground || (style & thickFrame) != 0);
    }
}
