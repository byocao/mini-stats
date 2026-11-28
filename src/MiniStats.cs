// MiniStats - a tiny always-on-top, click-through overlay for Windows: FPS | CPU | RAM | GPU.
//
//   FPS  : ETW present events (Microsoft-Windows-DXGI / D3D9 / DxgKrnl) of the foreground process
//   CPU  : "% Processor Utility" performance counter (same source as Task Manager)
//   RAM  : GlobalMemoryStatusEx
//   GPU  : NVIDIA NVML (nvml.dll ships with the NVIDIA driver)
//
// Targets .NET Framework 4.x (built into Windows 10/11), C# 5. See build.cmd.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class Program
{
    public const string RepoUrl = "https://github.com/byocao/mini-stats";

    [STAThread]
    static int Main(string[] args)
    {
        try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { } // per-monitor v2

        if (args.Length > 0 && args[0] == "--render") return RenderCli.Run(args);
        if (args.Length > 0 && args[0] == "--shot-settings") return SettingsWindow.Shots(args.Length > 1 ? args[1] : ".", args.Length > 2 ? double.Parse(args[2], CultureInfo.InvariantCulture) : 0);
        if (args.Length > 0 && args[0] == "--selftest") return SettingsWindow.SelfTest(args.Length > 1 ? args[1] : Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "selftest.txt"));
        if (args.Length > 0 && args[0] == "--probe") { FpsTracker.Probe(args.Length > 1 ? int.Parse(args[1]) : 5); return 0; }
        if (args.Length > 0 && args[0] == "--update-dry-run") return UpdateDryRun(args.Length > 1 ? args[1] : null);

        // "--updated <old version>": we were just installed by the in-app updater
        string updatedFrom = null;
        int ui = Array.IndexOf(args, "--updated");
        if (ui >= 0 && ui + 1 < args.Length) updatedFrom = args[ui + 1];

        // "--settings [tab]" opens the settings window (tab 0-3); launching a second copy does the same
        int settingsTab = -1;
        int si = Array.IndexOf(args, "--settings");
        if (si >= 0) { settingsTab = 0; int t; if (si + 1 < args.Length && int.TryParse(args[si + 1], out t)) settingsTab = t; }

        bool created;
        using (var mtx = new Mutex(true, "Local\\MiniStatsOverlay", out created))
        {
            if (!created)
            {
                // "--replace": started by an instance that is restarting itself (e.g. elevated); wait for it to exit
                if (Array.IndexOf(args, "--replace") < 0)
                {
                    // already running: ask that instance to show its settings window, then quit.
                    // Posted straight to its overlay window: a broadcast would not reach an elevated instance (UIPI).
                    // The other copy may itself still be starting (e.g. right after an update, while Defender scans
                    // the new exe), so keep trying for a while instead of giving up when its window isn't there yet.
                    var wParam = new IntPtr(Math.Max(0, settingsTab) + 1);
                    for (var until = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < until; Thread.Sleep(250))
                    {
                        bool delivered = false;
                        foreach (var h in FindOverlayWindows())
                            delivered |= Native.PostMessage(h, ShowSettingsMessage, wParam, IntPtr.Zero);
                        if (delivered) break;
                    }
                    return 0;
                }
                try { if (!mtx.WaitOne(15000)) return 0; }
                catch (AbandonedMutexException) { }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var overlay = new Overlay();
            if (settingsTab >= 0) overlay.Shown += delegate { overlay.ShowSettings(settingsTab); };
            overlay.Shown += delegate { overlay.AfterStart(updatedFrom); };
            Application.Run(overlay);
        }
        return 0;
    }

    // MiniStats.exe --update-dry-run [report.txt]: check GitHub, then download, verify and unpack the latest release
    // into %TEMP% exactly like an update would - without replacing anything. Exit code 0 = the update path works.
    static int UpdateDryRun(string reportPath)
    {
        var sb = new StringBuilder();
        var up = new Updater(Version.Parse(Application.ProductVersion));
        up.CheckNow();
        sb.AppendLine("current : " + up.Current);
        sb.AppendLine("state   : " + up.State + (up.Error != null ? " (" + up.Error + ")" : ""));
        int rc = 1;
        if (up.Latest != null)
        {
            sb.AppendLine("latest  : " + up.Latest.Version + "  " + up.Latest.PageUrl);
            sb.AppendLine("asset   : " + up.Latest.ZipSize + " bytes, sha256 file: " + (up.Latest.ShaUrl != null) + ", digest: " + (up.Latest.Digest ?? "-"));
            try
            {
                var exe = up.Prepare(up.Latest);
                var fvi = FileVersionInfo.GetVersionInfo(exe);
                sb.AppendLine("prepared: " + exe + "  (" + fvi.ProductName + " " + fvi.ProductVersion + ", " + new FileInfo(exe).Length + " bytes)");
                sb.AppendLine("RESULT  : OK - download, checksum and package verified");
                rc = 0;
            }
            catch (Exception ex) { sb.AppendLine("RESULT  : FAILED - " + ex.Message); }
        }
        File.WriteAllText(reportPath ?? Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "update-dry-run.txt"), sb.ToString());
        return rc;
    }

    // Registered window message posted by a second launch: wParam = settings tab + 1.
    public static readonly uint ShowSettingsMessage = Native.RegisterWindowMessage("MiniStats.ShowSettings.v1");

    // top-level "MiniStats" windows that belong to another MiniStats.exe process
    static List<IntPtr> FindOverlayWindows()
    {
        var found = new List<IntPtr>();
        int self = Process.GetCurrentProcess().Id;
        var others = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName("MiniStats")) if (p.Id != self) others.Add(p.Id);
        Native.EnumWindows(delegate (IntPtr h, IntPtr l)
        {
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (others.Contains((int)pid))
            {
                var sb = new StringBuilder(64);
                Native.GetWindowText(h, sb, sb.Capacity);
                if (sb.ToString() == "MiniStats") found.Add(h);
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static bool IsElevated()
    {
        try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
        catch { return false; }
    }

    public static Icon LoadIcon(Size size)
    {
        try
        {
            using (var s = typeof(Program).Assembly.GetManifestResourceStream("MiniStats.tray.ico"))
                if (s != null) return new Icon(s, size);
        }
        catch { }
        return SystemIcons.Application;
    }
}

// ============================================================================ config
class Config
{
    public string Path;
    public List<string> Items = new List<string> { "fps", "cpu", "ram", "gpu" };
    public int IntervalMs = 1000;
    public string FontName = "Segoe UI";
    public float FontSize = 10f;
    public double Opacity = 0.88;
    public int CornerRadius = 8;
    public bool Glass = false;               // Liquid Glass look: the desktop shows through blurred (Opacity is not used)
    public double GlassTint = 0.35;          // how much of the background colour lies over the blur (0 = clear glass)
    public bool GlassRefraction = false;     // real refraction: the edges bend what is behind (hides the bar from screen capture)
    public string Layout = "horizontal";     // horizontal = one row | two-rows = metrics split over two rows | vertical = one metric per line
    public bool CheckUpdates = true;         // look for new GitHub releases in the background
    public int Margin = 10;
    public string Anchor = "bottom-right";   // top-left | top-right | bottom-left | bottom-right | custom
    public int Monitor = -1;                 // -1 = primary, otherwise index into Screen.AllScreens
    public int X = int.MinValue, Y = int.MinValue;
    public Color Back = Color.FromArgb(24, 24, 28);
    public Dictionary<string, Color> Colors = new Dictionary<string, Color> {
        { "label", Color.FromArgb(150, 150, 162) },
        { "fps",   Color.FromArgb(255, 222, 102) },
        { "cpu",   Color.FromArgb(124, 196, 255) },
        { "ram",   Color.FromArgb(139, 226, 139) },
        { "gpu",   Color.FromArgb(255, 176, 102) },
        { "vram",  Color.FromArgb(255, 150, 200) },
        { "temp",  Color.FromArgb(255, 128, 110) } };

    public static readonly string[] Anchors = { "top-left", "top-right", "bottom-left", "bottom-right", "custom" };
    public static readonly string[] AllItems = { "fps", "cpu", "ram", "ramgb", "gpu", "vram", "gputemp" };

    // ---- colour themes: background, label, fps, cpu, ram, gpu, vram, temp
    public static readonly string[] ThemeNames = { "Midnight", "Daylight", "Nord", "Mono" };
    static readonly string[][] ThemeColors = {
        new[] { "#18181C", "#9696A2", "#FFDE66", "#7CC4FF", "#8BE28B", "#FFB066", "#FF96C8", "#FF806E" },
        new[] { "#F6F7F9", "#6E7781", "#B7791F", "#1F6FEB", "#1A7F37", "#D9480F", "#BF3989", "#CF222E" },
        new[] { "#2E3440", "#81A1C1", "#EBCB8B", "#88C0D0", "#A3BE8C", "#D08770", "#B48EAD", "#BF616A" },
        new[] { "#000000", "#8A8A8A", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#FFFFFF" } };
    public static readonly string[] ColorKeys = { "label", "fps", "cpu", "ram", "gpu", "vram", "temp" };

    public void ApplyTheme(string name)
    {
        int i = Array.IndexOf(ThemeNames, name);
        if (i < 0) return;
        Back = ColorTranslator.FromHtml(ThemeColors[i][0]);
        for (int k = 0; k < ColorKeys.Length; k++) Colors[ColorKeys[k]] = ColorTranslator.FromHtml(ThemeColors[i][k + 1]);
    }

    // name of the theme whose colours match exactly, or null for a custom palette
    public string DetectTheme()
    {
        for (int i = 0; i < ThemeNames.Length; i++)
        {
            bool same = Back.ToArgb() == ColorTranslator.FromHtml(ThemeColors[i][0]).ToArgb();
            for (int k = 0; same && k < ColorKeys.Length; k++)
                same = ColorOf(ColorKeys[k]).ToArgb() == ColorTranslator.FromHtml(ThemeColors[i][k + 1]).ToArgb();
            if (same) return ThemeNames[i];
        }
        return null;
    }

    // the display selected by Monitor (falls back to the primary display if it is gone)
    public Screen TargetScreen()
    {
        var all = Screen.AllScreens;
        return Monitor >= 0 && Monitor < all.Length ? all[Monitor] : Screen.PrimaryScreen;
    }

    public static readonly string[] Layouts = { "horizontal", "two-rows", "vertical" };

    // accepts horizontal | two-rows (also "2rows", "two_rows", "rows") | vertical; anything else = horizontal
    public static string ParseLayout(string v)
    {
        var s = (v ?? "").Trim().ToLowerInvariant().Replace("_", "-");
        if (s == "vertical") return "vertical";
        if (s == "two-rows" || s == "2rows" || s == "2-rows" || s == "tworows" || s == "rows") return "two-rows";
        return "horizontal";
    }

    public Config Clone()
    {
        var c = (Config)MemberwiseClone();
        c.Items = new List<string>(Items);
        c.Colors = new Dictionary<string, Color>(Colors);
        return c;
    }

    public Config(string path)
    {
        Path = path;
        if (path == null) return;
        if (!File.Exists(path)) { try { Save(); } catch { } return; }
        bool anchorSeen = false;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = line.Substring(eq + 1).Trim();
            try
            {
                switch (k)
                {
                    case "items":
                        Items = new List<string>();
                        foreach (var s in v.Split(',')) if (s.Trim().Length > 0) Items.Add(s.Trim().ToLowerInvariant());
                        break;
                    case "interval_ms": IntervalMs = Math.Max(250, int.Parse(v)); break;
                    case "font": FontName = v; break;
                    case "font_size": FontSize = Math.Max(6f, float.Parse(v, CultureInfo.InvariantCulture)); break;
                    case "opacity": Opacity = double.Parse(v, CultureInfo.InvariantCulture); break;
                    case "corner_radius": CornerRadius = Math.Max(0, int.Parse(v)); break;
                    case "glass": Glass = v.ToLowerInvariant() == "true" || v == "1"; break;
                    case "glass_tint": GlassTint = Math.Max(0, Math.Min(1, double.Parse(v, CultureInfo.InvariantCulture))); break;
                    case "glass_refraction": GlassRefraction = v.ToLowerInvariant() == "true" || v == "1"; break;
                    case "layout": Layout = ParseLayout(v); break;
                    case "check_updates": CheckUpdates = v.ToLowerInvariant() != "false" && v != "0"; break;
                    case "margin": Margin = int.Parse(v); break;
                    case "anchor": if (Array.IndexOf(Anchors, v.ToLowerInvariant()) >= 0) { Anchor = v.ToLowerInvariant(); anchorSeen = true; } break;
                    case "monitor": Monitor = v.Length == 0 || v.ToLowerInvariant() == "primary" ? -1 : Math.Max(-1, int.Parse(v) - 1); break;
                    case "x": if (v.Length > 0) X = int.Parse(v); break;
                    case "y": if (v.Length > 0) Y = int.Parse(v); break;
                    case "background": Back = ColorTranslator.FromHtml(v); break;
                    default: if (k.StartsWith("color_")) Colors[k.Substring(6)] = ColorTranslator.FromHtml(v); break;
                }
            }
            catch { }
        }
        // v1.0 files had no anchor: an explicit x/y meant "where I dragged it"
        if (!anchorSeen && X != int.MinValue && Y != int.MinValue) Anchor = "custom";
    }

    public void Save() { File.WriteAllText(Path, Serialize()); }

    public string Serialize()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# MiniStats configuration - easiest to edit from the tray icon > Settings.");
        sb.AppendLine("# Manual edits are applied automatically when this file is saved.");
        sb.AppendLine("#");
        sb.AppendLine("# items: comma separated, shown in this order.");
        sb.AppendLine("#   fps, cpu, ram, ramgb, gpu, vram, gputemp");
        sb.AppendLine("items=" + string.Join(",", Items));
        sb.AppendLine("interval_ms=" + IntervalMs);
        sb.AppendLine();
        sb.AppendLine("# appearance");
        sb.AppendLine("font=" + FontName);
        sb.AppendLine("font_size=" + FontSize.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("opacity=" + Opacity.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("corner_radius=" + CornerRadius);
        sb.AppendLine("# glass: Liquid Glass look - the desktop shows through, blurred (opacity is ignored)");
        sb.AppendLine("#   glass_tint: 0 (clear) .. 1 (solid background colour)");
        sb.AppendLine("glass=" + (Glass ? "true" : "false"));
        sb.AppendLine("glass_tint=" + GlassTint.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("#   glass_refraction: the glass edges bend what is behind, like WacOS / macOS Tahoe.");
        sb.AppendLine("#     MiniStats then does not appear in screenshots or recordings (it has to read the screen under itself).");
        sb.AppendLine("glass_refraction=" + (GlassRefraction ? "true" : "false"));
        sb.AppendLine("# layout: horizontal (one row), two-rows (metrics split over two rows) or vertical (one metric per line)");
        sb.AppendLine("layout=" + Layout);
        sb.AppendLine("background=" + Hex(Back));
        foreach (var kv in Colors) sb.AppendLine("color_" + kv.Key + "=" + Hex(kv.Value));
        sb.AppendLine();
        sb.AppendLine("# updates: check GitHub for new releases in the background (installing always needs a click)");
        sb.AppendLine("check_updates=" + (CheckUpdates ? "true" : "false"));
        sb.AppendLine();
        sb.AppendLine("# position");
        sb.AppendLine("#   anchor : top-left | top-right | bottom-left | bottom-right | custom (uses x/y)");
        sb.AppendLine("#   monitor: primary, or 1, 2, ... (Windows display order)");
        sb.AppendLine("anchor=" + Anchor);
        sb.AppendLine("monitor=" + (Monitor < 0 ? "primary" : (Monitor + 1).ToString()));
        sb.AppendLine("margin=" + Margin);
        sb.AppendLine("x=" + (X == int.MinValue ? "" : X.ToString()));
        sb.AppendLine("y=" + (Y == int.MinValue ? "" : Y.ToString()));
        return sb.ToString();
    }

    static string Hex(Color c) { return string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B); }

    public Color ColorOf(string key)
    {
        Color c;
        return Colors.TryGetValue(key, out c) ? c : Color.White;
    }
}

// ============================================================================ metrics -> display parts
class Part
{
    public string ColorKey, Label, Value, Template;
    public Part(string colorKey, string label, string value)
    {
        ColorKey = colorKey; Label = label; Value = value;
        // same text with every digit replaced by '8': reserves a stable width so the bar doesn't jitter
        var t = new StringBuilder(value);
        for (int i = 0; i < t.Length; i++) if (char.IsDigit(t[i])) t[i] = '8';
        Template = t.ToString();
    }
}

class Snapshot
{
    public double Fps = -1; public bool FpsUnavailable;
    public double Cpu = -1;
    public int RamLoad = -1; public double RamUsedGb, RamTotalGb;
    public int Gpu = -1; public double VramGb = -1; public int GpuTemp = -1;

    // representative values, used for screenshots and as a placeholder before the first sample
    public static Snapshot Sample()
    {
        return new Snapshot { Fps = 144, Cpu = 23, RamLoad = 61, RamUsedGb = 19.6, RamTotalGb = 32, Gpu = 87, VramGb = 6.4, GpuTemp = 64 };
    }

    public List<Part> ToParts(List<string> items)
    {
        var parts = new List<Part>();
        foreach (var item in items)
        {
            switch (item)
            {
                case "fps": parts.Add(new Part("fps", "FPS", FpsUnavailable ? "n/a" : Fps < 0 ? "--" : Math.Round(Fps).ToString())); break;
                case "cpu": parts.Add(new Part("cpu", "CPU", Cpu < 0 ? "--" : Math.Min(100, Math.Round(Cpu)) + "%")); break;
                case "ram": parts.Add(new Part("ram", "RAM", RamLoad < 0 ? "--" : RamLoad + "%")); break;
                case "ramgb": parts.Add(new Part("ram", "RAM", RamLoad < 0 ? "--" : string.Format(CultureInfo.InvariantCulture, "{0:0.0}/{1:0} GB", RamUsedGb, RamTotalGb))); break;
                case "gpu": parts.Add(new Part("gpu", "GPU", Gpu < 0 ? "--" : Gpu + "%")); break;
                case "vram": parts.Add(new Part("vram", "VRAM", VramGb < 0 ? "--" : string.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", VramGb))); break;
                case "gputemp": parts.Add(new Part("temp", "TEMP", GpuTemp < 0 ? "--" : GpuTemp + "°C")); break;
            }
        }
        return parts;
    }
}

// ============================================================================ drawing (shared by overlay and --render)
class Painter : IDisposable
{
    public const int PadX = 11, PadY = 5, LabelGap = 4, ItemGap = 12;
    // vertical layout: one metric per row, captions in a column, values right-aligned in a second column
    public const int VPadX = 12, VPadY = 8, VColumnGap = 14, VRowGap = 3;
    public Font LabelFont, ValueFont;
    float pxPerPt;
    readonly bool vertical, twoRows;

    public Painter(Config cfg, float pixelsPerPoint)
    {
        pxPerPt = pixelsPerPoint;
        vertical = cfg.Layout == "vertical";
        twoRows = cfg.Layout == "two-rows";
        ValueFont = new Font(cfg.FontName, cfg.FontSize * pxPerPt, FontStyle.Bold, GraphicsUnit.Pixel);
        LabelFont = new Font(cfg.FontName, cfg.FontSize * 0.78f * pxPerPt, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    int S(int v) { return (int)Math.Round(v * pxPerPt / (96f / 72f)); } // scale a 96-dpi pixel constant

    static Size M(string s, Font f) { return TextRenderer.MeasureText(s, f, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine); }

    // column widths and row height for the vertical layout
    void Columns(List<Part> parts, out int labelW, out int valueW, out int rowH)
    {
        labelW = 0; valueW = 0; rowH = 0;
        foreach (var p in parts)
        {
            var l = M(p.Label, LabelFont);
            var v = M(p.Template, ValueFont);
            var va = M(p.Value, ValueFont);
            labelW = Math.Max(labelW, l.Width);
            valueW = Math.Max(valueW, Math.Max(v.Width, va.Width));
            rowH = Math.Max(rowH, Math.Max(l.Height, v.Height));
        }
    }

    // two-row layout: the metrics fill the first row, then the second (first row gets the extra one when odd);
    // every column is as wide as its widest caption and value so the two rows line up
    void Grid(List<Part> parts, out int cols, out int[] labelW, out int[] valueW, out int rowH)
    {
        cols = Math.Max(1, (parts.Count + 1) / 2);
        labelW = new int[cols]; valueW = new int[cols]; rowH = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            int c = i % cols;
            var l = M(p.Label, LabelFont);
            var v = M(p.Template, ValueFont);
            var va = M(p.Value, ValueFont);
            labelW[c] = Math.Max(labelW[c], l.Width);
            valueW[c] = Math.Max(valueW[c], Math.Max(v.Width, va.Width));
            rowH = Math.Max(rowH, Math.Max(l.Height, v.Height));
        }
    }

    public Size Measure(List<Part> parts)
    {
        if (twoRows)
        {
            int cols, rowH; int[] labelW, valueW;
            Grid(parts, out cols, out labelW, out valueW, out rowH);
            int width = 2 * S(VPadX) + (cols - 1) * S(VColumnGap);
            for (int c = 0; c < cols; c++) width += labelW[c] + S(LabelGap) + valueW[c];
            int rows = parts.Count > cols ? 2 : 1;
            return new Size(width, 2 * S(PadY + 2) + rows * rowH + (rows - 1) * S(VRowGap));
        }
        if (vertical)
        {
            int labelW, valueW, rowH;
            Columns(parts, out labelW, out valueW, out rowH);
            int rows = Math.Max(1, parts.Count);
            return new Size(2 * S(VPadX) + labelW + S(VColumnGap) + valueW,
                            2 * S(VPadY) + rows * rowH + (rows - 1) * S(VRowGap));
        }
        int w = S(PadX), h = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            var l = M(p.Label, LabelFont);
            var v = M(p.Template, ValueFont);
            var va = M(p.Value, ValueFont);
            w += l.Width + S(LabelGap) + Math.Max(v.Width, va.Width);
            if (i < parts.Count - 1) w += S(ItemGap);
            h = Math.Max(h, Math.Max(l.Height, v.Height));
        }
        return new Size(w + S(PadX), h + 2 * S(PadY));
    }

    public void Draw(Graphics g, Size size, List<Part> parts, Config cfg, bool highlightBorder)
    {
        Color labelColor = cfg.ColorOf("label");
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        if (twoRows)
        {
            int cols, rowH; int[] labelW, valueW;
            Grid(parts, out cols, out labelW, out valueW, out rowH);
            var colX = new int[cols];
            int x = S(VPadX);
            for (int c = 0; c < cols; c++) { colX[c] = x; x += labelW[c] + S(LabelGap) + valueW[c] + S(VColumnGap); }
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                int c = i % cols, row = i / cols;
                int y = S(PadY + 2) + row * (rowH + S(VRowGap));
                var l = M(p.Label, LabelFont);
                var va = M(p.Value, ValueFont);
                int valueRight = colX[c] + labelW[c] + S(LabelGap) + valueW[c];
                TextRenderer.DrawText(g, p.Label, LabelFont, new Point(colX[c], y + (rowH - l.Height) / 2 + S(1)), labelColor, cfg.Back, flags);
                TextRenderer.DrawText(g, p.Value, ValueFont, new Point(valueRight - va.Width, y + (rowH - va.Height) / 2), cfg.ColorOf(p.ColorKey), cfg.Back, flags);
            }
        }
        else if (vertical)
        {
            int labelW, valueW, rowH;
            Columns(parts, out labelW, out valueW, out rowH);
            int y = S(VPadY);
            int valueRight = size.Width - S(VPadX);
            foreach (var p in parts)
            {
                var l = M(p.Label, LabelFont);
                var va = M(p.Value, ValueFont);
                TextRenderer.DrawText(g, p.Label, LabelFont, new Point(S(VPadX), y + (rowH - l.Height) / 2 + S(1)), labelColor, cfg.Back, flags);
                TextRenderer.DrawText(g, p.Value, ValueFont, new Point(valueRight - va.Width, y + (rowH - va.Height) / 2), cfg.ColorOf(p.ColorKey), cfg.Back, flags);
                y += rowH + S(VRowGap);
            }
        }
        else
        {
            DrawRow(g, size, parts, cfg, labelColor, flags);
        }
        if (highlightBorder)
            using (var pen = new Pen(cfg.ColorOf("fps"), Math.Max(1, S(2))))
                g.DrawRectangle(pen, 0, 0, size.Width - 1, size.Height - 1);
    }

    void DrawRow(Graphics g, Size size, List<Part> parts, Config cfg, Color labelColor, TextFormatFlags flags)
    {
        int x = S(PadX);
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            var l = M(p.Label, LabelFont);
            var v = M(p.Template, ValueFont);
            var va = M(p.Value, ValueFont);
            // align label and value on a common baseline-ish centre line
            TextRenderer.DrawText(g, p.Label, LabelFont, new Point(x, (size.Height - l.Height) / 2 + S(1)), labelColor, cfg.Back, flags);
            x += l.Width + S(LabelGap);
            TextRenderer.DrawText(g, p.Value, ValueFont, new Point(x, (size.Height - va.Height) / 2), cfg.ColorOf(p.ColorKey), cfg.Back, flags);
            x += Math.Max(v.Width, va.Width) + S(ItemGap);
        }
    }

    public void Dispose() { LabelFont.Dispose(); ValueFont.Dispose(); }
}

// ============================================================================ overlay window
class Overlay : Form, ISettingsHost
{
    Config cfg;
    DateTime cfgStamp;
    NotifyIcon tray;
    ToolStripMenuItem miMove;
    Painter painter;
    int painterDpi;
    bool movable;
    Point dragStart;
    List<Part> parts = new List<Part>();
    SettingsWindow settings;

    PerformanceCounter cpuCounter;
    volatile Nvml nvml; // opened by the sampler thread
    FpsTracker fps;

    // Sampling runs on its own thread so a slow driver / counter / other process can never freeze the UI thread
    // (Windows kills windows that stop answering messages). The UI thread only lays out and paints.
    Thread sampler;
    readonly ManualResetEvent stopSampler = new ManualResetEvent(false);
    volatile bool stopping;
    volatile int intervalMs = 1000;
    volatile Snapshot last;
    int uiPending; // 1 while a UI update is queued, so updates never pile up behind a busy UI thread

    public Snapshot Last { get { return last; } }
    public string FpsError { get { return fps.Error; } }
    public bool HasGpu { get { return nvml != null; } }
    public bool IsMovable { get { return movable; } }
    public bool IsElevated { get { return Program.IsElevated(); } }
    public bool StartupEnabled { get { return Startup.IsEnabled(); } }
    public string SetStartup(bool enabled) { return enabled ? Startup.Enable(Application.ExecutablePath) : Startup.Disable(); }
    public Config CurrentConfig { get { return cfg.Clone(); } }
    public event EventHandler Sampled;
    public event EventHandler MoveModeChanged;

    // ---- updates
    public Updater Updater { get; private set; }
    System.Windows.Forms.Timer updateTimer;
    ToolStripMenuItem miUpdate;
    Version notifiedVersion;
    static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(12);

    public Overlay()
    {
        string dir = System.IO.Path.GetDirectoryName(Application.ExecutablePath);
        cfg = new Config(System.IO.Path.Combine(dir, "MiniStats.ini"));
        cfgStamp = Stamp();

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        Text = "MiniStats";

        // the metric sources (performance counter, NVML, ETW session) are opened by the sampler thread,
        // so the bar appears immediately instead of after they have initialised
        fps = new FpsTracker();

        BuildTray();
        ApplyConfig();
        Relayout(true); // placeholder values until the first sample arrives

        Updater = new Updater(Version.Parse(Application.ProductVersion));
        Updater.Changed += delegate
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) BeginInvoke((Action)OnUpdaterChanged); else OnUpdaterChanged();
        };
        // first check shortly after start (not during boot-up), then twice a day; the check itself runs in the background
        updateTimer = new System.Windows.Forms.Timer { Interval = 20000 };
        updateTimer.Tick += delegate
        {
            updateTimer.Interval = (int)UpdateInterval.TotalMilliseconds;
            if (cfg.CheckUpdates && !Updater.IsBusy && Updater.State != UpdateState.Available) Updater.CheckAsync();
        };
        updateTimer.Start();
    }

    // Called once the overlay is on screen.
    public void AfterStart(string updatedFrom)
    {
        string exe = Application.ExecutablePath;
        ThreadPool.QueueUserWorkItem(delegate { try { Updater.CleanupOld(exe); } catch { } });
        if (updatedFrom != null)
            tray.ShowBalloonTip(6000, "MiniStats updated", "Now running version " + Updater.Current + " (was " + updatedFrom + ").", ToolTipIcon.Info);
    }

    void OnUpdaterChanged()
    {
        var info = Updater.Latest;
        bool available = Updater.State == UpdateState.Available && info != null;
        miUpdate.Visible = available;
        if (info != null) miUpdate.Text = "Install update " + info.Version + "...";
        // tell the user once per new version; clicking the balloon opens Settings > General
        if (available && (notifiedVersion == null || info.Version > notifiedVersion))
        {
            notifiedVersion = info.Version;
            tray.ShowBalloonTip(8000, "MiniStats " + info.Version + " is available",
                "Click here or open Settings > General to update. You have " + Updater.Current + ".", ToolTipIcon.Info);
        }
    }

    // Download, verify and install the latest release, then restart into it.
    public void StartUpdate()
    {
        Updater.InstallAsync(Application.ExecutablePath, RelaunchAfterUpdate);
    }

    void RelaunchAfterUpdate(string exePath)
    {
        try
        {
            var psi = new ProcessStartInfo(exePath, "--replace --updated " + Updater.Current);
            psi.UseShellExecute = false; // same rights as us (elevated stays elevated, no UAC prompt)
            psi.WorkingDirectory = System.IO.Path.GetDirectoryName(exePath);
            Process.Start(psi);
            Close();
        }
        catch (Exception ex)
        {
            try { Updater.Rollback(exePath); } catch { }
            Updater.Fail("The new version could not be started, so the previous one was kept: " + ex.Message);
        }
    }

    // ---- window styles: tool window, never activates, layered, click-through, topmost
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80 | 0x08000000 | 0x80000 | 0x20 | 0x8;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation { get { return true; } }

    void SetClickThrough(bool through)
    {
        int ex = Native.GetWindowLong(Handle, -20);
        ex = through ? (ex | 0x20) : (ex & ~0x20);
        Native.SetWindowLong(Handle, -20, ex);
    }

    // ---- config
    DateTime Stamp() { try { return File.GetLastWriteTimeUtc(cfg.Path); } catch { return DateTime.MinValue; } }

    void ApplyConfig()
    {
        BackColor = cfg.Back;
        // glass draws its own per-pixel alpha; WinForms must not set a whole-window alpha on top of it
        Opacity = cfg.Glass ? 1.0 : Math.Max(0.2, Math.Min(1.0, cfg.Opacity));
        intervalMs = cfg.IntervalMs;
        if (painter != null) { painter.Dispose(); painter = null; }
        if (IsHandleCreated) ApplyWindowMode();
    }

    // ---- solid vs. Liquid Glass window
    // Solid: one alpha for the whole window (SetLayeredWindowAttributes), painted in OnPaint.
    // Glass: DWM blurs what is behind the window and we hand it a per-pixel-alpha bitmap (UpdateLayeredWindow).
    // A layered window can only be in one of the two modes, so switching clears and sets WS_EX_LAYERED again.
    // Refraction (lens) is glass drawn from our own read of the screen instead of DWM's blur; the window is then
    // excluded from capture so that read never contains the bar itself.
    const int ModeSolid = 0, ModeBlur = 1, ModeLens = 2;
    int mode;
    bool glassOn, modeSet;
    Refractor refractor;
    System.Windows.Forms.Timer lensTimer;

    void ApplyWindowMode()
    {
        int want = !cfg.Glass ? ModeSolid : cfg.GlassRefraction ? ModeLens : ModeBlur;
        if (!modeSet || want != mode)
        {
            int ex = Native.GetWindowLong(Handle, -20);
            Native.SetWindowLong(Handle, -20, ex & ~0x80000);
            Native.SetWindowLong(Handle, -20, ex | 0x80000);
            bool excluded = want == ModeLens && Native.SetExcludeFromCapture(Handle, true);
            if (want == ModeLens && !excluded) want = ModeBlur; // Windows older than 10 2004: blur instead
            if (want != ModeLens && modeSet && mode == ModeLens) Native.SetExcludeFromCapture(Handle, false);
            Native.SetBlurBehind(Handle, want == ModeBlur);
            mode = want;
            glassOn = mode != ModeSolid;
            modeSet = true;
            if (mode == ModeLens)
            {
                if (refractor == null) refractor = new Refractor();
                if (lensTimer == null)
                {
                    lensTimer = new System.Windows.Forms.Timer { Interval = 33 }; // ~30 fps; unchanged frames are skipped
                    lensTimer.Tick += delegate { if (mode == ModeLens && Visible && !stopping) refractor.Frame(Handle, Bounds, false); };
                }
                lensTimer.Start();
            }
            else
            {
                if (lensTimer != null) lensTimer.Stop();
                if (refractor != null) { refractor.Dispose(); refractor = null; }
            }
        }
        if (!glassOn) Native.SetLayeredWindowAttributes(Handle, 0, (byte)Math.Round(Opacity * 255), 2); // LWA_ALPHA
        Present();
    }

    // show the current parts: repaint (solid) or push a new bitmap (glass)
    void Present()
    {
        if (!glassOn || !IsHandleCreated) { Invalidate(); return; }
        var p = GetPainter();
        float scale = painterDpi / 96f;
        var size = new Size(Math.Max(1, Width), Math.Max(1, Height));
        if (mode == ModeLens)
        {
            var fg = RenderCli.GlassForeground(cfg, p, parts, size, scale, movable);
            refractor.SetForeground(fg, size.Width, size.Height, cfg.CornerRadius * scale, scale, cfg.GlassTint);
            refractor.Frame(Handle, new Rectangle(Location, size), true);
            return;
        }
        using (var bmp = RenderCli.RenderGlass(cfg, p, parts, size, scale, movable))
            Native.PushLayered(Handle, bmp);
    }

    // Show a configuration without saving it (live preview from the settings window).
    public void Preview(Config c)
    {
        string path = cfg.Path;
        cfg = c.Clone();
        cfg.Path = path;
        ApplyConfig();
        Relayout(true);
    }

    // Show and persist a configuration.
    public void Commit(Config c)
    {
        Preview(c);
        SaveConfig();
    }

    public string ConfigPath { get { return cfg.Path; } }

    Painter GetPainter()
    {
        int dpi = 96;
        try { if (IsHandleCreated) dpi = (int)Native.GetDpiForWindow(Handle); } catch { }
        if (dpi <= 0) dpi = 96;
        if (painter == null || painterDpi != dpi)
        {
            if (painter != null) painter.Dispose();
            painter = new Painter(cfg, dpi / 72f);
            painterDpi = dpi;
        }
        return painter;
    }

    // ---- tray
    void BuildTray()
    {
        var menu = new ContextMenuStrip();
        var miSettings = new ToolStripMenuItem("Settings...", null, delegate { ShowSettings(); });
        miSettings.Font = new Font(miSettings.Font, FontStyle.Bold);
        menu.Items.Add(miSettings);
        miMove = new ToolStripMenuItem("Unlock to move", null, delegate { SetMovable(!movable, true); });
        menu.Items.Add(miMove);
        miUpdate = new ToolStripMenuItem("Install update...", null, delegate { ShowSettings(3); StartUpdate(); }) { Visible = false };
        menu.Items.Add(miUpdate);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, delegate { Close(); });

        tray = new NotifyIcon();
        tray.Icon = Program.LoadIcon(SystemInformation.SmallIconSize);
        tray.Text = "MiniStats";
        tray.ContextMenuStrip = menu;
        tray.Visible = true;
        tray.DoubleClick += delegate { ShowSettings(); };
        tray.BalloonTipClicked += delegate { if (Updater != null && Updater.State == UpdateState.Available) ShowSettings(3); };
    }

    public void ShowSettings() { ShowSettings(-1); }

    public void ShowSettings(int tab)
    {
        if (settings == null)
        {
            settings = new SettingsWindow(this);
            settings.Closed += delegate
            {
                settings = null;
                // give back what the settings window used; the overlay itself needs very little
                BeginInvoke((Action)delegate
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    try { Native.SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1)); } catch { }
                });
            };
            settings.Show();
        }
        if (tab >= 0) settings.SelectTab(tab);
        settings.Activate();
    }

    // a second launch broadcasts ShowSettingsMessage; allow it through UIPI even when we run elevated
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { Native.ChangeWindowMessageFilterEx(Handle, Program.ShowSettingsMessage, 1, IntPtr.Zero); } catch { }
        modeSet = false;
        ApplyWindowMode();
        StartSampler(); // needs the handle for BeginInvoke
    }

    protected override void WndProc(ref Message m)
    {
        if (Program.ShowSettingsMessage != 0 && m.Msg == (int)Program.ShowSettingsMessage)
        {
            int tab = (int)m.WParam - 1;
            BeginInvoke((Action)delegate { ShowSettings(tab); });
            return;
        }
        base.WndProc(ref m);
    }

    // Unlocked = draggable with a highlighted border. When locking, the spot becomes the "custom" position.
    // persist=true saves straight to the config file (tray menu); the settings window passes false and saves on OK.
    public Point SetMovable(bool on, bool persist)
    {
        if (movable == on) return Location;
        movable = on;
        miMove.Text = movable ? "Lock position" : "Unlock to move";
        SetClickThrough(!movable);
        if (!movable)
        {
            cfg.Anchor = "custom"; cfg.X = Left; cfg.Y = Top;
            if (persist) SaveConfig();
        }
        Present();
        if (MoveModeChanged != null) MoveModeChanged(this, EventArgs.Empty);
        return Location;
    }

    // Relaunch elevated (FPS needs it). The new instance waits for this one to exit.
    public void RestartElevated()
    {
        try
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath, "--replace");
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WorkingDirectory = System.IO.Path.GetDirectoryName(Application.ExecutablePath);
            Process.Start(psi);
            Close();
        }
        catch (System.ComponentModel.Win32Exception) { } // UAC prompt cancelled
    }

    void SaveConfig() { try { cfg.Save(); cfgStamp = Stamp(); } catch { } }

    // ---- dragging (only while unlocked)
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (movable && e.Button == MouseButtons.Left) dragStart = e.Location;
        base.OnMouseDown(e);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (movable && e.Button == MouseButtons.Left) Location = new Point(Left + e.X - dragStart.X, Top + e.Y - dragStart.Y);
        base.OnMouseMove(e);
    }

    // ---- sampling (background thread)
    void StartSampler()
    {
        if (sampler != null) return;
        sampler = new Thread(SamplerLoop) { IsBackground = true, Name = "Sampler" };
        sampler.Start();
    }

    void OpenSources()
    {
        try { cpuCounter = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total"); cpuCounter.NextValue(); }
        catch
        {
            try { cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpuCounter.NextValue(); }
            catch { cpuCounter = null; }
        }
        nvml = Nvml.TryCreate();
        fps.Start();
    }

    void SamplerLoop()
    {
        try { OpenSources(); } catch { }
        while (!stopping)
        {
            try { last = TakeSample(); } catch { }
            if (Interlocked.CompareExchange(ref uiPending, 1, 0) == 0)
            {
                try { BeginInvoke((Action)OnSampledUi); }
                catch { uiPending = 0; } // handle gone: we are shutting down
            }
            stopSampler.WaitOne(intervalMs);
        }
    }

    Snapshot TakeSample()
    {
        var s = new Snapshot();
        s.Fps = fps.ForegroundFps();
        s.FpsUnavailable = fps.Error != null;
        if (cpuCounter != null) try { s.Cpu = cpuCounter.NextValue(); } catch { }
        var mem = new Native.MEMORYSTATUSEX();
        mem.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
        if (Native.GlobalMemoryStatusEx(ref mem))
        {
            s.RamLoad = (int)mem.dwMemoryLoad;
            s.RamTotalGb = mem.ullTotalPhys / 1073741824.0;
            s.RamUsedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0;
        }
        if (nvml != null)
        {
            var g = nvml.Read();
            s.Gpu = g.Util; s.VramGb = g.MemUsed / 1073741824.0; s.GpuTemp = g.Temp;
        }
        return s;
    }

    // ---- UI update for a new sample (UI thread; must stay cheap and never block)
    void OnSampledUi()
    {
        uiPending = 0;
        if (stopping || IsDisposed) return;

        var st = Stamp();
        if (st != cfgStamp && settings == null) { cfgStamp = st; cfg = new Config(cfg.Path); ApplyConfig(); }

        var s = last;
        string tip = s != null && s.FpsUnavailable ? "MiniStats - run as administrator to enable FPS" : "MiniStats";
        if (tray.Text != tip) tray.Text = tip; // only talk to Explorer when something changed

        Relayout(false);
        // re-assert topmost (games and launchers sometimes push themselves above other topmost windows);
        // SWP_ASYNCWINDOWPOS so this call never waits on anybody
        Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200 | 0x4000);
        if (Sampled != null) Sampled(this, EventArgs.Empty);
    }

    void Relayout(bool force)
    {
        parts = (Last ?? Snapshot.Sample()).ToParts(cfg.Items);
        Visible = parts.Count > 0;
        var size = GetPainter().Measure(parts);
        if (force || size != Size)
        {
            Size = size;
            UpdateShape();
            Reposition();
        }
        Present();
    }

    void UpdateShape()
    {
        int r = (int)Math.Round(cfg.CornerRadius * (painterDpi > 0 ? painterDpi : 96) / 96.0);
        if (r <= 0) { Region = null; return; }
        IntPtr rgn = Native.CreateRoundRectRgn(0, 0, Width + 1, Height + 1, r * 2, r * 2);
        Region = Region.FromHrgn(rgn);
        Native.DeleteObject(rgn);
    }

    // Keeps a custom-positioned bar fully on its screen, e.g. a tall vertical bar dragged near the bottom edge.
    // The saved x/y are left alone, so switching back to a smaller bar returns it to the exact spot.
    public static Point ClampToScreen(Rectangle screen, Point p, Size size)
    {
        int x = Math.Max(screen.Left, Math.Min(p.X, screen.Right - size.Width));
        int y = Math.Max(screen.Top, Math.Min(p.Y, screen.Bottom - size.Height));
        return new Point(x, y);
    }

    void Reposition()
    {
        if (movable) return;
        if (cfg.Anchor == "custom" && cfg.X != int.MinValue && cfg.Y != int.MinValue)
        {
            var p = new Point(cfg.X, cfg.Y);
            Location = ClampToScreen(Screen.FromPoint(p).Bounds, p, Size);
            return;
        }
        var wa = cfg.TargetScreen().WorkingArea;
        int m = (int)Math.Round(cfg.Margin * (painterDpi > 0 ? painterDpi : 96) / 96.0);
        bool left = cfg.Anchor == "top-left" || cfg.Anchor == "bottom-left";
        bool top = cfg.Anchor == "top-left" || cfg.Anchor == "top-right";
        Location = new Point(left ? wa.Left + m : wa.Right - Width - m, top ? wa.Top + m : wa.Bottom - Height - m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (glassOn) return; // the bitmap given to UpdateLayeredWindow is what shows
        GetPainter().Draw(e.Graphics, ClientSize, parts, cfg, movable);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (settings != null) settings.Close();
        if (updateTimer != null) updateTimer.Stop();
        if (lensTimer != null) lensTimer.Stop();
        if (refractor != null) refractor.Dispose();
        stopping = true;
        stopSampler.Set();
        bool samplerDone = sampler == null || sampler.Join(2000);
        fps.Stop();
        if (nvml != null && samplerDone) nvml.Dispose(); // never pull NVML out from under a stuck sampler
        tray.Visible = false;
        tray.Dispose();
        base.OnFormClosing(e);
    }
}

