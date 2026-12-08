using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Flow.Launcher.Plugin.WindowManager.Helpers;

internal static class WindowLayout
{
    private static readonly object Gate = new();
    private static readonly Dictionary<(IntPtr Monitor, Guid Desktop), List<Snapshot>> History = new();
    private static readonly int OwnProcess = Environment.ProcessId;
    private const uint NoActivateNoZOrder = 0x0010 | 0x0004;
    private const uint DefaultToNearest = 2;
    private static IntPtr _launcherWindow;

    public static void RememberLauncherWindow()
    {
        var hwnd = GetForegroundWindow();
        if (GetWindowThreadProcessId(hwnd, out uint pid) != 0 && pid == OwnProcess)
            Interlocked.Exchange(ref _launcherWindow, hwnd);
    }

    public static IntPtr InvocationWindow()
    {
        RememberLauncherWindow();
        var launcher = Interlocked.CompareExchange(ref _launcherWindow, IntPtr.Zero, IntPtr.Zero);
        if (GetWindowThreadProcessId(launcher, out uint pid) != 0 && pid == OwnProcess) return launcher;
        return GetForegroundWindow();
    }

    private sealed record Snapshot(IntPtr Handle, uint Process, uint Thread, Placement Placement);
    private sealed record Candidate(IntPtr Handle, uint Process, uint Thread, LayoutRect Bounds);
    internal readonly record struct Outcome(string Message, bool Warning);
    private readonly record struct PassResult(int Exact, int Adjusted, int Failed, int SizeRejected);
    private enum MoveResult { Exact, Adjusted, Rejected, Failed }

