// Минималистичный десктоп-виджет — часы, дата и погода.
// Один файл, компилируется встроенным csc.exe (.NET Framework 4.x), без зависимостей.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace ClockWidget
{
    static class NativeMethods
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hDC);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr hObj);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst,
            ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int x, y; public POINT(int a, int b) { x = a; y = b; } }
        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int cx, cy; public SIZE(int a, int b) { cx = a; cy = b; } }
        [StructLayout(LayoutKind.Sequential)]
        public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (Mutex mtx = new Mutex(true, "MinimalClockWidget_SingleInstance", out created))
            {
                if (!created) return; // уже запущен
                try { NativeMethods.SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.Run(new WidgetForm());
            }
        }
    }

    class WidgetForm : Form
    {
        const int W = 350, H = 180;
        const string RUN_KEY = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RUN_NAME = "ClockWidget";

        // Место для прогноза погоды — поменяй под свой город и подпись под виджетом.
        // Координаты можно найти на openstreetmap.org (клик правой кнопкой → "Показать адрес").
        const string LOCATION_NAME = "с. Раевский, Башкортостан";
        const string LOCATION_LAT = "54.0667";
        const string LOCATION_LON = "54.9333";

        // Три независимых источника погоды — берём первый ответивший.
        // Open-Meteo может быть недоступен без VPN, met.no и wttr.in — запасные.
        static readonly string URL_OPENMETEO = "https://api.open-meteo.com/v1/forecast" +
            "?latitude=" + LOCATION_LAT + "&longitude=" + LOCATION_LON + "&current=temperature_2m,is_day,weather_code&timezone=auto";
        static readonly string URL_METNO = "https://api.met.no/weatherapi/locationforecast/2.0/compact" +
            "?lat=" + LOCATION_LAT + "&lon=" + LOCATION_LON;
        static readonly string URL_WTTR = "https://wttr.in/" + LOCATION_LAT + "," + LOCATION_LON + "?format=j1";

        // Палитра: чёрный и белый
        static readonly Color CardBg = Color.FromArgb(235, 14, 14, 16);
        static readonly Color FaceBg = Color.FromArgb(235, 24, 24, 27);
        static readonly Color TextMain = Color.FromArgb(245, 245, 246);
        static readonly Color TextDim = Color.FromArgb(158, 158, 164);
        static readonly Color Hairline = Color.FromArgb(40, 255, 255, 255);
        static readonly Color Crimson = Color.FromArgb(173, 30, 80); // багровый акцент (ликорис)

        Bitmap bmp;
        Graphics gfx;
        Timer clockTimer, weatherTimer;
        int lastSecond = -1;

        Font fTime, fDate, fTemp, fDesc, fSmall, fLoad;
        SolidBrush bMain, bDim, bFaint;

        // Погода
        string wTemp;            // строка вида "+21°"; null = ещё нет данных
        string wDesc = "";
        int wCode = -1, wDay = 1;
        bool wError;
        bool fetching;
        DateTime lastWxUtc;      // время последнего успешного обновления

        class Wx { public double Temp; public int Code; public int Day; }

        // Настройки
        bool autostart = true;
        bool locked;             // закреплён: нельзя двигать и менять размер
        float scale = 1f;        // масштаб всего виджета (0.6–2.2)
        string IniPath { get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "widget.ini"); } }

        int PW { get { return (int)Math.Round(W * scale); } } // размер окна в пикселях
        int PH { get { return (int)Math.Round(H * scale); } }

        bool dragging, resizing;
        Point dragOffset, resizeStartPos;
        float resizeStartScale;
        ContextMenuStrip menu;
        ToolStripMenuItem miAuto, miLock;

        public WidgetForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;

            fTime = new Font("Segoe UI", 20f, FontStyle.Bold);
            fDate = new Font("Segoe UI", 8.2f, FontStyle.Regular);
            fTemp = new Font("Segoe UI", 15f, FontStyle.Bold);
            fDesc = new Font("Segoe UI", 8.2f, FontStyle.Regular);
            fSmall = new Font("Segoe UI", 7.2f, FontStyle.Regular);
            fLoad = new Font("Segoe UI", 8f, FontStyle.Italic);

            bMain = new SolidBrush(TextMain);
            bDim = new SolidBrush(TextDim);
            bFaint = new SolidBrush(Color.FromArgb(120, TextDim));

            LoadSettings();
            Size = new Size(PW, PH);
            EnsureSurface();
            BuildMenu();

            clockTimer = new Timer(); clockTimer.Interval = 250; clockTimer.Tick += OnClockTick;
            weatherTimer = new Timer(); weatherTimer.Interval = 20 * 60 * 1000; weatherTimer.Tick += delegate { FetchWeather(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000;    // WS_EX_LAYERED
                cp.ExStyle |= 0x80;       // WS_EX_TOOLWINDOW (нет в Alt-Tab)
                cp.ExStyle |= 0x8000000;  // WS_EX_NOACTIVATE (не крадёт фокус)
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            // Держимся внизу z-order (стиль Rainmeter): виджет живёт на рабочем столе,
            // не всплывает над окнами. Без WorkerW и без глобальных хуков.
            if (m.Msg == 0x46) // WM_WINDOWPOSCHANGING
            {
                NativeMethods.WINDOWPOS wp = (NativeMethods.WINDOWPOS)Marshal.PtrToStructure(
                    m.LParam, typeof(NativeMethods.WINDOWPOS));
                const uint SWP_NOZORDER = 0x0004;
                if ((wp.flags & SWP_NOZORDER) == 0)
                {
                    wp.hwndInsertAfter = new IntPtr(1); // HWND_BOTTOM
                    Marshal.StructureToPtr(wp, m.LParam, false);
                }
            }
            base.WndProc(ref m);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            ApplyAutostart();
            Redraw();
            clockTimer.Start();
            weatherTimer.Start();
            FetchWeather();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            SaveSettings();
            base.OnFormClosed(e);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        // ---------- перетаскивание, растягивание за угол, меню ----------
        bool InGrip(Point p)
        {
            int z = Math.Max(16, (int)(18 * scale)); // зона у правого нижнего угла
            return p.X >= PW - z && p.Y >= PH - z;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || locked) return;
            if (InGrip(e.Location))
            {
                resizing = true;
                resizeStartScale = scale;
                resizeStartPos = Cursor.Position;
            }
            else
            {
                dragging = true;
                dragOffset = new Point(Cursor.Position.X - Left, Cursor.Position.Y - Top);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (resizing)
            {
                float d = ((Cursor.Position.X - resizeStartPos.X) + (Cursor.Position.Y - resizeStartPos.Y)) / 2f;
                float ns = Math.Max(0.6f, Math.Min(2.2f, resizeStartScale + d / W));
                if (Math.Abs(ns - scale) > 0.005f) { scale = ns; Redraw(); }
            }
            else if (dragging)
                Location = new Point(Cursor.Position.X - dragOffset.X, Cursor.Position.Y - dragOffset.Y);
            else
                Cursor = (!locked && InGrip(e.Location)) ? Cursors.SizeNWSE : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging || resizing) { dragging = false; resizing = false; SaveSettings(); }
            if (e.Button == MouseButtons.Right) menu.Show(Cursor.Position);
        }

        void BuildMenu()
        {
            menu = new ContextMenuStrip();
            ToolStripMenuItem miRefresh = new ToolStripMenuItem("Обновить погоду");
            miRefresh.Click += delegate { FetchWeather(); };
            miAuto = new ToolStripMenuItem("Запускать с Windows");
            miAuto.Checked = autostart;
            miAuto.Click += delegate
            {
                autostart = !autostart;
                miAuto.Checked = autostart;
                ApplyAutostart();
                SaveSettings();
            };
            miLock = new ToolStripMenuItem("Закрепить виджет");
            miLock.Checked = locked;
            miLock.Click += delegate
            {
                locked = !locked;
                miLock.Checked = locked;
                SaveSettings();
                Redraw(); // спрятать/показать уголок
            };
            ToolStripMenuItem miClose = new ToolStripMenuItem("Закрыть виджет");
            miClose.Click += delegate { Close(); };
            menu.Items.Add(miRefresh);
            menu.Items.Add(miAuto);
            menu.Items.Add(miLock);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miClose);
        }

        // ---------- настройки ----------
        void LoadSettings()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int x = 0, y = 0;
            bool hasX = false, hasY = false;
            string cTemp = null; int cCode = -1, cDay = 1; long cTicks = 0;
            try
            {
                if (File.Exists(IniPath))
                {
                    foreach (string line in File.ReadAllLines(IniPath))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                        if (k == "X") hasX = int.TryParse(v, out x);
                        else if (k == "Y") hasY = int.TryParse(v, out y);
                        else if (k == "Autostart") autostart = v != "0";
                        else if (k == "Locked") locked = v == "1";
                        else if (k == "Scale") float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out scale);
                        else if (k == "WxTemp") cTemp = v;
                        else if (k == "WxCode") int.TryParse(v, out cCode);
                        else if (k == "WxDay") int.TryParse(v, out cDay);
                        else if (k == "WxTime") long.TryParse(v, out cTicks);
                    }
                }
            }
            catch { }
            if (scale < 0.6f || scale > 2.2f || float.IsNaN(scale)) scale = 1f;
            // кэш погоды: показать последние данные, если им меньше 3 часов
            if (cTemp != null && cCode >= 0 && cTicks > 0)
            {
                DateTime t = new DateTime(cTicks, DateTimeKind.Utc);
                if (DateTime.UtcNow - t < TimeSpan.FromHours(3))
                {
                    wTemp = cTemp; wCode = cCode; wDay = cDay;
                    wDesc = DescFor(cCode); lastWxUtc = t;
                }
            }
            // позиция по умолчанию считается уже с учётом масштаба
            if (!hasX) x = wa.Right - PW - 24;
            if (!hasY) y = wa.Top + 24;
            // если позиция ушла за экран — вернуть по умолчанию
            bool visible = false;
            foreach (Screen s in Screen.AllScreens)
                if (s.Bounds.IntersectsWith(new Rectangle(x, y, PW, PH))) { visible = true; break; }
            if (!visible) { x = wa.Right - PW - 24; y = wa.Top + 24; }
            Location = new Point(x, y);
        }

        void SaveSettings()
        {
            try
            {
                System.Collections.Generic.List<string> lines = new System.Collections.Generic.List<string>();
                lines.Add("X=" + Left); lines.Add("Y=" + Top);
                lines.Add("Autostart=" + (autostart ? "1" : "0"));
                lines.Add("Locked=" + (locked ? "1" : "0"));
                lines.Add("Scale=" + scale.ToString("0.###", CultureInfo.InvariantCulture));
                if (wTemp != null && lastWxUtc.Ticks > 0)
                {
                    lines.Add("WxTemp=" + wTemp);
                    lines.Add("WxCode=" + wCode);
                    lines.Add("WxDay=" + wDay);
                    lines.Add("WxTime=" + lastWxUtc.Ticks);
                }
                File.WriteAllLines(IniPath, lines.ToArray());
            }
            catch { }
        }

        void ApplyAutostart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RUN_KEY, true))
                {
                    if (k == null) return;
                    if (autostart)
                    {
                        string val = "\"" + Application.ExecutablePath + "\"";
                        if (!string.Equals(k.GetValue(RUN_NAME) as string, val))
                            k.SetValue(RUN_NAME, val);
                    }
                    else if (k.GetValue(RUN_NAME) != null)
                        k.DeleteValue(RUN_NAME, false);
                }
            }
            catch { }
        }

        // ---------- погода ----------
        void FetchWeather()
        {
            if (fetching) return;
            fetching = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }

                Wx w = ParseOpenMeteo(Http(URL_OPENMETEO));
                if (w == null) w = ParseMetNo(Http(URL_METNO));
                if (w == null) w = ParseWttr(Http(URL_WTTR));

                try
                {
                    if (IsHandleCreated)
                        BeginInvoke((MethodInvoker)delegate
                        {
                            fetching = false;
                            if (w != null)
                            {
                                int t = (int)Math.Round(w.Temp);
                                wTemp = (t > 0 ? "+" : "") + t + "°";
                                wCode = w.Code; wDay = w.Day;
                                wDesc = DescFor(w.Code);
                                wError = false;
                                lastWxUtc = DateTime.UtcNow;
                                weatherTimer.Interval = 20 * 60 * 1000;
                                SaveSettings(); // кэш погоды на случай перезапуска без сети
                            }
                            else
                            {
                                if (wTemp == null) wError = true;
                                weatherTimer.Interval = 2 * 60 * 1000; // повтор быстрее при сбое
                            }
                            Redraw();
                        });
                }
                catch { fetching = false; }
            });
        }

        // GET с двумя попытками: с системным прокси и напрямую мимо него
        static string Http(string url)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                    req.Timeout = 10000;
                    req.UserAgent = "ClockWidget/1.0 personal-desktop-widget";
                    req.Accept = "*/*";
                    if (attempt == 1) req.Proxy = null;
                    using (WebResponse resp = req.GetResponse())
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                        return sr.ReadToEnd();
                }
                catch { }
            }
            return null;
        }

        static Wx ParseOpenMeteo(string json)
        {
            if (json == null) return null;
            Match mt = Regex.Match(json, "\"temperature_2m\":\\s*(-?[0-9.]+)");
            Match mc = Regex.Match(json, "\"weather_code\":\\s*([0-9]+)");
            Match md = Regex.Match(json, "\"is_day\":\\s*([01])");
            if (!mt.Success || !mc.Success) return null;
            Wx w = new Wx();
            w.Temp = double.Parse(mt.Groups[1].Value, CultureInfo.InvariantCulture);
            w.Code = int.Parse(mc.Groups[1].Value);
            w.Day = md.Success ? int.Parse(md.Groups[1].Value) : DayByClock();
            return w;
        }

        static Wx ParseMetNo(string json)
        {
            if (json == null) return null;
            Match mt = Regex.Match(json, "\"air_temperature\":\\s*(-?[0-9.]+)");
            Match ms = Regex.Match(json, "\"symbol_code\":\\s*\"([a-z_]+)\"");
            if (!mt.Success || !ms.Success) return null;
            string s = ms.Groups[1].Value;
            Wx w = new Wx();
            w.Temp = double.Parse(mt.Groups[1].Value, CultureInfo.InvariantCulture);
            w.Day = s.EndsWith("_night") ? 0 : 1;
            int i = s.IndexOf('_');
            if (i > 0) s = s.Substring(0, i); // отрезать _day/_night/_polartwilight
            if (s.Contains("thunder")) w.Code = 95;
            else if (s.Contains("sleet")) w.Code = 66;
            else if (s.Contains("snowshowers")) w.Code = 85;
            else if (s.Contains("snow")) w.Code = s.Contains("light") ? 71 : (s.Contains("heavy") ? 75 : 73);
            else if (s.Contains("rainshowers")) w.Code = 80;
            else if (s.Contains("rain")) w.Code = s.Contains("light") ? 61 : (s.Contains("heavy") ? 65 : 63);
            else if (s == "fog") w.Code = 45;
            else if (s == "cloudy") w.Code = 3;
            else if (s == "partlycloudy") w.Code = 2;
            else if (s == "fair") w.Code = 1;
            else if (s == "clearsky") w.Code = 0;
            else w.Code = 3;
            return w;
        }

        static Wx ParseWttr(string json)
        {
            if (json == null) return null;
            Match mt = Regex.Match(json, "\"temp_C\":\\s*\"(-?[0-9]+)\"");
            Match mc = Regex.Match(json, "\"weatherCode\":\\s*\"([0-9]+)\"");
            if (!mt.Success || !mc.Success) return null;
            Wx w = new Wx();
            w.Temp = double.Parse(mt.Groups[1].Value, CultureInfo.InvariantCulture);
            w.Day = DayByClock();
            int c = int.Parse(mc.Groups[1].Value); // коды WWO -> наши (WMO-подобные)
            if (c == 113) w.Code = 0;
            else if (c == 116) w.Code = 2;
            else if (c == 119 || c == 122) w.Code = 3;
            else if (c == 143 || c == 248 || c == 260) w.Code = 45;
            else if (c == 176 || c == 263 || c == 266 || c == 293 || c == 296) w.Code = 61;
            else if (c == 299 || c == 302 || c == 353) w.Code = 63;
            else if (c == 305 || c == 308 || c == 356 || c == 359) w.Code = 65;
            else if (c == 179 || c == 182 || c == 185 || c == 281 || c == 284 ||
                     c == 311 || c == 314 || c == 317 || c == 350 || c == 362 ||
                     c == 365 || c == 374 || c == 377) w.Code = 66;
            else if (c == 227 || c == 320 || c == 323 || c == 326 || c == 368) w.Code = 71;
            else if (c == 329 || c == 332 || c == 371) w.Code = 73;
            else if (c == 335 || c == 338 || c == 230 || c == 395) w.Code = 75;
            else if (c == 200 || c == 386 || c == 389 || c == 392) w.Code = 95;
            else w.Code = 3;
            return w;
        }

        static int DayByClock()
        {
            int h = DateTime.Now.Hour;
            return (h >= 6 && h < 22) ? 1 : 0;
        }

        static string DescFor(int c)
        {
            if (c == 0) return "Ясно";
            if (c == 1) return "Малооблачно";
            if (c == 2) return "Переменная облачность";
            if (c == 3) return "Пасмурно";
            if (c == 45 || c == 48) return "Туман";
            if (c >= 51 && c <= 57) return "Морось";
            if (c == 61) return "Небольшой дождь";
            if (c == 63) return "Дождь";
            if (c == 65) return "Сильный дождь";
            if (c == 66 || c == 67) return "Ледяной дождь";
            if (c == 71) return "Небольшой снег";
            if (c == 73) return "Снег";
            if (c == 75) return "Сильный снег";
            if (c == 77) return "Снежные зёрна";
            if (c >= 80 && c <= 82) return "Ливень";
            if (c == 85 || c == 86) return "Снегопад";
            if (c == 95) return "Гроза";
            if (c == 96 || c == 99) return "Гроза с градом";
            return "Облачно";
        }

        // ---------- отрисовка ----------
        void OnClockTick(object sender, EventArgs e)
        {
            int s = DateTime.Now.Second;
            if (s != lastSecond) { lastSecond = s; Redraw(); }
        }

        // Поверхность рисования под текущий масштаб
        void EnsureSurface()
        {
            if (bmp != null && bmp.Width == PW && bmp.Height == PH) return;
            if (gfx != null) gfx.Dispose();
            if (bmp != null) bmp.Dispose();
            bmp = new Bitmap(PW, PH, PixelFormat.Format32bppArgb);
            gfx = Graphics.FromImage(bmp);
            gfx.SmoothingMode = SmoothingMode.AntiAlias;
            gfx.PixelOffsetMode = PixelOffsetMode.HighQuality;
            gfx.TextRenderingHint = TextRenderingHint.AntiAlias;
        }

        void Redraw()
        {
            try
            {
                EnsureSurface();
                if (Width != PW || Height != PH) Size = new Size(PW, PH);
                Graphics g = gfx;
                g.ResetTransform();
                g.Clear(Color.Transparent);
                g.ScaleTransform(scale, scale); // всё рисуем в логических координатах 350×180
                DrawCard(g);
                DrawFlowers(g);
                DrawClock(g);
                DrawDigital(g);
                DrawWeather(g);
                Push();
            }
            catch { }
        }

        void Push()
        {
            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            IntPtr memDc = NativeMethods.CreateCompatibleDC(screenDc);
            IntPtr hBmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hBmp = bmp.GetHbitmap(Color.FromArgb(0));
                old = NativeMethods.SelectObject(memDc, hBmp);
                NativeMethods.SIZE size = new NativeMethods.SIZE(bmp.Width, bmp.Height);
                NativeMethods.POINT src = new NativeMethods.POINT(0, 0);
                NativeMethods.POINT dst = new NativeMethods.POINT(Left, Top);
                NativeMethods.BLENDFUNCTION blend = new NativeMethods.BLENDFUNCTION();
                blend.BlendOp = 0; blend.BlendFlags = 0;
                blend.SourceConstantAlpha = 255; blend.AlphaFormat = 1;
                NativeMethods.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size,
                    memDc, ref src, 0, ref blend, 2);
            }
            finally
            {
                if (old != IntPtr.Zero) NativeMethods.SelectObject(memDc, old);
                if (hBmp != IntPtr.Zero) NativeMethods.DeleteObject(hBmp);
                NativeMethods.DeleteDC(memDc);
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            GraphicsPath p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void DrawCard(Graphics g)
        {
            RectangleF card = new RectangleF(5, 5, W - 10, H - 10);

            // мягкая тень
            for (int i = 4; i >= 1; i--)
            {
                using (GraphicsPath sp = RoundRect(RectangleF.Inflate(card, i, i), 14 + i))
                using (SolidBrush sb = new SolidBrush(Color.FromArgb(12, 0, 0, 0)))
                    g.FillPath(sb, sp);
            }

            using (GraphicsPath p = RoundRect(card, 14))
            {
                using (SolidBrush sb = new SolidBrush(CardBg))
                    g.FillPath(sb, p);
                using (Pen pen = new Pen(Hairline, 1f))
                    g.DrawPath(pen, p);
            }

            // уголок для растягивания (скрыт, когда виджет закреплён)
            if (!locked)
                using (Pen pen = new Pen(Color.FromArgb(70, 255, 255, 255), 1f))
                    for (int i = 0; i < 3; i++)
                        g.DrawLine(pen,
                            card.Right - 5 - i * 4, card.Bottom - 4,
                            card.Right - 4, card.Bottom - 5 - i * 4);
        }

        // ---------- фоновые цветы (ликорисы, контурная графика) ----------
        void DrawFlowers(Graphics g)
        {
            RectangleF card = new RectangleF(5, 5, W - 10, H - 10);
            GraphicsState st = g.Save();
            using (GraphicsPath clip = RoundRect(card, 14))
            {
                g.SetClip(clip);
                // багровый — крупный, в правом нижнем углу
                SpiderLily(g, 322, 152, 50, 15, Crimson, 150, 175);
                // белые — по краям, едва заметные очертания
                SpiderLily(g, 185, 8, 34, -40, Color.White, 46, 60);
                SpiderLily(g, 36, 174, 38, 100, Color.White, 40, 52);
                SpiderLily(g, 345, 26, 30, 205, Color.White, 38, 50);
            }
            g.Restore(st);
        }

        // Один цветок паучьей лилии: 6 узких волнистых лепестков + длинные тычинки
        static void SpiderLily(Graphics g, float cx, float cy, float s, float rot, Color col, int petalA, int stamA)
        {
            GraphicsState st = g.Save();
            g.TranslateTransform(cx, cy);
            g.RotateTransform(rot);
            using (Pen pp = new Pen(Color.FromArgb(petalA, col), 1.1f))
            using (Pen pv = new Pen(Color.FromArgb((int)(petalA * 0.55f), col), 1f))
            {
                pp.StartCap = LineCap.Round; pp.EndCap = LineCap.Round;
                pv.StartCap = LineCap.Round; pv.EndCap = LineCap.Round;
                for (int i = 0; i < 6; i++)
                {
                    g.RotateTransform(60);
                    using (GraphicsPath p = new GraphicsPath())
                    {
                        p.AddBezier(0, 0, s * 0.30f, -s * 0.30f, s * 0.72f, -s * 0.02f, s, -s * 0.10f);
                        p.AddBezier(s, -s * 0.10f, s * 1.10f, -s * 0.02f, s * 1.08f, s * 0.06f, s * 0.97f, s * 0.06f);
                        p.AddBezier(s * 0.97f, s * 0.06f, s * 0.66f, s * 0.20f, s * 0.30f, s * 0.06f, 0, 0);
                        g.DrawPath(pp, p);
                    }
                    // центральная жилка
                    g.DrawBezier(pv, s * 0.06f, 0, s * 0.38f, -s * 0.10f, s * 0.66f, s * 0.02f, s * 0.90f, -s * 0.02f);
                }
            }
            using (Pen sp = new Pen(Color.FromArgb(stamA, col), 1f))
            using (SolidBrush ab = new SolidBrush(Color.FromArgb(stamA, col)))
            {
                sp.StartCap = LineCap.Round; sp.EndCap = LineCap.Round;
                g.RotateTransform(30);
                for (int i = 0; i < 6; i++)
                {
                    g.RotateTransform(60);
                    g.DrawBezier(sp, s * 0.08f, 0, s * 0.70f, -s * 0.28f, s * 1.30f, -s * 0.50f, s * 1.68f, -s * 0.42f);
                    g.FillEllipse(ab, s * 1.68f - 1.6f, -s * 0.42f - 1.6f, 3.2f, 3.2f);
                }
            }
            g.Restore(st);
        }

        void DrawClock(Graphics g)
        {
            float cx = 72, cy = 90, R = 56;

            using (SolidBrush sb = new SolidBrush(FaceBg))
                g.FillEllipse(sb, cx - R, cy - R, R * 2, R * 2);
            using (Pen pen = new Pen(Color.FromArgb(50, 255, 255, 255), 1f))
                g.DrawEllipse(pen, cx - R, cy - R, R * 2, R * 2);

            // часовые метки
            for (int i = 0; i < 12; i++)
            {
                double a = i * 30 * Math.PI / 180;
                bool major = i % 3 == 0;
                float r1 = major ? 45 : 48.5f, r2 = 52;
                float x1 = cx + (float)(Math.Sin(a) * r1), y1 = cy - (float)(Math.Cos(a) * r1);
                float x2 = cx + (float)(Math.Sin(a) * r2), y2 = cy - (float)(Math.Cos(a) * r2);
                using (Pen pen = major
                    ? new Pen(Color.FromArgb(230, TextMain), 1.6f)
                    : new Pen(Color.FromArgb(110, TextMain), 1f))
                    g.DrawLine(pen, x1, y1, x2, y2);
            }

            // стрелки
            DateTime now = DateTime.Now;
            double ha = (now.Hour % 12 + now.Minute / 60.0) * 30;
            double ma = (now.Minute + now.Second / 60.0) * 6;
            double sa = now.Second * 6;

            Hand(g, cx, cy, ha, 26, 3.2f, TextMain, 0);
            Hand(g, cx, cy, ma, 38, 2.2f, TextMain, 0);
            Hand(g, cx, cy, sa, 43, 1f, Color.FromArgb(220, Crimson), 8);

            using (SolidBrush sb = new SolidBrush(TextMain))
                g.FillEllipse(sb, cx - 2.5f, cy - 2.5f, 5, 5);
        }

        static void Hand(Graphics g, float cx, float cy, double angleDeg, float len, float width, Color col, float tail)
        {
            double a = (angleDeg - 90) * Math.PI / 180;
            float x2 = cx + (float)(Math.Cos(a) * len), y2 = cy + (float)(Math.Sin(a) * len);
            float x1 = cx - (float)(Math.Cos(a) * tail), y1 = cy - (float)(Math.Sin(a) * tail);
            using (Pen pen = new Pen(col, width))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, x1, y1, x2, y2);
            }
        }

        void DrawDigital(Graphics g)
        {
            string time = DateTime.Now.ToString("HH:mm");
            DrawCentered(g, time, fTime, bMain, 240, 48);

            CultureInfo ru = CultureInfo.GetCultureInfo("ru-RU");
            string date = DateTime.Now.ToString("dddd, d MMMM", ru);
            date = char.ToUpper(date[0], ru) + date.Substring(1);
            DrawCentered(g, date, fDate, bDim, 240, 77);

            using (SolidBrush sb = new SolidBrush(Hairline))
                g.FillRectangle(sb, 165, 93, 150, 1);
        }

        void DrawWeather(Graphics g)
        {
            if (wTemp == null)
            {
                string msg = wError ? "погода недоступна" : "загрузка погоды…";
                DrawCentered(g, msg, fLoad, bDim, 240, 118);
                DrawCentered(g, LOCATION_NAME, fSmall, bFaint, 240, 142);
                return;
            }

            SizeF tsz = g.MeasureString(wTemp, fTemp);
            float iconW = 26, gap = 6;
            float total = iconW + gap + tsz.Width;
            float sx = 240 - total / 2;
            RectangleF ir = new RectangleF(sx, 104, iconW, 24);
            DrawWeatherIcon(g, ir, wCode, wDay == 1);
            g.DrawString(wTemp, fTemp, bMain, sx + iconW + gap, 116 - tsz.Height / 2);

            DrawCentered(g, wDesc, fDesc, bDim, 240, 142);
            DrawCentered(g, LOCATION_NAME, fSmall, bFaint, 240, 158);
        }

        // ---------- значки погоды (линейный стиль) ----------
        void DrawWeatherIcon(Graphics g, RectangleF r, int code, bool day)
        {
            float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            using (Pen pen = new Pen(Color.FromArgb(225, TextMain), 1.4f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;

                if (code <= 1) { if (day) Sun(g, pen, cx, cy, 6.5f); else Moon(g, pen, cx, cy, 7f); }
                else if (code == 2)
                {
                    if (day) Sun(g, pen, r.Right - 6, r.Y + 6, 4f); else Moon(g, pen, r.Right - 6, r.Y + 6, 4.5f);
                    Cloud(g, pen, new RectangleF(r.X, cy - 2, r.Width - 7, r.Height * 0.46f));
                }
                else if (code == 3)
                    Cloud(g, pen, new RectangleF(r.X + 1, cy - 6, r.Width - 4, r.Height * 0.52f));
                else if (code == 45 || code == 48)
                {
                    Cloud(g, pen, new RectangleF(r.X + 1, r.Y + 1, r.Width - 4, r.Height * 0.46f));
                    g.DrawLine(pen, r.X + 3, r.Bottom - 7, r.Right - 6, r.Bottom - 7);
                    g.DrawLine(pen, r.X + 5, r.Bottom - 3, r.Right - 4, r.Bottom - 3);
                }
                else if ((code >= 51 && code <= 67) || (code >= 80 && code <= 82))
                {
                    Cloud(g, pen, new RectangleF(r.X + 1, r.Y + 1, r.Width - 4, r.Height * 0.46f));
                    for (int i = 0; i < 3; i++)
                    {
                        float x = r.X + r.Width * (0.28f + 0.22f * i);
                        g.DrawLine(pen, x, r.Bottom - 8, x - 2, r.Bottom - 2);
                    }
                }
                else if ((code >= 71 && code <= 77) || code == 85 || code == 86)
                {
                    Cloud(g, pen, new RectangleF(r.X + 1, r.Y + 1, r.Width - 4, r.Height * 0.46f));
                    using (Pen thin = new Pen(Color.FromArgb(210, TextMain), 1f))
                        for (int i = 0; i < 3; i++)
                        {
                            float x = r.X + r.Width * (0.28f + 0.22f * i), y = r.Bottom - 5;
                            for (int k = 0; k < 3; k++)
                            {
                                double a = k * 60 * Math.PI / 180;
                                float dx = (float)(Math.Cos(a) * 2.5), dy = (float)(Math.Sin(a) * 2.5);
                                g.DrawLine(thin, x - dx, y - dy, x + dx, y + dy);
                            }
                        }
                }
                else if (code >= 95)
                {
                    Cloud(g, pen, new RectangleF(r.X + 1, r.Y + 1, r.Width - 4, r.Height * 0.46f));
                    PointF[] bolt = {
                        new PointF(cx + 1, r.Y + 10), new PointF(cx - 4, r.Bottom - 6),
                        new PointF(cx - 1, r.Bottom - 6), new PointF(cx - 3, r.Bottom),
                        new PointF(cx + 4, r.Bottom - 8), new PointF(cx + 1, r.Bottom - 8),
                        new PointF(cx + 4, r.Y + 10) };
                    using (SolidBrush sb = new SolidBrush(TextMain))
                        g.FillPolygon(sb, bolt);
                }
                else
                    Cloud(g, pen, new RectangleF(r.X + 1, cy - 6, r.Width - 4, r.Height * 0.52f));
            }
        }

        static void Sun(Graphics g, Pen pen, float cx, float cy, float R)
        {
            g.DrawEllipse(pen, cx - R * 0.62f, cy - R * 0.62f, R * 1.24f, R * 1.24f);
            for (int i = 0; i < 8; i++)
            {
                double a = i * 45 * Math.PI / 180;
                g.DrawLine(pen,
                    cx + (float)(Math.Cos(a) * R * 0.85), cy + (float)(Math.Sin(a) * R * 0.85),
                    cx + (float)(Math.Cos(a) * R * 1.15), cy + (float)(Math.Sin(a) * R * 1.15));
            }
        }

        static void Moon(Graphics g, Pen pen, float cx, float cy, float R)
        {
            using (GraphicsPath p = new GraphicsPath())
            {
                p.AddArc(cx - R, cy - R, R * 2, R * 2, -65, 250);
                p.AddArc(cx - R * 0.15f, cy - R * 1.05f, R * 1.7f, R * 1.7f, 152, -204);
                p.CloseFigure();
                g.DrawPath(pen, p);
            }
        }

        // Облако: заливка цветом контура чуть шире, поверх — цвет фона (получается чистый контур)
        static void Cloud(Graphics g, Pen pen, RectangleF r)
        {
            using (SolidBrush outline = new SolidBrush(pen.Color))
                CloudShape(g, r, outline, 1.3f);
            using (SolidBrush fill = new SolidBrush(Color.FromArgb(255, 16, 16, 18)))
                CloudShape(g, r, fill, 0f);
        }

        static void CloudShape(Graphics g, RectangleF r, Brush b, float o)
        {
            float h = r.Height;
            g.FillEllipse(b, r.X - o, r.Y + h * 0.35f - o, h * 0.65f + 2 * o, h * 0.65f + 2 * o);
            g.FillEllipse(b, r.X + r.Width * 0.2f - o, r.Y - o, h * 0.9f + 2 * o, h * 0.9f + 2 * o);
            g.FillEllipse(b, r.X + r.Width * 0.52f - o, r.Y + h * 0.18f - o, h * 0.72f + 2 * o, h * 0.72f + 2 * o);
            g.FillEllipse(b, r.X + h * 0.1f - o, r.Y + h * 0.42f - o, r.Width - h * 0.2f + 2 * o, h * 0.58f + 2 * o);
        }

        // ---------- утилиты ----------
        static void DrawCentered(Graphics g, string s, Font f, Brush b, float cx, float cy)
        {
            SizeF sz = g.MeasureString(s, f);
            g.DrawString(s, f, b, cx - sz.Width / 2, cy - sz.Height / 2);
        }
    }
}