// ============================================================================ "Start with Windows" (scheduled task, elevated)
static class Startup
{
    const string TaskName = "MiniStats";

    public static bool IsEnabled() { return Schtasks("/Query /TN " + TaskName) == 0; }

    public static string Enable(string exePath)
    {
        string user = WindowsIdentity.GetCurrent().Name;
        string xml =
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <RegistrationInfo><Description>MiniStats overlay - " + Program.RepoUrl + "</Description></RegistrationInfo>\r\n" +
            "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + SecurityElement.Escape(user) + "</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>\r\n" +
            "  <Principals><Principal id=\"Author\"><UserId>" + SecurityElement.Escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
            "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
            "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>7</Priority>" +
            "<RestartOnFailure><Interval>PT1M</Interval><Count>5</Count></RestartOnFailure></Settings>\r\n" + // relaunch if it ever gets killed

            "  <Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(exePath) + "</Command><WorkingDirectory>" +
            SecurityElement.Escape(Path.GetDirectoryName(exePath)) + "</WorkingDirectory></Exec></Actions>\r\n" +
            "</Task>\r\n";
        string tmp = Path.Combine(Path.GetTempPath(), "MiniStats.task.xml");
        File.WriteAllText(tmp, xml, Encoding.Unicode);
        int rc = Schtasks("/Create /TN " + TaskName + " /XML \"" + tmp + "\" /F");
        try { File.Delete(tmp); } catch { }
        return rc == 0 ? null : "Could not create the startup task (schtasks exit code " + rc + ").";
    }

