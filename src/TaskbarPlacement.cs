using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Automation;

internal sealed class TaskbarPlacement
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private Frame frame;
    private int revision;
    private int pendingRevision;
    private long sampleAfter;
    private long sampledAt;
    private Task<Layout> sample;
    private Layout layout;

    internal void Invalidate()
    {
        revision++;
        layout = null;
        sampleAfter = clock.ElapsedMilliseconds + 260;
    }

    internal bool TryGetBounds(int devices, out Rectangle bounds, out int dpi)
    {
        bounds = Rectangle.Empty;
        dpi = 96;
        Frame current;
        if (!TryReadFrame(out current))
        {
            if (frame.BarWindow != IntPtr.Zero) Invalidate();
            frame = new Frame();
            return false;
        }
        if (!frame.Matches(current))
        {
            frame = current;
            Invalidate();
        }

        long now = clock.ElapsedMilliseconds;
        if (sample != null && sample.IsCompleted)
        {
            if (pendingRevision == revision)
            {
                layout = sample.Status == TaskStatus.RanToCompletion ? sample.Result : null;
                sampledAt = now;
            }
            // Observe a failing Explorer query without taking down the UI thread.
            if (sample.IsFaulted) GC.KeepAlive(sample.Exception);
            sample = null;
        }
        if (sample == null && now >= sampleAfter)
        {
            Frame requested = current;
            pendingRevision = revision;
            sampleAfter = now + 650;
            sample = Task.Run(delegate { return ReadLayout(requested); });
        }
        if (layout == null || now - sampledAt > 1800 || HasFullscreenForeground(current)) return false;

        dpi = current.Dpi;
        int gap = Scale(4, dpi);
        int width = Scale(64 * devices, dpi);
        int edge = layout.TrayEdge;
        if (!current.LegacyTray.IsEmpty)
            edge = current.Mirrored
                ? Math.Max(edge, current.LegacyTray.Right)
                : Math.Min(edge, current.LegacyTray.Left);
        int left = current.Mirrored ? edge + gap : edge - gap - width;
        Rectangle candidate = new Rectangle(left, current.Bounds.Top, width, current.Bounds.Height);
        if (!current.Bounds.Contains(candidate)) return false;
        foreach (Rectangle control in layout.Controls)
            if (candidate.IntersectsWith(control)) return false;

        bounds = candidate;
        return true;
    }

    private static Layout ReadLayout(Frame frame)
    {
        var trayIcon = new PropertyCondition(AutomationElement.AutomationIdProperty, "SystemTrayIcon");
        var trayApp = new PropertyCondition(AutomationElement.AutomationIdProperty, "NotifyItemIcon");
        var taskList = new PropertyCondition(AutomationElement.AutomationIdProperty, "TaskbarFrameRepeater");
        var widget = new PropertyCondition(AutomationElement.AutomationIdProperty, "WidgetsButton");
        var button = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        var selector = new OrCondition(trayIcon, trayApp, taskList, widget, button);
        var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);

        int? edge = null;
        var controls = new List<Rectangle>();
        AutomationElement root = AutomationElement.FromHandle(frame.BarWindow);
        using (cache.Activate())
        {
            foreach (AutomationElement element in root.FindAll(TreeScope.Descendants, selector))
            {
                var info = element.Cached;
                if (info.IsOffscreen) continue;
                System.Windows.Rect rect = info.BoundingRectangle;
                if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0 ||
                    rect.Left < frame.Bounds.Left || rect.Right > frame.Bounds.Right ||
                    rect.Top < frame.Bounds.Top || rect.Bottom > frame.Bounds.Bottom) continue;

                Rectangle physical = Rectangle.FromLTRB((int)Math.Floor(rect.Left), (int)Math.Floor(rect.Top),
                    (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom));
                if (info.AutomationId == "SystemTrayIcon" || info.AutomationId == "NotifyItemIcon")
                {
                    int boundary = frame.Mirrored ? physical.Right : physical.Left;
                    if (!edge.HasValue || (frame.Mirrored ? boundary > edge.Value : boundary < edge.Value))
                        edge = boundary;
                }
                else
                {
                    controls.Add(physical);
                }
            }
        }
        return edge.HasValue ? new Layout(edge.Value, controls.ToArray()) : null;
    }

    private static bool TryReadFrame(out Frame frame)
    {
        frame = new Frame();
        IntPtr bar = Native.FindWindow("Shell_TrayWnd", null);
        Native.Rect bounds;
        if (bar == IntPtr.Zero || !Native.IsWindowVisible(bar) || !Native.GetWindowRect(bar, out bounds))
            return false;

        IntPtr monitor = MonitorFromWindow(bar, 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;

        int dpi = (int)Native.GetDpiForWindow(bar);
        if (dpi <= 0) dpi = 96;
        Rectangle barBounds = bounds.Rectangle;
        Rectangle monitorBounds = info.Monitor.Rectangle;
        if (barBounds.Width <= barBounds.Height || barBounds.Height < Scale(20, dpi) ||
            !monitorBounds.Contains(barBounds)) return false;

        IntPtr tray = FindWindowEx(bar, IntPtr.Zero, "TrayNotifyWnd", null);
        Native.Rect trayRect;
        Rectangle legacyTray = Rectangle.Empty;
        if (tray != IntPtr.Zero && Native.IsWindowVisible(tray) && Native.GetWindowRect(tray, out trayRect) &&
            trayRect.Rectangle.Width > 0 && barBounds.Contains(trayRect.Rectangle))
            legacyTray = trayRect.Rectangle;

        bool mirrored = (GetWindowLong(bar, -20) & 0x00400000) != 0 ||
            (!legacyTray.IsEmpty && legacyTray.Left <= barBounds.Left + 2 && legacyTray.Right < barBounds.Right - 2);
        frame = new Frame
        {
            BarWindow = bar, Bounds = barBounds, Monitor = monitorBounds,
            Dpi = dpi, LegacyTray = legacyTray, Mirrored = mirrored
        };
        return true;
    }

    private static bool HasFullscreenForeground(Frame frame)
    {
        IntPtr window = Native.GetForegroundWindow();
        if (window == IntPtr.Zero || window == frame.BarWindow || window == Native.GetShellWindow()) return false;
        Native.Rect rect;
        if (!Native.GetWindowRect(window, out rect) || !rect.Rectangle.Contains(frame.Monitor)) return false;
        var name = new StringBuilder(64);
        Native.GetClassName(window, name, name.Capacity);
        return name.ToString() != "Progman" && name.ToString() != "WorkerW";
    }

    private static int Scale(int units, int dpi)
    {
        return (units * dpi + 48) / 96;
    }

    private sealed class Layout
    {
        internal readonly int TrayEdge;
        internal readonly Rectangle[] Controls;
        internal Layout(int trayEdge, Rectangle[] controls)
        {
            TrayEdge = trayEdge;
            Controls = controls;
        }
    }

    private struct Frame
    {
        internal IntPtr BarWindow;
        internal Rectangle Bounds, Monitor, LegacyTray;
        internal int Dpi;
        internal bool Mirrored;

        internal bool Matches(Frame other)
        {
            return BarWindow == other.BarWindow && Bounds == other.Bounds && Monitor == other.Monitor &&
                LegacyTray == other.LegacyTray && Dpi == other.Dpi && Mirrored == other.Mirrored;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { internal int Size; internal Native.Rect Monitor, Work; internal uint Flags; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string caption);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