    public static bool IsExternalForeground(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && IsWindow(hwnd) && IsWindowVisible(hwnd) &&
        GetWindowThreadProcessId(hwnd, out uint pid) != 0 && pid != OwnProcess && !IsShell(hwnd);

    public static Outcome Execute(LayoutSpec spec, IntPtr foreground, IntPtr invocation, Action<string> report)
    {
        lock (Gate)
        {
            IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
            if (previous == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            IVirtualDesktopManager? desktop = null;
            try
            {
                try
                {
                    desktop = (IVirtualDesktopManager)Activator.CreateInstance(
                        Type.GetTypeFromCLSID(new Guid("AA509086-5CA9-4C25-8F95-589D3C07B48A"), true)!)!;
                }
                catch (COMException ex)
                {
                    report($"Virtual desktop service unavailable (0x{ex.HResult:X8}); using visible uncloaked windows.");
                }

                // Preserve the same foreground-monitor behavior as the original commands.
                // If focus returns to the shell rather than an application, use the launcher
                // window captured before hiding it; never guess the primary display.
                if (!IsExternalForeground(foreground)) foreground = IntPtr.Zero;
                if (foreground != IntPtr.Zero && !IsCurrent(foreground, desktop, true)) foreground = IntPtr.Zero;
                IntPtr monitor = spec.OnLauncherMonitor && IsWindow(invocation)
                    ? MonitorFromWindow(invocation, DefaultToNearest)
                    : foreground != IntPtr.Zero ? WindowMonitor(foreground, DefaultToNearest)
                    : IsWindow(invocation) ? MonitorFromWindow(invocation, DefaultToNearest) : IntPtr.Zero;
                if (monitor == IntPtr.Zero) return new("No target monitor found. Activate an application and try again.", true);
                var info = new MonitorInformation { Size = Marshal.SizeOf<MonitorInformation>() };
                if (!GetMonitorInfo(monitor, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var work = info.Work.ToLayoutRect();
                var candidates = new List<Candidate>();
                var skipped = new Dictionary<string, int>();
                void Skip(string reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
                if (!EnumWindows((hwnd, parameter) =>
                {
                    uint thread = GetWindowThreadProcessId(hwnd, out uint process);
                    if (thread == 0 || process == OwnProcess || IsShell(hwnd)) return true;
                    if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                    if (WindowMonitor(hwnd, 0) != monitor) return true;
                    if (!IsApplication(hwnd, hwnd == foreground)) { Skip("not application"); return true; }
                    if (!IsCurrent(hwnd, desktop, hwnd == foreground)) { Skip("other desktop or cloaked"); return true; }
                    if (ReadFrame(hwnd, out _, out var visible, out _))
                        candidates.Add(new(hwnd, process, thread, visible));
                    else Skip("no bounds");
                    return true;
                }, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());

                var desktopId = DesktopId(foreground, desktop);
                if (desktopId == Guid.Empty)
                    desktopId = candidates.Select(c => DesktopId(c.Handle, desktop)).FirstOrDefault(id => id != Guid.Empty);
                var key = (monitor, desktopId);
                report($"Target monitor {monitor}; work {work}; foreground {foreground}; desktop {desktopId}; " +
                    $"{candidates.Count} candidate(s); excluded: {string.Join(", ", skipped.Select(p => $"{p.Key}={p.Value}"))}");

                if (spec.Restore)
                {
                    if (!History.TryGetValue(key, out var saved)) return new("No saved layout on this monitor and desktop.", true);
                    var remaining = new List<Snapshot>();
                    int restored = 0;
                    foreach (var item in saved)
                    {
                        if (!SameWindow(item)) continue;
                        if (!IsCurrent(item.Handle, desktop, item.Handle == foreground) ||
                            WindowMonitor(item.Handle, 0) != monitor || !Restore(item))
                        { remaining.Add(item); continue; }
                        restored++;
                    }
                    if (remaining.Count == 0) History.Remove(key); else History[key] = remaining;
                    return new($"Restored {restored} window(s); {remaining.Count} unavailable or failed.", remaining.Count > 0);
                }

                if (candidates.Count == 0) return new("No eligible windows on this monitor and desktop. See Flow Launcher log for exclusions.", true);
                var cells = spec.Cells(work, candidates.Count);
                // When there are more windows than cells, include the active application and
                // then the topmost candidates; arrange the selected set spatially.
                var selected = candidates.OrderByDescending(c => c.Handle == foreground).Take(cells.Count);
                var ordered = (spec.Columns == 1 || spec.Rows > 1
                    ? selected.OrderBy(w => w.Bounds.Top).ThenBy(w => w.Bounds.Left)
                    : selected.OrderBy(w => w.Bounds.Left).ThenBy(w => w.Bounds.Top))
                    .ThenBy(w => w.Handle.ToInt64()).ToList();

                var originals = new Dictionary<IntPtr, Snapshot>();
                var undo = new Dictionary<IntPtr, Snapshot>();
                PassResult Apply(IReadOnlyList<LayoutRect> targets)
                {
                    int exact = 0, adjusted = 0, failed = 0, rejected = 0;
                    for (int i = 0; i < targets.Count; i++)
                    {
                        var item = ordered[i];
                        if (GetWindowThreadProcessId(item.Handle, out uint process) != item.Thread ||
                            process != item.Process || !IsWindowVisible(item.Handle) || IsIconic(item.Handle) ||
                            !IsCurrent(item.Handle, desktop, item.Handle == foreground) || WindowMonitor(item.Handle, 0) != monitor)
                        { failed++; report($"Window {item.Handle} no longer eligible."); continue; }
                        if (!originals.TryGetValue(item.Handle, out var original))
                        {
                            var placement = new Placement { Length = Marshal.SizeOf<Placement>() };
                            if (!GetWindowPlacement(item.Handle, ref placement))
                            { failed++; report($"GetWindowPlacement failed for {item.Handle}."); continue; }
                            original = new Snapshot(item.Handle, item.Process, item.Thread, placement);
                            originals.Add(item.Handle, original);
                        }
                        if (!IsZoomed(item.Handle) && ReadFrame(item.Handle, out _, out var current, out _) &&
                            targets[i].Matches(current))
                        { exact++; continue; }

                        // Store undo before any mutation, including restoring a maximized window.
                        undo[item.Handle] = original;
                        if (IsZoomed(item.Handle))
                        {
                            var normal = original.Placement;
                            normal.ShowCmd = 4;
                            normal.Flags = 0;
                            SetWindowPlacement(item.Handle, ref normal);
                        }
                        var result = IsZoomed(item.Handle) ? MoveResult.Failed : Move(item.Handle, targets[i], report);
                        if (result == MoveResult.Exact) { exact++; continue; }
                        if (result == MoveResult.Adjusted) { adjusted++; continue; }
                        if (Restore(original)) undo.Remove(item.Handle);
                        failed++;
                        if (result == MoveResult.Rejected) rejected++;
                        report($"Window {item.Handle}: {result}; requested {targets[i]}.");
                    }
                    return new(exact, adjusted, failed, rejected);
                }

                PassResult pass;
                bool compact = false;
                try
                {
                    pass = Apply(cells);
                    if (pass.SizeRejected > 0 && spec.CompactAlternative(ordered.Count) is { } alternative)
                    {
                        compact = true;
                        report($"Some windows rejected narrow cells; retrying with {ordered.Count} occupied cells.");
                        pass = Apply(alternative.Cells(work, ordered.Count));
                    }
                }
                finally
                {
                    if (undo.Count > 0) History[key] = undo.Values.ToList();
                }
                int untouched = candidates.Count - ordered.Count;
                string message = $"Arranged {pass.Exact + pass.Adjusted}/{ordered.Count} window(s)" +
                    (compact ? $" using {ordered.Count} cells (minimum-size constraint)" : "") +
                    $"; {pass.Adjusted} adjusted, {pass.Failed} failed, {untouched} extra unchanged.";
                return new(message, compact || pass.Adjusted > 0 || pass.Failed > 0);
            }
            finally
            {
                try { if (desktop != null) Marshal.ReleaseComObject(desktop); }
                finally { SetThreadDpiAwarenessContext(previous); }
            }
        }
    }

    private static bool SameWindow(Snapshot item) =>
        GetWindowThreadProcessId(item.Handle, out uint process) == item.Thread && process == item.Process;
    private static bool Restore(Snapshot item)
    {
        if (!SameWindow(item)) return false;
        var placement = item.Placement;
        return SetWindowPlacement(item.Handle, ref placement);
    }

    private static Guid DesktopId(IntPtr hwnd, IVirtualDesktopManager? desktop)
    {
        try
        {
            return hwnd != IntPtr.Zero && desktop != null &&
                desktop.GetWindowDesktopId(hwnd, out Guid id) >= 0 ? id : Guid.Empty;
        }
        catch (COMException) { return Guid.Empty; }
    }

    private static bool IsCurrent(IntPtr hwnd, IVirtualDesktopManager? desktop, bool foreground)
    {
        bool? current = null;
        try
        {
            if (desktop != null && desktop.IsWindowOnCurrentVirtualDesktop(hwnd, out bool onDesktop) >= 0)
                current = onDesktop;
        }
        catch (COMException) { /* The documented DWM visibility fallback below still applies. */ }
        bool? cloaked = DwmGetWindowAttribute(hwnd, 14, out int flags, sizeof(int)) >= 0 ? flags != 0 : null;
        return LayoutVisibility.IsCurrent(current, cloaked, foreground);
    }

    private static bool IsShell(IntPtr hwnd)
    {
        if (hwnd == GetShellWindow() || hwnd == GetDesktopWindow()) return true;
        var name = new StringBuilder(128);
        GetClassName(hwnd, name, name.Capacity);
        return name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    private static bool IsApplication(IntPtr hwnd, bool foreground) =>
        LayoutVisibility.IsApplication(GetWindowLong(hwnd, -16), GetWindowLong(hwnd, -20),
            GetWindow(hwnd, 4) != IntPtr.Zero, GetWindowTextLength(hwnd) > 0, foreground);

    private static IntPtr WindowMonitor(IntPtr hwnd, uint fallback)
    {
        if (ReadFrame(hwnd, out _, out var visible, out _))
        {
            var rect = NativeRect.FromLayoutRect(visible);
            return MonitorFromRect(ref rect, fallback);
        }
        return MonitorFromWindow(hwnd, fallback);
    }

    private static MoveResult Move(IntPtr hwnd, LayoutRect cell, Action<string> report)
    {
        bool positioned = false;
        LayoutRect last = default;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (!ReadFrame(hwnd, out var outer, out var visible, out bool measured)) return MoveResult.Failed;
            last = visible;
            if (cell.Matches(visible) && measured) return MoveResult.Exact;
            if (cell.Matches(visible) && !measured)
            {
                Thread.Sleep(35);
                continue;
            }

            // DWM frame is optional. If it is unavailable or inconsistent, use the same
            // Win32 outer-rectangle positioning approach as the upstream commands.
            var target = measured ? cell.OuterBoundsFor(outer, visible) : cell;
            if (target.Width <= 0 || target.Height <= 0) return MoveResult.Failed;
            if (!SetWindowPos(hwnd, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height, NoActivateNoZOrder))
            {
                report($"SetWindowPos failed for {hwnd} (Win32 {Marshal.GetLastWin32Error()}).");
                return MoveResult.Failed;
            }
            positioned = true;
            // Another process may update its non-client frame after SetWindowPos returns.
            // DwmFlush is not a prerequisite and does not guarantee another app's frame.
            Thread.Sleep(35);
        }
        if (!ReadFrame(hwnd, out _, out last, out bool finalMeasured)) return MoveResult.Failed;
        if (cell.Matches(last)) return finalMeasured ? MoveResult.Exact : MoveResult.Adjusted;
        if (positioned && last.Fits(cell))
        {
            report($"Window {hwnd} accepted a contained, non-exact frame {last} for {cell}.");
            return MoveResult.Adjusted;
        }
        report($"Window {hwnd} actual frame {last} does not fit {cell}.");
        return positioned ? MoveResult.Rejected : MoveResult.Failed;
    }

    private static bool ReadFrame(IntPtr hwnd, out LayoutRect outer, out LayoutRect visible, out bool measured)
    {
        outer = visible = default;
        measured = false;
        if (!GetWindowRect(hwnd, out var nativeOuter)) return false;
        outer = visible = nativeOuter.ToLayoutRect();
        if (outer.Width <= 0 || outer.Height <= 0) return false;
        if (DwmGetWindowAttribute(hwnd, 9, out NativeRect nativeFrame, Marshal.SizeOf<NativeRect>()) >= 0)
        {
            var frame = nativeFrame.ToLayoutRect();
            // Ignore stale frames following maximize/restore or a DPI transition.
            if (frame.Width > 0 && frame.Height > 0 && outer.Matches(frame, 64))
            { visible = frame; measured = true; }
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public LayoutRect ToLayoutRect() => new(Left, Top, Right, Bottom);
        public static NativeRect FromLayoutRect(LayoutRect rect) =>
            new() { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom };
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public int Length, Flags, ShowCmd;
        public NativePoint MinPosition, MaxPosition;
        public NativeRect NormalPosition;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInformation { public int Size; public NativeRect Monitor, Work; public uint Flags; }

    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] out bool current);
        [PreserveSig] int GetWindowDesktopId(IntPtr hwnd, out Guid desktopId);
        [PreserveSig] int MoveWindowToDesktop(IntPtr hwnd, ref Guid desktopId);
    }

    private delegate bool EnumCallback(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EnumWindows(EnumCallback callback, IntPtr param);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW")] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInformation info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hwnd, ref Placement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr hwnd, ref Placement placement);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out NativeRect value, int size);
}