    public static string Disable()
    {
        int rc = Schtasks("/Delete /TN " + TaskName + " /F");
        return rc == 0 ? null : "Could not remove the startup task (schtasks exit code " + rc + ").";
    }

    static int Schtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args);
            psi.CreateNoWindow = true; psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            using (var p = Process.Start(psi)) { p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(); return p.ExitCode; }
        }
        catch { return -1; }
    }
}

// ============================================================================ FPS via ETW present events
class FpsTracker
{
    const string SessionName = "MiniStatsFps";
    static readonly Guid DXGI = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    static readonly Guid D3D9 = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    static readonly Guid DXGKRNL = new Guid("802EC45A-1E99-4B83-9920-87C98277BA9D");
    const int DxgiPresentStart = 42, DxgiPresentMpoStart = 55, D3D9PresentStart = 1, DxgKrnlPresentInfo = 184;

    // EVENT_TRACE_PROPERTIES (x64) field offsets
    const int PropsSize = 120, LoggerNameSpace = 1024;

    public volatile string Error; // written by the sampler thread, read by the UI
    ulong session;
    ulong traceHandle;
    IntPtr propsBuf, logfileBuf, loggerNamePtr;
    Native.EventRecordCallback cb;
    Thread thread;

    readonly object lk = new object();
    Dictionary<int, int[]> counts = new Dictionary<int, int[]>(); // pid -> [dxgi, d3d9, dxgkrnl]
    readonly Stopwatch sw = Stopwatch.StartNew();
    Dictionary<int, Dictionary<int, int>> probe; // diagnostics only

