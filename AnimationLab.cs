using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DynamicIslandWindows
{
    /// <summary>
    /// Laboratório de animações (só ativo com o argumento --anim-lab).
    /// Em modo normal, Begin() é apenas BeginAnimation. Em modo lab, cada animação vira um
    /// AnimationClock pausado, controlado por um "tempo virtual": dá para tocar em câmera lenta,
    /// avançar frame a frame e capturar PNGs de cada frame.
    /// </summary>
    internal static class AnimationLab
    {
        public const string Arg = "--anim-lab";

        private sealed class Entry
        {
            public AnimationClock Clock = null!;
            public double Start, Delay, Duration;
        }

        private static readonly List<Entry> _entries = new();
        private static long _lastTicks;

        public static bool Active { get; private set; }
        public static bool Bypass { get; set; }
        /// <summary>No lab, aberturas/fechamentos automáticos (hover, clique) ficam bloqueados; só o painel do lab comanda.</summary>
        public static bool Blocked => Active && !Bypass;
        public static bool Playing { get; set; } = true;
        public static bool Capturing { get; set; }
        public static double Speed { get; set; } = 0.1;
        public static double Time { get; private set; }

        public static void TryAttach(NativeIslandWindow window)
        {
            if (Active || !Environment.GetCommandLineArgs().Contains(Arg)) return;
            Active = true;
            _lastTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnRendering;
            new AnimationLabWindow(window).Show();
        }

        public static void Begin(IAnimatable target, DependencyProperty property, AnimationTimeline animation, Action? completed = null)
        {
            if (!Active)
            {
                if (completed != null) animation.Completed += (_, _) => completed();
                target.BeginAnimation(property, animation);
                return;
            }

            double delay = animation.BeginTime?.TotalSeconds ?? 0;
            animation.BeginTime = null; // o atraso é aplicado manualmente (Seek ignora BeginTime)
            var clock = animation.CreateClock();
            if (completed != null) clock.Completed += (_, _) => completed();
            clock.Controller.Pause();
            target.ApplyAnimationClock(property, clock);

            _entries.RemoveAll(e => Time - e.Start > 15);
            var entry = new Entry
            {
                Clock = clock,
                Start = Time,
                Delay = delay,
                Duration = animation.Duration.HasTimeSpan ? animation.Duration.TimeSpan.TotalSeconds : 0
            };
            _entries.Add(entry);
            Seek(entry);
        }

        /// <summary>Segundos restantes até a última animação em andamento terminar.</summary>
        public static double RemainingSeconds =>
            _entries.Count == 0 ? 0 : Math.Max(0, _entries.Max(e => e.Start + e.Delay + e.Duration) - Time);

        public static void Advance(double seconds)
        {
            Time += seconds;
            foreach (var e in _entries.ToArray()) Seek(e);
        }

        private static void Seek(Entry e)
        {
            double local = Math.Max(0, Time - e.Start - e.Delay);
            e.Clock.Controller.Seek(TimeSpan.FromSeconds(local), TimeSeekOrigin.BeginTime);
        }

        private static void OnRendering(object? sender, EventArgs args)
        {
            long now = Stopwatch.GetTimestamp();
            double dt = (now - _lastTicks) / (double)Stopwatch.Frequency;
            _lastTicks = now;
            if (Playing && !Capturing) Advance(dt * Speed);
        }

        // ── Captura ────────────────────────────────────────────────────────────────

        public static string OutputRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "DynamicIsland.csproj")))
                dir = dir.Parent;
            string root = dir?.FullName ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Path.Combine(root, "animlab");
        }

        private static BitmapSource Render(FrameworkElement root, double scale)
        {
            int w = (int)Math.Ceiling(root.ActualWidth * scale), h = (int)Math.Ceiling(root.ActualHeight * scale);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x76)), null, new Rect(0, 0, w, h));
                dc.PushTransform(new ScaleTransform(scale, scale));
                dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                dc.Pop();
            }
            var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(visual);
            bmp.Freeze();
            return bmp;
        }

        private static void SavePng(BitmapSource bmp, string path)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
        }

        /// <summary>Dispara abrir/fechar e grava um PNG por frame (tempo virtual de 1/fps) + uma folha de contato.</summary>
        public static async Task<string> CaptureAsync(NativeIslandWindow window, bool open, int fps, Action<string> status)
        {
            string dir = Path.Combine(OutputRoot(), $"{DateTime.Now:yyyyMMdd_HHmmss}_{(open ? "abrir" : "fechar")}");
            Directory.CreateDirectory(dir);

            Capturing = true;
            try
            {
                Bypass = true;
                try { if (open) window.LabOpen(); else window.LabClose(); }
                finally { Bypass = false; }

                int frames = (int)Math.Ceiling((RemainingSeconds + 0.15) * fps) + 1;
                var shots = new List<BitmapSource>();
                for (int i = 0; i < frames; i++)
                {
                    Advance(i == 0 ? 0 : 1.0 / fps);
                    await Task.Delay(60);                       // deixa o relógio de animação e o layout assentarem
                    var bmp = Render(window.LabRoot, 1.5);
                    shots.Add(bmp);
                    SavePng(bmp, Path.Combine(dir, $"frame_{i:000}.png"));
                    status($"Capturando {i + 1}/{frames}...");
                }

                SaveSheet(shots, fps, dir);
                return dir;
            }
            finally { Capturing = false; }
        }

        private static void SaveSheet(List<BitmapSource> shots, int fps, string dir)
        {
            int step = Math.Max(1, (int)Math.Ceiling(shots.Count / 24.0));
            var pick = Enumerable.Range(0, shots.Count).Where(i => i % step == 0).ToList();
            const int cols = 6;
            double cellW = shots[0].PixelWidth * 0.5, cellH = shots[0].PixelHeight * 0.5;
            int rows = (int)Math.Ceiling(pick.Count / (double)cols);

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, cols * cellW, rows * cellH));
                for (int k = 0; k < pick.Count; k++)
                {
                    double x = k % cols * cellW, y = k / cols * cellH;
                    dc.DrawImage(shots[pick[k]], new Rect(x, y, cellW, cellH));
                    var ft = new FormattedText($"#{pick[k]}  {pick[k] * 1000.0 / fps:0} ms", System.Globalization.CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, new Typeface("Segoe UI"), 13, Brushes.Yellow, 1.0);
                    dc.DrawText(ft, new Point(x + 4, y + 2));
                }
            }
            var sheet = new RenderTargetBitmap((int)(cols * cellW), (int)(rows * cellH), 96, 96, PixelFormats.Pbgra32);
            sheet.Render(visual);
            SavePng(sheet, Path.Combine(dir, "folha.png"));
        }
    }

    internal sealed class AnimationLabWindow : Window
    {
        private readonly NativeIslandWindow _island;
        private readonly TextBlock _timeText = new() { Foreground = Brushes.White, FontFamily = new FontFamily("Consolas") };
        private readonly TextBlock _status = new() { Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap, FontSize = 11 };
        private readonly Button _play;
        private readonly ComboBox _speed = new() { Width = 70 };

        private static readonly (string Label, double Value)[] Speeds =
            { ("0.02x", 0.02), ("0.05x", 0.05), ("0.1x", 0.1), ("0.25x", 0.25), ("0.5x", 0.5), ("1x", 1.0) };

        public AnimationLabWindow(NativeIslandWindow island)
        {
            _island = island;
            Title = "Laboratório de animações";
            Width = 360; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            Background = new SolidColorBrush(Color.FromRgb(0x24, 0x24, 0x28));
            WindowStartupLocation = WindowStartupLocation.Manual;
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 20; Top = wa.Top + 20;

            foreach (var (label, _) in Speeds) _speed.Items.Add(label);
            _speed.SelectedIndex = 2;
            _speed.SelectionChanged += (_, _) => AnimationLab.Speed = Speeds[_speed.SelectedIndex].Value;

            _play = Btn("⏸ Pausar", () => { AnimationLab.Playing = !AnimationLab.Playing; Refresh(); });

            var panel = new StackPanel { Margin = new Thickness(12) };
            panel.Children.Add(Row(Label("Velocidade:"), _speed));
            panel.Children.Add(Row(Btn("Abrir", () => Trigger(true)), Btn("Fechar", () => Trigger(false)), _play));
            panel.Children.Add(Row(Btn("+1 frame", () => Step(1)), Btn("+5 frames", () => Step(5)), Btn("+1 s", () => Step(60))));
            panel.Children.Add(Row(Label("Captura (60 fps virtual):")));
            panel.Children.Add(Row(Btn("Capturar abertura", () => Capture(true)), Btn("Capturar fechamento", () => Capture(false))));
            panel.Children.Add(Row(_timeText));
            panel.Children.Add(_status);
            Content = panel;

            CompositionTarget.Rendering += (_, _) => Refresh();
            Loaded += (_, _) => Refresh();
        }

        private static TextBlock Label(string t) => new() { Text = t, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };

        private static Button Btn(string text, Action click)
        {
            var b = new Button { Content = text, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 6, 0) };
            b.Click += (_, _) => click();
            return b;
        }

        private static StackPanel Row(params UIElement[] items)
        {
            var r = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            foreach (var i in items) { if (i is FrameworkElement fe && fe is TextBlock) fe.Margin = new Thickness(0, 0, 8, 0); r.Children.Add(i); }
            return r;
        }

        private void Refresh()
        {
            _play.Content = AnimationLab.Playing ? "⏸ Pausar" : "▶ Tocar";
            _timeText.Text = $"t = {AnimationLab.Time:0.000} s   (frame {AnimationLab.Time * 60:0.0} @60fps)   restante {AnimationLab.RemainingSeconds:0.000} s";
        }

        private void Trigger(bool open)
        {
            AnimationLab.Bypass = true;
            try { if (open) _island.LabOpen(); else _island.LabClose(); }
            finally { AnimationLab.Bypass = false; }
        }

        private void Step(int frames)
        {
            AnimationLab.Playing = false;
            AnimationLab.Advance(frames / 60.0);
        }

        private async void Capture(bool open)
        {
            _status.Text = "Capturando...";
            try
            {
                string dir = await AnimationLab.CaptureAsync(_island, open, 60, s => _status.Text = s);
                _status.Text = "Frames salvos em:\n" + dir;
            }
            catch (Exception ex) { _status.Text = "Erro: " + ex.Message; }
        }
    }
}