    public void Start()
    {
        try
        {
            StopSession(0, SessionName);
            propsBuf = Marshal.AllocHGlobal(PropsSize + LoggerNameSpace);
            InitProps(propsBuf);
            Marshal.WriteInt32(propsBuf, 48, 64);       // BufferSize (KB)
            Marshal.WriteInt32(propsBuf, 52, 4);        // MinimumBuffers
            Marshal.WriteInt32(propsBuf, 56, 16);       // MaximumBuffers
            Marshal.WriteInt32(propsBuf, 64, 0x100);    // LogFileMode = EVENT_TRACE_REAL_TIME_MODE
            Marshal.WriteInt32(propsBuf, 68, 1);        // FlushTimer (s)
            uint r = Native.StartTrace(out session, SessionName, propsBuf);
            if (r != 0) { Error = r == 5 ? "access denied (needs administrator)" : "StartTrace failed: " + r; session = 0; return; }

            Enable(DXGI, new ushort[] { DxgiPresentStart, DxgiPresentMpoStart });
            Enable(D3D9, new ushort[] { D3D9PresentStart });
            Enable(DXGKRNL, new ushort[] { DxgKrnlPresentInfo });

            // EVENT_TRACE_LOGFILEW (x64, 448 bytes)
            cb = OnEvent;
            logfileBuf = Marshal.AllocHGlobal(448);
            for (int i = 0; i < 448; i += 8) Marshal.WriteInt64(logfileBuf, i, 0);
            loggerNamePtr = Marshal.StringToHGlobalUni(SessionName);
            Marshal.WriteIntPtr(logfileBuf, 8, loggerNamePtr);                              // LoggerName
            Marshal.WriteInt32(logfileBuf, 28, 0x100 | 0x10000000);                        // REAL_TIME | EVENT_RECORD
            Marshal.WriteIntPtr(logfileBuf, 424, Marshal.GetFunctionPointerForDelegate(cb)); // EventRecordCallback
            traceHandle = Native.OpenTrace(logfileBuf);
            if (traceHandle == ulong.MaxValue) { Error = "OpenTrace failed: " + Marshal.GetLastWin32Error(); return; }

            thread = new Thread(delegate () { Native.ProcessTrace(new ulong[] { traceHandle }, 1, IntPtr.Zero, IntPtr.Zero); });
            thread.IsBackground = true;
            thread.Name = "ETW";
            thread.Start();
            AppDomain.CurrentDomain.ProcessExit += delegate { Stop(); };
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    static void InitProps(IntPtr p)
    {
        int size = PropsSize + LoggerNameSpace;
        for (int i = 0; i < size; i += 4) Marshal.WriteInt32(p, i, 0);
        Marshal.WriteInt32(p, 0, size);            // Wnode.BufferSize
        Marshal.WriteInt32(p, 40, 1);              // Wnode.ClientContext = QPC timestamps
        Marshal.WriteInt32(p, 44, 0x00020000);     // Wnode.Flags = WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 116, PropsSize);     // LoggerNameOffset
    }

    // Enable a provider, filtered in the kernel to the given event ids (cheap: only presents reach us).
    void Enable(Guid provider, ushort[] ids)
    {
        int fsize = 4 + 2 * ids.Length;            // EVENT_FILTER_EVENT_ID
        IntPtr filt = Marshal.AllocHGlobal(fsize);
        Marshal.WriteByte(filt, 0, 1);             // FilterIn
        Marshal.WriteByte(filt, 1, 0);
        Marshal.WriteInt16(filt, 2, (short)ids.Length);
        for (int i = 0; i < ids.Length; i++) Marshal.WriteInt16(filt, 4 + 2 * i, (short)ids[i]);
        IntPtr desc = Marshal.AllocHGlobal(16);    // EVENT_FILTER_DESCRIPTOR
        Marshal.WriteInt64(desc, 0, filt.ToInt64());
        Marshal.WriteInt32(desc, 8, fsize);
        Marshal.WriteInt32(desc, 12, unchecked((int)0x80000200)); // EVENT_FILTER_TYPE_EVENT_ID
        IntPtr par = Marshal.AllocHGlobal(48);     // ENABLE_TRACE_PARAMETERS
        for (int i = 0; i < 48; i += 8) Marshal.WriteInt64(par, i, 0);
        Marshal.WriteInt32(par, 0, 2);             // ENABLE_TRACE_PARAMETERS_VERSION_2
        Marshal.WriteIntPtr(par, 32, desc);
        Marshal.WriteInt32(par, 40, 1);
        Guid g = provider;
        uint r = Native.EnableTraceEx2(session, ref g, 1, 5, 0, 0, 0, par);
        if (r != 0) { g = provider; Native.EnableTraceEx2(session, ref g, 1, 5, 0, 0, 0, IntPtr.Zero); }
        Marshal.FreeHGlobal(par); Marshal.FreeHGlobal(desc); Marshal.FreeHGlobal(filt);
    }

    // EVENT_RECORD: EventHeader.ProcessId @12, ProviderId @24, EventDescriptor.Id @40
    void OnEvent(IntPtr rec)
    {
        int pid = Marshal.ReadInt32(rec, 12);
        Guid prov = ReadGuid(rec, 24);
        int id = (ushort)Marshal.ReadInt16(rec, 40);
        int slot;
        if (prov == DXGI) { if (id != DxgiPresentStart && id != DxgiPresentMpoStart) return; slot = 0; }
        else if (prov == D3D9) { if (id != D3D9PresentStart) return; slot = 1; }
        else if (prov == DXGKRNL) { if (id != DxgKrnlPresentInfo) return; slot = 2; }
        else return;
        lock (lk)
        {
            int[] c;
            if (!counts.TryGetValue(pid, out c)) { c = new int[3]; counts[pid] = c; }
            c[slot]++;
            if (probe != null)
            {
                Dictionary<int, int> d;
                if (!probe.TryGetValue(pid, out d)) { d = new Dictionary<int, int>(); probe[pid] = d; }
                int key = slot * 1000 + id, v;
                d.TryGetValue(key, out v);
                d[key] = v + 1;
            }
        }
    }

    static Guid ReadGuid(IntPtr p, int off)
    {
        var b = new byte[16];
        Marshal.Copy(new IntPtr(p.ToInt64() + off), b, 0, 16);
        return new Guid(b);
    }

    // Presents per second of the process that owns the foreground window; -1 if it isn't presenting.
    public double ForegroundFps()
    {
        if (Error != null) return -1;
        Dictionary<int, int[]> snap;
        double secs;
        lock (lk) { snap = counts; counts = new Dictionary<int, int[]>(); secs = sw.Elapsed.TotalSeconds; sw.Restart(); }
        if (secs <= 0) return -1;
        uint fgPid;
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out fgPid);
        int[] c;
        if (!snap.TryGetValue((int)fgPid, out c)) return -1;
        // prefer API-level presents (DXGI, then D3D9); fall back to kernel presents (Vulkan/OpenGL/others)
        int n = c[0] > 0 ? c[0] : (c[1] > 0 ? c[1] : c[2]);
        return n > 0 ? n / secs : -1;
    }

    public void Stop()
    {
        if (session != 0) { Native.ControlTrace(session, null, propsBuf, 1); session = 0; }
        if (traceHandle != 0 && traceHandle != ulong.MaxValue) { Native.CloseTrace(traceHandle); traceHandle = 0; }
    }

    static void StopSession(ulong handle, string name)
    {
        IntPtr p = Marshal.AllocHGlobal(PropsSize + LoggerNameSpace);
        InitProps(p);
        Native.ControlTrace(handle, name, p, 1); // EVENT_TRACE_CONTROL_STOP
        Marshal.FreeHGlobal(p);
    }

    // MiniStats.exe --probe [seconds] : writes probe.txt with present rates per process (diagnostics)
    public static void Probe(int seconds)
    {
        var t = new FpsTracker();
        t.probe = new Dictionary<int, Dictionary<int, int>>();
        t.Start();
        var sb = new StringBuilder();
        if (t.Error != null) sb.AppendLine("ERROR: " + t.Error);
        Thread.Sleep(seconds * 1000);
        uint fgPid;
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out fgPid);
        t.Stop();
        sb.AppendLine("foreground: " + fgPid + " " + ProcName((int)fgPid));
        lock (t.lk)
            foreach (var kv in t.probe)
            {
                sb.Append(kv.Key).Append(' ').Append(ProcName(kv.Key)).Append(':');
                foreach (var e in kv.Value)
                {
                    string src = e.Key / 1000 == 0 ? "DXGI" : e.Key / 1000 == 1 ? "D3D9" : "DxgKrnl";
                    sb.AppendFormat(CultureInfo.InvariantCulture, " {0}#{1}={2:0.0}/s", src, e.Key % 1000, e.Value / (double)seconds);
                }
                sb.AppendLine();
            }
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "probe.txt"), sb.ToString());
    }

    static string ProcName(int pid) { try { return Process.GetProcessById(pid).ProcessName; } catch { return "?"; } }
}

// ============================================================================ NVIDIA GPU via NVML
class Nvml : IDisposable
{
    public class Sample { public int Util = -1; public int Temp = -1; public ulong MemUsed; }
    IntPtr dev;

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] static extern int Init();
    [DllImport("nvml.dll", EntryPoint = "nvmlShutdown")] static extern int Shutdown();
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] static extern int GetHandle(uint idx, out IntPtr dev);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates")] static extern int GetUtil(IntPtr dev, out Util u);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")] static extern int GetTemp(IntPtr dev, int sensor, out uint t);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")] static extern int GetMem(IntPtr dev, out Mem m);
    [StructLayout(LayoutKind.Sequential)] struct Util { public uint gpu, memory; }
    [StructLayout(LayoutKind.Sequential)] struct Mem { public ulong total, free, used; }

    public static Nvml TryCreate()
    {
        try
        {
            if (Init() != 0) return null;
            var n = new Nvml();
            if (GetHandle(0, out n.dev) != 0) { Shutdown(); return null; }
            return n;
        }
        catch { return null; } // no NVIDIA driver -> GPU shows "--"
    }

    public Sample Read()
    {
        var s = new Sample();
        Util u; if (GetUtil(dev, out u) == 0) s.Util = (int)u.gpu;
        uint t; if (GetTemp(dev, 0, out t) == 0) s.Temp = (int)t;
        Mem m; if (GetMem(dev, out m) == 0) s.MemUsed = m.used;
        return s;
    }

    public void Dispose() { try { Shutdown(); } catch { } }
}

// ============================================================================ --render: offscreen PNG (used for README images)
// MiniStats.exe --render <out.png> [--config <file.ini>] [--scale <n>] [--sample k=v,...]
static class RenderCli
{
    public static int Run(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("usage: --render <out.png> [--config file] [--scale n] [--sample fps=144,cpu=23,...] [--behind picture.png]"); return 2; }
        string outPath = args[1], cfgPath = null, sample = "", behindPath = null;
        float scale = 1f;
        for (int i = 2; i + 1 < args.Length; i += 2)
        {
            if (args[i] == "--config") cfgPath = args[i + 1];
            else if (args[i] == "--scale") scale = float.Parse(args[i + 1], CultureInfo.InvariantCulture);
            else if (args[i] == "--sample") sample = args[i + 1];
            else if (args[i] == "--behind") behindPath = args[i + 1];
        }
        var cfg = new Config(cfgPath != null && File.Exists(cfgPath) ? cfgPath : null);

        var s = Snapshot.Sample();
        foreach (var kv in sample.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = kv.Split('=');
            if (p.Length != 2) continue;
            double v = double.Parse(p[1], CultureInfo.InvariantCulture);
            switch (p[0].Trim())
            {
                case "fps": s.Fps = v; break;
                case "cpu": s.Cpu = v; break;
                case "ram": s.RamLoad = (int)v; break;
                case "ramused": s.RamUsedGb = v; break;
                case "gpu": s.Gpu = (int)v; break;
                case "vram": s.VramGb = v; break;
                case "temp": s.GpuTemp = (int)v; break;
            }
        }
        // --behind: show the bar over (the top-left of) a picture, refracted when glass_refraction=true
        if (behindPath != null)
        {
            using (var behind = new Bitmap(behindPath))
            using (var bmp = RenderOver(cfg, s.ToParts(cfg.Items), scale, behind))
                bmp.Save(outPath, ImageFormat.Png);
            return 0;
        }
        using (var bmp = RenderBar(cfg, s.ToParts(cfg.Items), scale))
            bmp.Save(outPath, ImageFormat.Png);
        return 0;
    }

    // The bar as it looks on 'behind': a picture of the bar's margin plus the bar, the bar placed at (Margin, Margin).
    // Refraction is computed for real; plain glass and solid bars are laid on top as they are (DWM's blur is not imitated).
    public static Bitmap RenderOver(Config cfg, List<Part> parts, float scale, Bitmap behind)
    {
        using (var painter = new Painter(cfg, 96f * scale / 72f))
        {
            var size = painter.Measure(parts);
            Bitmap bar;
            int margin = (int)Math.Round(16 * scale);
            Bitmap scene;
            if (cfg.Glass && cfg.GlassRefraction)
            {
                var r = new Refractor();
                r.SetForeground(GlassForeground(cfg, painter, parts, size, scale, false), size.Width, size.Height, cfg.CornerRadius * scale, scale, cfg.GlassTint);
                margin = r.Margin;
                bar = r.RenderOver(behind);
                r.Dispose();
                scene = new Bitmap(behind);
            }
            else
            {
                bar = RenderBar(cfg, parts, scale);
                scene = new Bitmap(behind);
            }
            using (bar)
            using (var g = Graphics.FromImage(scene)) g.DrawImageUnscaled(bar, margin, margin);
            return scene;
        }
    }

    // Renders the bar to a 32-bit bitmap with rounded corners and the configured opacity.
    // scale = 1 for 96 dpi, 1.25 for 120 dpi, ...
    public static Bitmap RenderBar(Config cfg, List<Part> parts, float scale)
    {
        using (var painter = new Painter(cfg, 96f * scale / 72f))
        {
            var size = painter.Measure(parts);
            if (size.Width < 1 || size.Height < 1) size = new Size(1, 1);
            if (cfg.Glass) return RenderGlass(cfg, painter, parts, size, scale, false);
            // GDI text must be drawn on an opaque 24-bit surface (on 32-bit ARGB it gets dark fringes),
            // then copied to ARGB and given an anti-aliased rounded alpha mask * opacity.
            var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
            using (var opaque = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(opaque))
                {
                    g.Clear(cfg.Back);
                    painter.Draw(g, size, parts, cfg, false);
                }
                using (var g = Graphics.FromImage(bmp)) g.DrawImageUnscaled(opaque, 0, 0);
            }
            ApplyAlphaMask(bmp, (int)Math.Round(cfg.CornerRadius * scale), Math.Max(0.2, Math.Min(1.0, cfg.Opacity)));
            return bmp;
        }
    }

    // ---- Liquid Glass (the look of WacOS / macOS Tahoe)
    // The overlay window asks DWM to blur what is behind it; this draws what goes on top of the blur: a light tint of the
    // background colour, a thin specular rim (bright from the top-left, a faint reflection at the bottom-right, a hairline
    // all round) and the text with a soft shadow. Returns straight (non-premultiplied) ARGB.
    public static Bitmap RenderGlass(Config cfg, Painter painter, List<Part> parts, Size size, float scale, bool highlight)
    {
        int w = Math.Max(1, size.Width), h = Math.Max(1, size.Height);
        byte[] fg = GlassForeground(cfg, painter, parts, size, scale, highlight);
        var outBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var od = outBmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        var px = new byte[od.Stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4, o = y * od.Stride + x * 4;
                int a = fg[i + 3];
                if (a == 0) continue;
                px[o] = (byte)Math.Min(255, fg[i] * 255 / a);
                px[o + 1] = (byte)Math.Min(255, fg[i + 1] * 255 / a);
                px[o + 2] = (byte)Math.Min(255, fg[i + 2] * 255 / a);
                px[o + 3] = (byte)a;
            }
        Marshal.Copy(px, 0, od.Scan0, px.Length);
        outBmp.UnlockBits(od);
        return outBmp;
    }

    // Everything of the glass except what is behind it: tint, rim, text shadow and text, as premultiplied BGRA
    // (w * 4 bytes per row). The blurred desktop (DWM) or the refracted capture (Refractor) goes underneath.
    public static byte[] GlassForeground(Config cfg, Painter painter, List<Part> parts, Size size, float scale, bool highlight)
    {
        int w = Math.Max(1, size.Width), h = Math.Max(1, size.Height);
        bool dark = Luma(cfg.Back) < 0.5;

        // text coverage: GDI text drawn on black and on white gives exactly how much of each pixel the glyphs cover
        // (GDI cannot draw onto a transparent surface without losing alpha)
        int ts;
        byte[] onBlack = TextLayer(cfg, painter, parts, size, Color.Black, highlight, out ts);
        byte[] onWhite = TextLayer(cfg, painter, parts, size, Color.White, highlight, out ts);

        // glass body: tint + rim, drawn by GDI+ (anti-aliased) into a premultiplied surface
        byte[] body;
        int bs;
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float rad = Math.Min(cfg.CornerRadius * scale, Math.Min(w, h) / 2f);
                var r = new RectangleF(0, 0, w, h);
                // never fully clear: a little tint keeps the bar readable on a white page
                int tint = (int)Math.Round(255 * (0.06 + 0.94 * Math.Max(0, Math.Min(1, cfg.GlassTint))));
                using (var path = RoundRect(r, rad))
                using (var b = new SolidBrush(Color.FromArgb(tint, cfg.Back)))
                    g.FillPath(b, path);
                DrawRim(g, r, rad, Math.Max(1f, scale), dark);
            }
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            bs = bd.Stride;
            body = new byte[bs * h];
            Marshal.Copy(bd.Scan0, body, 0, body.Length);
            bmp.UnlockBits(bd);
        }

        // composite (premultiplied, 0..1): body, then the text shadow, then the text
        int sh = dark ? Math.Max(1, (int)Math.Round(scale)) : 0; // shadow offset; light glass with dark text needs none
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int bi = y * bs + x * 4, oi = (y * w + x) * 4;
                double a = body[bi + 3] / 255.0, cb = body[bi] / 255.0, cg = body[bi + 1] / 255.0, cr = body[bi + 2] / 255.0;

                if (sh > 0 && y >= sh)
                {
                    double s = 0.45 * Coverage(onBlack, onWhite, (y - sh) * ts + x * 3);
                    a = s + a * (1 - s); cb *= 1 - s; cg *= 1 - s; cr *= 1 - s;
                }

                int ti = y * ts + x * 3;
                double t = Coverage(onBlack, onWhite, ti);
                if (t > 0)
                {
                    // on black, GDI's output is colour * coverage, i.e. already premultiplied
                    cb = Math.Min(t, onBlack[ti] / 255.0) + cb * (1 - t);
                    cg = Math.Min(t, onBlack[ti + 1] / 255.0) + cg * (1 - t);
                    cr = Math.Min(t, onBlack[ti + 2] / 255.0) + cr * (1 - t);
                    a = t + a * (1 - t);
                }

                if (a <= 0) continue;
                px[oi] = (byte)Math.Round(Math.Min(cb, a) * 255);
                px[oi + 1] = (byte)Math.Round(Math.Min(cg, a) * 255);
                px[oi + 2] = (byte)Math.Round(Math.Min(cr, a) * 255);
                px[oi + 3] = (byte)Math.Round(a * 255);
            }
        }
        return px;
    }

    static double Luma(Color c) { return (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0; }

    // coverage of the text at one pixel (24-bit BGR rows): 1 - (white - black); ClearType differs per channel, take the most
    static double Coverage(byte[] onBlack, byte[] onWhite, int i)
    {
        int d = Math.Min(onWhite[i] - onBlack[i], Math.Min(onWhite[i + 1] - onBlack[i + 1], onWhite[i + 2] - onBlack[i + 2]));
        return d >= 255 ? 0 : Math.Max(0, Math.Min(1, 1 - d / 255.0));
    }

    static byte[] TextLayer(Config cfg, Painter painter, List<Part> parts, Size size, Color back, bool highlight, out int stride)
    {
        var c = cfg.Clone();
        c.Back = back;
        using (var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(back);
                painter.Draw(g, size, parts, c, highlight);
            }
            var d = bmp.LockBits(new Rectangle(0, 0, size.Width, size.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            stride = d.Stride;
            var b = new byte[d.Stride * size.Height];
            Marshal.Copy(d.Scan0, b, 0, b.Length);
            bmp.UnlockBits(d);
            return b;
        }
    }

    // Specular rim, after WacOS (comum/vidro.h, Borda): a sharp 1 px line lit from the top-left corner and reflected
    // from the bottom-right, both fading towards the middle, over a faint hairline all the way round.
    static void DrawRim(Graphics g, RectangleF r, float rad, float px, bool dark)
    {
        float w = r.Width, h = r.Height;
        if (w < 4 || h < 4) return;
        float span = Math.Min(w, h) * 0.5f + Math.Max(w, h) * 0.18f; // how far each corner's glint reaches
        float gain = dark ? 0.75f : 0.95f;
        float reach = span / 1.41421f;                                // along the 45 degree diagonal
        float full = (w + h) / 1.41421f + 2;                          // the whole bar along that diagonal
        Func<PointF, float, float, Brush> glint = (p, dir, alpha) =>
        {
            // GDI+ gradients repeat past their end, so run this one across the whole bar and fade out at 'reach'
            var end = new PointF(p.X + dir * full / 1.41421f, p.Y + dir * full / 1.41421f);
            var lg = new LinearGradientBrush(p, end, Color.White, Color.Transparent);
            float k = Math.Min(1f, reach / full);
            lg.InterpolationColors = new ColorBlend
            {
                Colors = new[] { A(alpha), A(alpha * 0.28f), A(0), A(0) },
                Positions = new[] { 0f, 0.45f * k, k, 1f }
            };
            return lg;
        };
        for (int i = 0; i < 2; i++)
        {
            float o = i == 0 ? 0.85f : 0.10f, inset = (1 + i) * px - px / 2;
            using (var path = RoundRect(Inset(r, inset), Math.Max(0, rad - inset)))
            using (var lit = glint(new PointF(r.Left, r.Top), 1, 0.42f * gain * o))
            using (var back = glint(new PointF(r.Right, r.Bottom), -1, 0.20f * gain * o))
            using (var p1 = new Pen(lit, px))
            using (var p2 = new Pen(back, px))
            {
                g.DrawPath(p1, path);
                g.DrawPath(p2, path);
            }
        }
        float inset0 = px / 2;
        using (var path = RoundRect(Inset(r, inset0), Math.Max(0, rad - inset0)))
        using (var amb = new Pen(A(dark ? 0.24f : 0.42f), px))
            g.DrawPath(amb, path);
    }

    static Color A(float alpha) { return Color.FromArgb((int)Math.Round(255 * Math.Max(0, Math.Min(1, alpha))), 255, 255, 255); }

    static RectangleF Inset(RectangleF r, float d) { return new RectangleF(r.X + d, r.Y + d, r.Width - 2 * d, r.Height - 2 * d); }

    // GDI text kills the alpha channel, so draw opaque first and then apply an anti-aliased rounded mask * opacity.
    static void ApplyAlphaMask(Bitmap bmp, int radius, double opacity)
    {
        int w = bmp.Width, h = bmp.Height;
        using (var mask = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(mask))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = RoundRect(new RectangleF(0, 0, w, h), radius))
                using (var b = new SolidBrush(Color.White))
                    g.FillPath(b, path);
            }
            var rect = new Rectangle(0, 0, w, h);
            var bd = bmp.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            var md = mask.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var px = new byte[bd.Stride * h];
            var mk = new byte[md.Stride * h];
            Marshal.Copy(bd.Scan0, px, 0, px.Length);
            Marshal.Copy(md.Scan0, mk, 0, mk.Length);
            for (int i = 3; i < px.Length; i += 4) px[i] = (byte)(mk[i] * opacity);
            Marshal.Copy(px, 0, bd.Scan0, px.Length);
            bmp.UnlockBits(bd);
            mask.UnlockBits(md);
        }
    }

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        if (radius <= 0) { p.AddRectangle(r); return p; }
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

// ============================================================================ Liquid Glass: real refraction
// A port of the WacOS lens (shell/backdrop.cpp: MapFor, SnellAt, DrawPiece). Each frame reads the screen under the bar
// (the bar itself is excluded from capture with WDA_EXCLUDEFROMCAPTURE), blurs it a little, saturates it (180 %) and
// reads it back through a displacement map: inside a band along the edge each pixel reads the screen further inwards,
// most right at the rim (Snell's law through a convex squircle bezel, glass n = 1.5), so what is behind bends like
// through a lens. Red bends 10 % more and blue 10 % less (the chromatic fringe). Tint, rim and text go on top.
// A frame whose capture did not change is skipped, so a still desktop costs almost nothing.
class Refractor : IDisposable
{
    const float Saturation = 1.8f, Chroma = 0.10f;
    int w, h, m, cw, ch;       // bar size, capture margin, capture size
    float mapRadius = -1, mapPx = -1, sigma;
    float[] dx, dy;            // where each bar pixel reads the screen (px), 0 in the middle
    byte[] cov;                // rounded-rect coverage 0..255 (anti-aliased)
    byte[] fg;                 // premultiplied foreground (RenderCli.GlassForeground)
    byte[] cap, outPx;
    int[] planeA, planeB;      // blur buffers, BGR interleaved
    int[] boxes;
    long lastHash;
    bool fgChanged = true;
    IntPtr capDc, capBmp, capBits, outDc, outBmp, outBits;

    public void SetForeground(byte[] foreground, int width, int height, float radius, float px, double tint)
    {
        fg = foreground;
        fgChanged = true;
        float s = (float)(0.6 + 11 * Math.Max(0, Math.Min(1, tint))) * px; // WacOS: blur grows with the tint
        if (width == w && height == h && radius == mapRadius && px == mapPx && s == sigma) return;
        w = width; h = height; mapRadius = radius; mapPx = px; sigma = s;
        BuildMap();
        boxes = BoxesForGauss(sigma, 3);
        m = (int)Math.Ceiling(3 * sigma) + 2;
        cw = w + 2 * m; ch = h + 2 * m;
        FreeGdi();
        cap = new byte[cw * ch * 4];
        planeA = new int[cw * ch * 3];
        planeB = new int[cw * ch * 3];
        outPx = new byte[w * h * 4];
        IntPtr screen = GetDC(IntPtr.Zero);
        capDc = CreateCompatibleDC(screen); capBmp = Dib(screen, cw, ch, out capBits); SelectObject(capDc, capBmp);
        outDc = CreateCompatibleDC(screen); outBmp = Dib(screen, w, h, out outBits); SelectObject(outDc, outBmp);
        ReleaseDC(IntPtr.Zero, screen);
    }

    // MapFor: displacement and coverage of a rounded rect (bezel and strength as measured from macOS 26)
    void BuildMap()
    {
        dx = new float[w * h]; dy = new float[w * h]; cov = new byte[w * h];
        float px = mapPx, H = Math.Min(w, h);
        float bezel = Math.Max(4 * px, Math.Min(H * 0.25f, 20 * px));
        float dmax = Math.Min(H * 0.8f, 60 * px);                 // WacOS refraction 0.6 = exactly the measured amount
        float hx = w / 2f, hy = h / 2f, r = Math.Min(mapRadius, Math.Min(hx, hy));
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float pX = x + 0.5f - hx, pY = y + 0.5f - hy;
                float qx = Math.Abs(pX) - (hx - r), qy = Math.Abs(pY) - (hy - r);
                float sdf, nx, ny; // signed distance (negative inside) and outward normal
                if (qx > 0 && qy > 0)
                {
                    float l = (float)Math.Sqrt(qx * qx + qy * qy);
                    sdf = l - r;
                    nx = l > 0 ? qx / l : 0.7071f; ny = l > 0 ? qy / l : 0.7071f;
                }
                else if (qx > qy) { sdf = qx - r; nx = 1; ny = 0; }
                else { sdf = qy - r; nx = 0; ny = 1; }
                if (pX < 0) nx = -nx;
                if (pY < 0) ny = -ny;
                int i = y * w + x;
                cov[i] = (byte)Math.Round(255 * Math.Max(0, Math.Min(1, 0.5f - sdf)));
                float mag = dmax * SnellAt(Math.Max(0, Math.Min(1, -sdf / bezel)));
                dx[i] = -nx * mag; dy[i] = -ny * mag; // read inwards
            }
    }

    static float[] snell;
    // How far the background moves at each point of the bezel (0..1): a convex squircle h(t) = (1 - (1 - t)^4)^(1/4),
    // its slope gives the surface angle, Snell's law (n = 1.5) the exit angle; strong at the rim, fading inwards.
    static float SnellAt(float t)
    {
        if (snell == null)
        {
            var lut = new float[257];
            const float n = 1.5f, slopeK = 2.5f;
            float mx = 0;
            for (int i = 0; i <= 256; i++)
            {
                float x = Math.Max(i / 256f, 1e-4f), u = 1 - x;
                float slope = u * u * u / (float)Math.Pow(Math.Max(1e-6f, 1 - u * u * u * u), 0.75f) * slopeK;
                double th = Math.Atan(slope), tr = Math.Asin(Math.Sin(th) / n);
                lut[i] = (float)Math.Tan(th - tr);
                mx = Math.Max(mx, lut[i]);
            }
            for (int i = 0; i <= 256; i++) lut[i] = mx > 0 ? lut[i] / mx : 0;
            snell = lut;
        }
        float f = t * 256;
        int k = Math.Min(255, (int)f);
        return snell[k] + (snell[k + 1] - snell[k]) * (f - k);
    }

    // Reads the screen under 'bounds' and shows the refracted glass in 'hwnd'. force = redraw even if nothing changed.
    public void Frame(IntPtr hwnd, Rectangle bounds, bool force)
    {
        if (fg == null || w < 1 || h < 1 || bounds.Width != w || bounds.Height != h) return;
        int sx = bounds.X - m, sy = bounds.Y - m;
        var vs = SystemInformation.VirtualScreen;
        int x0 = Math.Max(sx, vs.Left), y0 = Math.Max(sy, vs.Top), x1 = Math.Min(sx + cw, vs.Right), y1 = Math.Min(sy + ch, vs.Bottom);
        if (x1 <= x0 || y1 <= y0) return;
        int lx0 = x0 - sx, ly0 = y0 - sy, lx1 = x1 - sx, ly1 = y1 - sy; // the part of the capture that is on a screen

        IntPtr screen = GetDC(IntPtr.Zero);
        try
        {
            BitBlt(capDc, lx0, ly0, x1 - x0, y1 - y0, screen, x0, y0, 0x00CC0020); // SRCCOPY
            Marshal.Copy(capBits, cap, 0, cap.Length);

            long hash = 17;
            for (int y = ly0; y < ly1; y += 1)
                for (int i = (y * cw + lx0) * 4, e = (y * cw + lx1) * 4; i < e; i += 4)
                    hash = hash * 31 + (cap[i] | cap[i + 1] << 8 | cap[i + 2] << 16);
            if (!force && !fgChanged && hash == lastHash) return;
            lastHash = hash;
            fgChanged = false;

            Process(lx0, ly0, lx1, ly1);
            Marshal.Copy(outPx, 0, outBits, outPx.Length);
            var size = new SIZE { cx = w, cy = h };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(hwnd, screen, IntPtr.Zero, ref size, outDc, ref src, 0, ref blend, 2);
        }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    // capture (cap) -> blurred BGR planes -> refracted glass with the foreground on top (outPx, premultiplied).
    // Only [lx0, lx1) x [ly0, ly1) of the capture is real; the rest repeats the nearest real pixel.
    void Process(int lx0, int ly0, int lx1, int ly1)
    {
        for (int y = 0; y < ch; y++)
        {
            int cy = Math.Max(ly0, Math.Min(ly1 - 1, y));
            for (int x = 0; x < cw; x++)
            {
                int cx = Math.Max(lx0, Math.Min(lx1 - 1, x));
                int s = (cy * cw + cx) * 4, d = (y * cw + x) * 3;
                planeA[d] = cap[s]; planeA[d + 1] = cap[s + 1]; planeA[d + 2] = cap[s + 2];
            }
        }
        foreach (int b in boxes)
        {
            int r = (b - 1) / 2;
            if (r <= 0) continue;
            BoxH(planeA, planeB, cw, ch, r);
            BoxV(planeB, planeA, cw, ch, r);
        }
        Compose();
    }

    // How much of what is behind the glass has to be on each side of the bar.
    public int Margin { get { return m; } }

    // Offline version of Frame for tests and --render: 'behind' is what is under the glass, with Margin pixels
    // around the bar on every side (its top-left corner is Margin up and left of the bar's). Straight ARGB out.
    public Bitmap RenderOver(Bitmap behind)
    {
        using (var src = new Bitmap(cw, ch, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(src)) { g.Clear(Color.Black); g.DrawImageUnscaled(behind, 0, 0); }
            var d = src.LockBits(new Rectangle(0, 0, cw, ch), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            for (int y = 0; y < ch; y++) Marshal.Copy(d.Scan0 + y * d.Stride, cap, y * cw * 4, cw * 4);
            src.UnlockBits(d);
        }
        Process(0, 0, Math.Min(cw, behind.Width), Math.Min(ch, behind.Height));
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var od = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        var px = new byte[od.Stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4, o = y * od.Stride + x * 4, a = outPx[i + 3];
                if (a == 0) continue;
                px[o] = (byte)Math.Min(255, outPx[i] * 255 / a);
                px[o + 1] = (byte)Math.Min(255, outPx[i + 1] * 255 / a);
                px[o + 2] = (byte)Math.Min(255, outPx[i + 2] * 255 / a);
                px[o + 3] = (byte)a;
            }
        Marshal.Copy(px, 0, od.Scan0, px.Length);
        bmp.UnlockBits(od);
        return bmp;
    }

    void Compose()
    {
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x, o = i * 4;
                int fa = fg[o + 3];
                int c = cov[i];
                if (c == 0 || fa == 255)
                {
                    outPx[o] = fg[o]; outPx[o + 1] = fg[o + 1]; outPx[o + 2] = fg[o + 2]; outPx[o + 3] = (byte)fa;
                    continue;
                }
                float px = x + m + 0.5f, py = y + m + 0.5f, ddx = dx[i], ddy = dy[i];
                float b, g, r;
                if (ddx == 0 && ddy == 0)
                {
                    int s = ((y + m) * cw + x + m) * 3;
                    b = planeA[s]; g = planeA[s + 1]; r = planeA[s + 2];
                }
                else
                {
                    r = Sample(px + ddx * (1 + Chroma), py + ddy * (1 + Chroma), 2);
                    g = Sample(px + ddx, py + ddy, 1);
                    b = Sample(px + ddx * (1 - Chroma), py + ddy * (1 - Chroma), 0);
                }
                float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                r = Clamp(lum + (r - lum) * Saturation); g = Clamp(lum + (g - lum) * Saturation); b = Clamp(lum + (b - lum) * Saturation);
                // glass (coverage c) under the foreground: out = fg + bg * (1 - fgA)
                float k = c / 255f * (255 - fa) / 255f;
                outPx[o] = (byte)Math.Min(255, fg[o] + b * k + 0.5f);
                outPx[o + 1] = (byte)Math.Min(255, fg[o + 1] + g * k + 0.5f);
                outPx[o + 2] = (byte)Math.Min(255, fg[o + 2] + r * k + 0.5f);
                outPx[o + 3] = (byte)Math.Min(255, fa + c * (255 - fa) / 255);
            }
    }

    static float Clamp(float v) { return v < 0 ? 0 : v > 255 ? 255 : v; }

    // bilinear read of one channel of the blurred capture (pixel centres at +0.5)
    float Sample(float fx, float fy, int ch3)
    {
        fx -= 0.5f; fy -= 0.5f;
        if (fx < 0) fx = 0; if (fy < 0) fy = 0;
        if (fx > cw - 1.001f) fx = cw - 1.001f; if (fy > ch - 1.001f) fy = ch - 1.001f;
        int ix = (int)fx, iy = (int)fy;
        float ax = fx - ix, ay = fy - iy;
        int p = (iy * cw + ix) * 3 + ch3;
        float top = planeA[p] + (planeA[p + 3] - planeA[p]) * ax;
        float bot = planeA[p + cw * 3] + (planeA[p + cw * 3 + 3] - planeA[p + cw * 3]) * ax;
        return top + (bot - top) * ay;
    }

    // three box blurs approximate a Gaussian (Kovesi); returns odd box widths
    static int[] BoxesForGauss(float s, int n)
    {
        double wIdeal = Math.Sqrt(12.0 * s * s / n + 1);
        int wl = (int)Math.Floor(wIdeal);
        if (wl % 2 == 0) wl--;
        int wu = wl + 2;
        double mIdeal = (12.0 * s * s - n * wl * wl - 4.0 * n * wl - 3.0 * n) / (-4.0 * wl - 4);
        int mm = (int)Math.Round(mIdeal);
        var sizes = new int[n];
        for (int i = 0; i < n; i++) sizes[i] = i < mm ? wl : wu;
        return sizes;
    }

    static void BoxH(int[] src, int[] dst, int w, int h, int r)
    {
        int div = 2 * r + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 3;
            for (int c = 0; c < 3; c++)
            {
                int sum = 0;
                for (int k = -r; k <= r; k++) sum += src[row + Math.Max(0, Math.Min(w - 1, k)) * 3 + c];
                for (int x = 0; x < w; x++)
                {
                    dst[row + x * 3 + c] = sum / div;
                    sum += src[row + Math.Min(w - 1, x + r + 1) * 3 + c] - src[row + Math.Max(0, x - r) * 3 + c];
                }
            }
        }
    }

    static void BoxV(int[] src, int[] dst, int w, int h, int r)
    {
        int div = 2 * r + 1, st = w * 3;
        for (int x = 0; x < w; x++)
            for (int c = 0; c < 3; c++)
            {
                int col = x * 3 + c, sum = 0;
                for (int k = -r; k <= r; k++) sum += src[Math.Max(0, Math.Min(h - 1, k)) * st + col];
                for (int y = 0; y < h; y++)
                {
                    dst[y * st + col] = sum / div;
                    sum += src[Math.Min(h - 1, y + r + 1) * st + col] - src[Math.Max(0, y - r) * st + col];
                }
            }
    }

    void FreeGdi()
    {
        if (capDc != IntPtr.Zero) { DeleteDC(capDc); capDc = IntPtr.Zero; }
        if (capBmp != IntPtr.Zero) { DeleteObject(capBmp); capBmp = IntPtr.Zero; }
        if (outDc != IntPtr.Zero) { DeleteDC(outDc); outDc = IntPtr.Zero; }
        if (outBmp != IntPtr.Zero) { DeleteObject(outBmp); outBmp = IntPtr.Zero; }
    }

    public void Dispose() { FreeGdi(); }

    static IntPtr Dib(IntPtr dc, int width, int height, out IntPtr bits)
    {
        var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 }; // top-down BGRA
        return CreateDIBSection(dc, ref bi, 0, out bits, IntPtr.Zero, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int cx, int cy, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dstDc, IntPtr dstPt, ref SIZE size, IntPtr srcDc, ref POINT srcPt, uint key, ref BLENDFUNCTION blend, uint flags);
}

// ============================================================================ Win32
static class Native
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void EventRecordCallback(IntPtr rec);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "StartTraceW")] public static extern uint StartTrace(out ulong handle, string name, IntPtr props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "ControlTraceW")] public static extern uint ControlTrace(ulong handle, string name, IntPtr props, uint code);
    [DllImport("advapi32.dll")] public static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint controlCode, byte level, ulong any, ulong all, uint timeout, IntPtr param);
    [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "OpenTraceW")] public static extern ulong OpenTrace(IntPtr logfile);
    [DllImport("advapi32.dll")] public static extern uint ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")] public static extern uint CloseTrace(ulong handle);

    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int idx, int v);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string name);
    public delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc f, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool ChangeWindowMessageFilterEx(IntPtr h, uint msg, uint action, IntPtr info);
    [DllImport("kernel32.dll")] public static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    // ---- layered windows (Liquid Glass)
    [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dstDc, IntPtr dstPt, ref SIZE size, IntPtr srcDc, ref POINT srcPt, uint key, ref BLENDFUNCTION blend, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    // Shows a straight-alpha ARGB bitmap as the whole window (size included); the position is left alone.
    public static void PushLayered(IntPtr hwnd, Bitmap bmp)
    {
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hbmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            hbmp = bmp.GetHbitmap(Color.FromArgb(0)); // a premultiplied 32-bit DIB, as UpdateLayeredWindow wants
            old = SelectObject(mem, hbmp);
            var size = new SIZE { cx = bmp.Width, cy = bmp.Height };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 }; // AC_SRC_OVER, AC_SRC_ALPHA
            UpdateLayeredWindow(hwnd, screen, IntPtr.Zero, ref size, mem, ref src, 0, ref blend, 2); // ULW_ALPHA
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(mem, old);
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // DWM blur behind the window (undocumented but long-standing; what Windows' own flyouts use)
    [StructLayout(LayoutKind.Sequential)] struct AccentPolicy { public int AccentState, AccentFlags, GradientColor, AnimationId; }
    [StructLayout(LayoutKind.Sequential)] struct WindowCompositionAttributeData { public int Attribute; public IntPtr Data; public int SizeOfData; }
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr h, ref WindowCompositionAttributeData data);

    // WDA_EXCLUDEFROMCAPTURE (Windows 10 2004+): screenshots and recordings - and our own screen reads - skip the window
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
    public static bool SetExcludeFromCapture(IntPtr hwnd, bool on)
    {
        try { return SetWindowDisplayAffinity(hwnd, on ? 0x11u : 0u); } catch { return false; }
    }

    public static void SetBlurBehind(IntPtr hwnd, bool on)
    {
        var accent = new AccentPolicy { AccentState = on ? 3 : 0 }; // ACCENT_ENABLE_BLURBEHIND / ACCENT_DISABLED
        int n = Marshal.SizeOf(accent);
        IntPtr p = Marshal.AllocHGlobal(n);
        try
        {
            Marshal.StructureToPtr(accent, p, false);
            var data = new WindowCompositionAttributeData { Attribute = 19, Data = p, SizeOfData = n }; // WCA_ACCENT_POLICY
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        catch { }
        finally { Marshal.FreeHGlobal(p); }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
}
