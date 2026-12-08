#region Using declarations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.AddOns
{
    // Shared read-only snapshot store. LocalFuturesMonitor publishes values calculated by its
    // existing pairs-return engine; this window only reads and plots those values.
    public sealed class PerformanceSnapshot
    {
        public DateTime Timestamp { get; private set; }
        public Dictionary<string, double> WeekInstrumentPnl { get; private set; }
        public Dictionary<string, double> WeekPairSpreads { get; private set; }
        public Dictionary<string, double> DayInstrumentPnl { get; private set; }
        public Dictionary<string, double> DayPairSpreads { get; private set; }

        public PerformanceSnapshot(DateTime timestamp, IDictionary<string, double> weekInstrumentPnl,
            IDictionary<string, double> weekPairSpreads, IDictionary<string, double> dayInstrumentPnl,
            IDictionary<string, double> dayPairSpreads)
        {
            Timestamp = timestamp;
            WeekInstrumentPnl = Copy(weekInstrumentPnl);
            WeekPairSpreads = Copy(weekPairSpreads);
            DayInstrumentPnl = Copy(dayInstrumentPnl);
            DayPairSpreads = Copy(dayPairSpreads);
        }

        // A view (Week or Day) has data only when all of its values were computed for this timestamp.
        public bool HasData(bool weekly)
        {
            return weekly
                ? WeekInstrumentPnl.Count > 0 && WeekPairSpreads.Count > 0
                : DayInstrumentPnl.Count > 0 && DayPairSpreads.Count > 0;
        }

        public Dictionary<string, double> GetInstrumentPnl(bool weekly)
        {
            return weekly ? WeekInstrumentPnl : DayInstrumentPnl;
        }

        public Dictionary<string, double> GetPairSpreads(bool weekly)
        {
            return weekly ? WeekPairSpreads : DayPairSpreads;
        }

        private static Dictionary<string, double> Copy(IDictionary<string, double> source)
        {
            return source == null ? new Dictionary<string, double>() : new Dictionary<string, double>(source);
        }
    }

    public static class PerformanceDataStore
    {
        private static readonly object Sync = new object();
        private static readonly List<PerformanceSnapshot> History = new List<PerformanceSnapshot>();
        private const int MaxSnapshots = 20000;

        public static void Publish(DateTime timestamp, IDictionary<string, double> weekInstrumentPnl,
            IDictionary<string, double> weekPairSpreads, IDictionary<string, double> dayInstrumentPnl,
            IDictionary<string, double> dayPairSpreads)
        {
            PerformanceSnapshot snapshot = new PerformanceSnapshot(timestamp, weekInstrumentPnl, weekPairSpreads,
                dayInstrumentPnl, dayPairSpreads);
            if (!snapshot.HasData(true) && !snapshot.HasData(false))
                return;

            lock (Sync)
            {
                // A repeated timestamp replaces the last point rather than creating a duplicate.
                if (History.Count > 0 && History[History.Count - 1].Timestamp == timestamp)
                    History[History.Count - 1] = snapshot;
                else if (History.Count == 0 || timestamp > History[History.Count - 1].Timestamp)
                    History.Add(snapshot);
                else
                {
                    // Rare out-of-order update: insert in timestamp order.
                    int index = History.FindIndex(p => p.Timestamp > timestamp);
                    if (index < 0) History.Add(snapshot);
                    else History.Insert(index, snapshot);
                }

                if (History.Count > MaxSnapshots)
                    History.RemoveRange(0, History.Count - MaxSnapshots);
            }
        }

        public static void Clear()
        {
            lock (Sync)
                History.Clear();
        }

        // End of the visible time range. Normally "now". When the newest snapshot is more than 30 minutes
        // away from now (market closed, weekend, or a PC clock/time-zone offset) the range ends at the newest
        // snapshot instead, so the window always shows the last stretch of trading.
        public static DateTime GetRangeEnd()
        {
            DateTime now = DateTime.Now;
            lock (Sync)
            {
                if (History.Count == 0) return now;
                DateTime newest = History[History.Count - 1].Timestamp;
                return Math.Abs((now - newest).TotalMinutes) > 30 ? newest : now;
            }
        }

        public static List<PerformanceSnapshot> GetRecent(TimeSpan range, DateTime rangeEnd)
        {
            DateTime cutoff = rangeEnd.Subtract(range);
            lock (Sync)
                return History.Where(p => p.Timestamp >= cutoff).ToList();
        }

        // Short progress/diagnostic text from the monitor, shown in the window when there is nothing to draw.
        private static string statusMessage = "Monitor has not reported yet. Is LocalFuturesMonitor enabled and compiled?";

        public static void SetStatus(string message)
        {
            lock (Sync) statusMessage = message;
        }

        public static string GetStatus()
        {
            lock (Sync) return statusMessage;
        }

        public static int Count
        {
            get { lock (Sync) return History.Count; }
        }
    }

    // ---- User drawings (lines, horizontal lines, bubbles, typed P&L levels) ----
    // Stored in chart coordinates (time + dollar value), so they stay put when the window is resized or the
    // History range changes. Kept in a static store so they survive closing and reopening the window
    // (they are cleared when NinjaScript is recompiled or NinjaTrader restarts).
    public enum DrawKind { Line, HLine, Bubble, Level }

    public class UserDrawing
    {
        public DrawKind Kind;
        public DateTime T1, T2;
        public double V1, V2;
        public string Text;
        public System.Windows.Media.Color Color;
    }

    public static class PerformanceDrawingStore
    {
        private static readonly object Sync = new object();
        private static readonly List<UserDrawing> Items = new List<UserDrawing>();

        public static void Add(UserDrawing drawing)
        {
            lock (Sync) Items.Add(drawing);
        }

        public static List<UserDrawing> Snapshot()
        {
            lock (Sync) return new List<UserDrawing>(Items);
        }

        public static void Remove(UserDrawing drawing)
        {
            lock (Sync) Items.Remove(drawing);
        }

        public static void RemoveLast()
        {
            lock (Sync)
                if (Items.Count > 0) Items.RemoveAt(Items.Count - 1);
        }

        public static void RemoveWhere(Func<UserDrawing, bool> predicate)
        {
            lock (Sync) Items.RemoveAll(new Predicate<UserDrawing>(predicate));
        }
    }

    // Adds Control Center > New > Futures Performance Window.
    public class PerformanceWindowAddOn : AddOnBase
    {
        private NTMenuItem menuItem;
        private NTMenuItem newMenu;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "PerformanceWindowAddOn";
                Description = "Displays the LocalFuturesMonitor performance history.";
            }
        }

        protected override void OnWindowCreated(Window window)
        {
            ControlCenter controlCenter = window as ControlCenter;
            if (controlCenter == null)
                return;

            newMenu = controlCenter.FindFirst("ControlCenterMenuItemNew") as NTMenuItem;
            if (newMenu == null)
                return;

            // Avoid adding the same item twice if NinjaTrader rebuilds the UI during a recompile.
            if (menuItem != null && newMenu.Items.Contains(menuItem))
                return;

            menuItem = new NTMenuItem
            {
                Header = "Futures Performance Window",
                Style = Application.Current.TryFindResource("MainMenuItem") as Style
            };
            menuItem.Click += OnMenuItemClick;
            newMenu.Items.Add(menuItem);
        }

        private void OnMenuItemClick(object sender, RoutedEventArgs e)
        {
            Core.Globals.RandomDispatcher.InvokeAsync(new Action(() => new PerformanceWindow().Show()));
        }

        protected override void OnWindowDestroyed(Window window)
        {
            if (!(window is ControlCenter))
                return;

            if (menuItem != null)
            {
                menuItem.Click -= OnMenuItemClick;
                if (newMenu != null && newMenu.Items.Contains(menuItem))
                    newMenu.Items.Remove(menuItem);
                menuItem = null;
                newMenu = null;
            }
        }
    }

    public class PerformanceWindow : NTWindow
    {
        private readonly Canvas pairCanvas = new Canvas();
        private readonly TextBlock statusText = new TextBlock();
        private readonly ComboBox rangeSelector = new ComboBox();
        private DateTime rangeEnd = DateTime.Now;   // right edge of the charts (see PerformanceDataStore.GetRangeEnd)
        // Start a new line segment when consecutive points are further apart than this (daily break, weekend).
        private const double LineBreakGapMinutes = 45;
        private readonly DispatcherTimer refreshTimer;

        // Crosshair state: where each chart's plot area sits, the elements drawn for the crosshair, and the mouse.
        private class ChartGeometry
        {
            public double Left, Right, Top, Bottom, MinValue, MaxValue, TotalSeconds;
            public DateTime StartTime;
        }

        private readonly Dictionary<Canvas, ChartGeometry> geometries = new Dictionary<Canvas, ChartGeometry>();
        private readonly Dictionary<Canvas, List<UIElement>> crosshairItems = new Dictionary<Canvas, List<UIElement>>();
        private Canvas hoverCanvas;
        private Point hoverPoint;

        // Drawing tools state.
        private enum Tool { None, Line, HLine, Bubble }
        private Tool activeTool = Tool.None;
        private bool pendingSet;                 // a Line has its first point placed and is waiting for the second
        private DateTime pendingTime;
        private double pendingValue;
        private readonly Button btnLine = new Button();
        private readonly Button btnHLine = new Button();
        private readonly Button btnBubble = new Button();
        private readonly TextBox bubbleBox = new TextBox();
        private readonly TextBox pnlBox = new TextBox();
        private readonly ComboBox colorSelector = new ComboBox();
        private readonly TextBlock hintText = new TextBlock();

        private static readonly string[] ColorNames = { "Yellow", "White", "Cyan", "Magenta", "Lime" };
        private static readonly System.Windows.Media.Color[] ColorValues =
        {
            System.Windows.Media.Color.FromRgb(255, 235, 59),
            System.Windows.Media.Color.FromRgb(255, 255, 255),
            System.Windows.Media.Color.FromRgb(0, 229, 255),
            System.Windows.Media.Color.FromRgb(255, 64, 255),
            System.Windows.Media.Color.FromRgb(124, 252, 0)
        };

        private readonly TimeSpan[] ranges =
        {
            TimeSpan.FromHours(8),
            TimeSpan.FromHours(12),
            TimeSpan.FromHours(24),
            TimeSpan.FromDays(3),
            TimeSpan.FromDays(7)
        };

        private readonly string[] rangeLabels =
        {
            "Intraday — last 8 hours",
            "Last 12 hours",
            "Last 24 hours",
            "Last 3 days",
            "Last 7 days"
        };

        private readonly Dictionary<string, Brush> instrumentColors = new Dictionary<string, Brush>
        {
            { "MNQ", Brushes.DodgerBlue },
            { "MGC", Brushes.DarkOrange },
            { "MCL", Brushes.SeaGreen },
            { "MBT", Brushes.MediumPurple }
        };

        private readonly Dictionary<string, Brush> pairColors = new Dictionary<string, Brush>
        {
            { "MNQ/MGC", Brushes.DodgerBlue },
            { "MNQ/MCL", Brushes.Crimson },
            { "MNQ/MBT", Brushes.DarkOrange },
            { "MGC/MCL", Brushes.SeaGreen },
            { "MGC/MBT", Brushes.MediumPurple },
            { "MCL/MBT", Brushes.DeepSkyBlue }
        };

        // Frozen so they can be used from any thread. Light gray = week leaders.
        private static Brush FrozenBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        // Softer line colors: light red / light orange for the top 2 pairs, light green / light blue for the top 2 futures.
        private static readonly Brush[] PairLineBrushes =
        {
            FrozenBrush(255, 125, 125),   // WK HIGH - light red
            FrozenBrush(255, 190, 105)    // WK 2ND  - light orange
        };

        private static readonly Brush[] LeaderLineBrushes =
        {
            FrozenBrush(135, 220, 135),   // WK #1 - light green
            FrozenBrush(135, 195, 255)    // WK #2 - light blue
        };

        public PerformanceWindow()
        {
            Title = "Futures Performance — Week Leaders";
            Width = 1280;
            Height = 900;
            MinWidth = 850;
            MinHeight = 600;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Brushes.Black;

            Grid root = new Grid { Margin = new Thickness(12) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            StackPanel top = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 0, 8) };
            TextBlock heading = new TextBlock
            {
                Text = "Futures Performance",
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.WhiteSmoke,
                Margin = new Thickness(0, 0, 0, 6)
            };
            top.Children.Add(heading);

            StackPanel controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            controls.Children.Add(new TextBlock
            {
                Text = "History:", VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.WhiteSmoke, Margin = new Thickness(0, 0, 8, 0)
            });
            rangeSelector.Width = 190;
            rangeSelector.Background = Brushes.Black;
            rangeSelector.Foreground = Brushes.WhiteSmoke;
            rangeSelector.Margin = new Thickness(0, 0, 14, 0);
            foreach (string label in rangeLabels)
                rangeSelector.Items.Add(label);
            rangeSelector.SelectedIndex = 0;
            rangeSelector.SelectionChanged += OnRangeChanged;
            controls.Children.Add(rangeSelector);

            statusText.Text = "Waiting for synchronized monitor snapshots…";
            statusText.VerticalAlignment = VerticalAlignment.Center;
            statusText.Foreground = Brushes.LightGray;
            controls.Children.Add(statusText);
            top.Children.Add(controls);
            top.Children.Add(BuildToolbar());
            Grid.SetRow(top, 0);
            root.Children.Add(top);

            Border pairPanel = BuildChartPanel("Week Leaders — Top 2 Pairs & Top 2 Futures (since Sunday 5 PM CT)", pairCanvas);
            pairPanel.Margin = new Thickness(0, 0, 0, 0);
            Grid.SetRow(pairPanel, 1);
            root.Children.Add(pairPanel);

            Content = root;
            foreach (Canvas chart in new[] { pairCanvas })
            {
                chart.Cursor = System.Windows.Input.Cursors.Cross;
                chart.MouseMove += OnChartMouseMove;
                chart.MouseLeave += OnChartMouseLeave;
                chart.MouseLeftButtonDown += OnChartLeftDown;
                chart.MouseRightButtonDown += OnChartRightDown;
            }
            KeyDown += OnWindowKeyDown;
            SizeChanged += OnWindowSizeChanged;
            Closed += OnWindowClosed;

            refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            refreshTimer.Tick += OnRefreshTick;
            refreshTimer.Start();
            RefreshCharts();
        }

        // ---- Drawing toolbar: tool buttons, color, bubble text, P&L level box ----
        private StackPanel BuildToolbar()
        {
            StackPanel bar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0)
            };

            bar.Children.Add(MakeLabel("Draw:"));
            StyleButton(btnLine, "Line", (s, e) => SelectTool(Tool.Line));
            StyleButton(btnHLine, "H-Line", (s, e) => SelectTool(Tool.HLine));
            StyleButton(btnBubble, "Bubble", (s, e) => SelectTool(Tool.Bubble));
            bar.Children.Add(btnLine);
            bar.Children.Add(btnHLine);
            bar.Children.Add(btnBubble);

            bar.Children.Add(MakeLabel("Color:"));
            colorSelector.Width = 85;
            colorSelector.Background = Brushes.Black;
            colorSelector.Foreground = Brushes.WhiteSmoke;
            colorSelector.Margin = new Thickness(0, 0, 12, 0);
            foreach (string name in ColorNames)
                colorSelector.Items.Add(name);
            colorSelector.SelectedIndex = 0;
            bar.Children.Add(colorSelector);

            bar.Children.Add(MakeLabel("Bubble text:"));
            StyleBox(bubbleBox, 110);
            bubbleBox.ToolTip = "Text for the next bubble. Leave empty to label the bubble with the dollar value where you click.";
            bar.Children.Add(bubbleBox);

            Button undo = new Button();
            StyleButton(undo, "Undo", (s, e) => { PerformanceDrawingStore.RemoveLast(); RefreshCharts(); });
            Button clear = new Button();
            StyleButton(clear, "Clear Drawings", (s, e) =>
            {
                PerformanceDrawingStore.RemoveWhere(d => d.Kind != DrawKind.Level);
                pendingSet = false;
                UpdateToolUi();
                RefreshCharts();
            });
            bar.Children.Add(undo);
            bar.Children.Add(clear);

            bar.Children.Add(new Border { Width = 1, Background = Brushes.DimGray, Margin = new Thickness(6, 2, 14, 2) });

            bar.Children.Add(MakeLabel("My P&L $:"));
            StyleBox(pnlBox, 80);
            pnlBox.ToolTip = "Type a P&L amount (e.g. 450 or -300) and press Enter to draw that level on the chart.";
            pnlBox.KeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter)
                {
                    AddPnlLevel();
                    e.Handled = true;
                }
            };
            bar.Children.Add(pnlBox);

            Button addPnl = new Button();
            StyleButton(addPnl, "Add Level", (s, e) => AddPnlLevel());
            Button clearPnl = new Button();
            StyleButton(clearPnl, "Clear Levels", (s, e) =>
            {
                PerformanceDrawingStore.RemoveWhere(d => d.Kind == DrawKind.Level);
                RefreshCharts();
            });
            bar.Children.Add(addPnl);
            bar.Children.Add(clearPnl);

            hintText.VerticalAlignment = VerticalAlignment.Center;
            hintText.Foreground = Brushes.Gold;
            hintText.Margin = new Thickness(8, 0, 0, 0);
            bar.Children.Add(hintText);

            UpdateToolUi();
            return bar;
        }

        private static TextBlock MakeLabel(string text)
        {
            return new TextBlock
            {
                Text = text,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.WhiteSmoke,
                Margin = new Thickness(0, 0, 6, 0)
            };
        }

        private static void StyleButton(Button button, string text, RoutedEventHandler onClick)
        {
            button.Content = text;
            button.Padding = new Thickness(10, 2, 10, 2);
            button.Margin = new Thickness(0, 0, 6, 0);
            button.Background = Brushes.Black;
            button.Foreground = Brushes.WhiteSmoke;
            button.BorderBrush = Brushes.DimGray;
            button.Click += onClick;
        }

        private static void StyleBox(TextBox box, double width)
        {
            box.Width = width;
            box.Background = Brushes.Black;
            box.Foreground = Brushes.WhiteSmoke;
            box.CaretBrush = Brushes.WhiteSmoke;
            box.BorderBrush = Brushes.DimGray;
            box.Margin = new Thickness(0, 0, 8, 0);
            box.VerticalContentAlignment = VerticalAlignment.Center;
        }

        private void SelectTool(Tool tool)
        {
            activeTool = activeTool == tool ? Tool.None : tool;   // clicking the active tool turns it off
            pendingSet = false;
            UpdateToolUi();
            RefreshCharts();
        }

        private void UpdateToolUi()
        {
            Brush on = FrozenBrush(60, 90, 140);
            btnLine.Background = activeTool == Tool.Line ? on : Brushes.Black;
            btnHLine.Background = activeTool == Tool.HLine ? on : Brushes.Black;
            btnBubble.Background = activeTool == Tool.Bubble ? on : Brushes.Black;

            switch (activeTool)
            {
                case Tool.Line:
                    hintText.Text = pendingSet ? "Click the end point  (Esc cancels)"
                        : "Line: click the start point  (right-click a drawing to delete, Esc to exit)";
                    break;
                case Tool.HLine:
                    hintText.Text = "H-Line: click a level  (right-click a drawing to delete, Esc to exit)";
                    break;
                case Tool.Bubble:
                    hintText.Text = "Bubble: click to place it  (right-click a drawing to delete, Esc to exit)";
                    break;
                default:
                    hintText.Text = "";
                    break;
            }
        }

        private System.Windows.Media.Color SelectedColor
        {
            get
            {
                int index = colorSelector.SelectedIndex;
                return index >= 0 && index < ColorValues.Length ? ColorValues[index] : ColorValues[0];
            }
        }

        private void AddPnlLevel()
        {
            double value;
            string text = pnlBox.Text.Trim();
            if (text.Length == 0 ||
                !double.TryParse(text, NumberStyles.Any, CultureInfo.GetCultureInfo("en-US"), out value) ||
                double.IsNaN(value) || double.IsInfinity(value))
            {
                hintText.Text = "Enter a dollar amount, e.g. 450 or -300";
                return;
            }

            PerformanceDrawingStore.Add(new UserDrawing
            {
                Kind = DrawKind.Level,
                V1 = value,
                Text = "P&L " + FormatDollar(value),
                Color = SelectedColor
            });
            pnlBox.Clear();
            hintText.Text = "Level added  (right-click it on the chart to remove)";
            RefreshCharts();
        }

        private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                activeTool = Tool.None;
                pendingSet = false;
                UpdateToolUi();
                RefreshCharts();
            }
        }

        private Border BuildChartPanel(string title, Canvas chartCanvas)
        {
            Border border = new Border
            {
                BorderBrush = Brushes.DimGray,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(8),
                Background = Brushes.Black
            };

            Grid panel = new Grid();
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            TextBlock titleBlock = new TextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.WhiteSmoke,
                Margin = new Thickness(0, 0, 0, 5)
            };
            panel.Children.Add(titleBlock);

            chartCanvas.Background = Brushes.Black;
            Grid.SetRow(chartCanvas, 1);
            panel.Children.Add(chartCanvas);
            border.Child = panel;
            return border;
        }

        private void OnRangeChanged(object sender, SelectionChangedEventArgs e)
        {
            RefreshCharts();
        }

        private void OnRefreshTick(object sender, EventArgs e)
        {
            RefreshCharts();
        }

        private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
        {
            RefreshCharts();
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            if (refreshTimer != null)
            {
                refreshTimer.Stop();
                refreshTimer.Tick -= OnRefreshTick;
            }
            SizeChanged -= OnWindowSizeChanged;
            KeyDown -= OnWindowKeyDown;
            Closed -= OnWindowClosed;
            rangeSelector.SelectionChanged -= OnRangeChanged;
            foreach (Canvas chart in new[] { pairCanvas })
            {
                chart.MouseMove -= OnChartMouseMove;
                chart.MouseLeave -= OnChartMouseLeave;
                chart.MouseLeftButtonDown -= OnChartLeftDown;
                chart.MouseRightButtonDown -= OnChartRightDown;
            }
        }

        private TimeSpan SelectedRange
        {
            get
            {
                int index = rangeSelector.SelectedIndex;
                if (index < 0 || index >= ranges.Length)
                    return ranges[0];
                return ranges[index];
            }
        }

        // The window only shows week leaders now (anchor: Sunday 5 PM CT).
        private bool WeeklySelected
        {
            get { return true; }
        }

        // MBT is excluded from the leader rankings, so it can never appear as a leader leg or in a leader pair.
        private const string ExcludedLeg = "MBT";
        private static readonly string[] LegNames = { "MNQ", "MGC", "MCL" };
        private static readonly string[] PairNames = { "MNQ/MGC", "MNQ/MCL", "MGC/MCL" };

        // Lines drawn on the chart (white week-high pair lines, gray week-leader future lines) with their right-edge tag text.
        private class ExtraLine
        {
            public string Tag;
            public Brush Brush;
            public double Thickness;
            public bool Dashed;
            public List<KeyValuePair<DateTime, double>> Points = new List<KeyValuePair<DateTime, double>>();
        }

        private class TagInfo
        {
            public double Y;
            public string Text;
            public Brush Fill;
        }

        private void RefreshCharts()
        {
            if (!IsLoaded && ActualWidth <= 0)
                return;

            bool weekly = WeeklySelected;
            rangeEnd = PerformanceDataStore.GetRangeEnd();
            List<PerformanceSnapshot> recent = PerformanceDataStore.GetRecent(SelectedRange, rangeEnd);
            List<PerformanceSnapshot> snapshots = recent.Where(p => p.HasData(weekly)).ToList();
            List<string> weekLeaders;
            List<ExtraLine> extras = BuildExtraLines(recent, out weekLeaders);

            // Only the leader lines (WK HIGH / WK 2ND pairs, WK #1 / WK #2 futures) are drawn, so there are
            // no additional per-pair colored series.
            string[] pairSeries = new string[0];

            DrawChart(pairCanvas, snapshots, pairSeries, pairColors, true, weekly, extras);
            UpdateCrosshair();

            if (snapshots.Count == 0)
            {
                statusText.Text = "No data in this view. Monitor status: " + PerformanceDataStore.GetStatus();
                return;
            }

            PerformanceSnapshot latest = snapshots[snapshots.Count - 1];
            Dictionary<string, double> legs = latest.GetInstrumentPnl(weekly);
            Dictionary<string, double> spreads = latest.GetPairSpreads(weekly);
            KeyValuePair<string, double> bestLeg = legs.Where(p => p.Key != ExcludedLeg).OrderByDescending(p => p.Value).First();
            KeyValuePair<string, double> widestPair = spreads.Where(p => PairNames.Contains(p.Key))
                .OrderByDescending(p => Math.Abs(p.Value)).First();
            string pairLeaderDirection = widestPair.Value >= 0
                ? "long " + widestPair.Key.Split('/')[0] + " / short " + widestPair.Key.Split('/')[1]
                : "long " + widestPair.Key.Split('/')[1] + " / short " + widestPair.Key.Split('/')[0];
            statusText.Text = "Points: " + snapshots.Count +
                "  |  Top leg: " + bestLeg.Key + " " + FormatDollar(bestLeg.Value) +
                "  |  Widest pair: " + widestPair.Key + " " + FormatDollar(widestPair.Value) +
                " (" + pairLeaderDirection + ")" +
                "  |  Anchor: WEEK (since Sunday 5 PM CT)" +
                ((DateTime.Now - rangeEnd).TotalMinutes > 1 || (DateTime.Now - rangeEnd).TotalMinutes < -1
                    ? "  |  Market closed: range ends " + rangeEnd.ToString("ddd HH:mm") : "");
        }

        // Most recent Sunday 5 PM CT at or before the given time (same rule as the monitor's weekly anchor).
        private static DateTime WeekStartFor(DateTime time)
        {
            DateTime candidate = time.Date.AddDays(-(int)time.DayOfWeek).AddHours(17);
            if (time <= candidate) candidate = candidate.AddDays(-7);
            return candidate;
        }

        private static string LongShort(string pair, double sign)
        {
            string[] parts = pair.Split('/');
            return sign >= 0 ? "L " + parts[0] + " / S " + parts[1] : "L " + parts[1] + " / S " + parts[0];
        }

        // The white week-high pair lines and gray week-leader future lines from the thinkScript study.
        // Which pairs/futures they follow is decided at the newest snapshot, and they are drawn for the
        // current week only (since Sunday 5 PM CT).
        private List<ExtraLine> BuildExtraLines(List<PerformanceSnapshot> recent, out List<string> weekLeaders)
        {
            weekLeaders = new List<string>();
            List<ExtraLine> lines = new List<ExtraLine>();
            List<PerformanceSnapshot> weekSnaps = recent.Where(p => p.HasData(true)).ToList();
            if (weekSnaps.Count == 0)
                return lines;

            PerformanceSnapshot latestWeek = weekSnaps[weekSnaps.Count - 1];
            DateTime weekStart = WeekStartFor(latestWeek.Timestamp);
            List<PerformanceSnapshot> currentWeek = weekSnaps.Where(p => p.Timestamp > weekStart).ToList();
            if (currentWeek.Count == 0)
                return lines;

            // WK HIGH = widest weekly pair spread, WK 2ND = second widest. Each is drawn in its winning
            // direction at the newest snapshot, so both end at or above zero.
            List<string> ranked = PairNames.Where(n => latestWeek.WeekPairSpreads.ContainsKey(n))
                .OrderByDescending(n => Math.Abs(latestWeek.WeekPairSpreads[n])).ToList();
            string[] labels = { "WK HIGH", "WK 2ND" };
            double[] weights = { 2, 1 };
            for (int i = 0; i < labels.Length && i < ranked.Count; i++)
            {
                string pair = ranked[i];
                weekLeaders.Add(pair);
                double latestValue = latestWeek.WeekPairSpreads[pair];
                double sign = latestValue >= 0 ? 1 : -1;
                ExtraLine line = new ExtraLine
                {
                    Brush = PairLineBrushes[i],
                    Thickness = weights[i],
                    Dashed = false,
                    Tag = labels[i] + " " + LongShort(pair, sign) + " " + FormatDollar(Math.Abs(latestValue))
                };
                foreach (PerformanceSnapshot snapshot in currentWeek)
                {
                    double value;
                    if (snapshot.WeekPairSpreads.TryGetValue(pair, out value))
                        line.Points.Add(new KeyValuePair<DateTime, double>(snapshot.Timestamp, sign * value));
                }
                lines.Add(line);
            }

            AddLeaderLines(lines, currentWeek, true, "WK", LeaderLineBrushes);
            return lines;
        }

        // #1 and #2 = the best and second-best individual future at each snapshot (so the line can hop between
        // contracts), tagged with whichever contracts hold those ranks at the newest snapshot.
        private void AddLeaderLines(List<ExtraLine> lines, List<PerformanceSnapshot> snapshots, bool weekly,
            string prefix, Brush[] brushes)
        {
            if (snapshots.Count == 0)
                return;

            List<KeyValuePair<string, double>> latestRanked = snapshots[snapshots.Count - 1]
                .GetInstrumentPnl(weekly).Where(p => p.Key != ExcludedLeg).OrderByDescending(p => p.Value).ToList();
            for (int rank = 0; rank < 2 && rank < latestRanked.Count; rank++)
            {
                ExtraLine line = new ExtraLine
                {
                    Brush = brushes[rank],
                    Thickness = rank == 0 ? 3 : 1,
                    Dashed = rank == 1,
                    Tag = prefix + " #" + (rank + 1) + " " + latestRanked[rank].Key + " " +
                          FormatDollar(latestRanked[rank].Value)
                };
                foreach (PerformanceSnapshot snapshot in snapshots)
                {
                    List<double> values = snapshot.GetInstrumentPnl(weekly).Where(p => p.Key != ExcludedLeg)
                        .Select(p => p.Value).OrderByDescending(v => v).ToList();
                    if (values.Count > rank)
                        line.Points.Add(new KeyValuePair<DateTime, double>(snapshot.Timestamp, values[rank]));
                }
                lines.Add(line);
            }
        }

        private static readonly double[] YSteps =
            { 100, 200, 250, 500, 1000, 2000, 2500, 5000, 10000, 20000, 25000, 50000, 100000 };

        // ---- Chart coordinate helpers (shared by drawings, hit-testing and the crosshair) ----
        private static double XOf(ChartGeometry geo, DateTime time)
        {
            return geo.Left + ((time - geo.StartTime).TotalSeconds / geo.TotalSeconds) * (geo.Right - geo.Left);
        }

        private static double YOf(ChartGeometry geo, double value)
        {
            return ProjectY(value, geo.MinValue, geo.MaxValue, geo.Top, geo.Bottom);
        }

        private static DateTime TimeAt(ChartGeometry geo, double x)
        {
            return geo.StartTime.AddSeconds((x - geo.Left) / (geo.Right - geo.Left) * geo.TotalSeconds);
        }

        private static double ValueAt(ChartGeometry geo, double y)
        {
            return geo.MaxValue - (y - geo.Top) / (geo.Bottom - geo.Top) * (geo.MaxValue - geo.MinValue);
        }

        private static bool InPlot(ChartGeometry geo, Point p)
        {
            return p.X >= geo.Left && p.X <= geo.Right && p.Y >= geo.Top && p.Y <= geo.Bottom;
        }

        // Liang-Barsky: trims a segment to the plot rectangle so lines never spill over the axes.
        private static bool ClipSegment(ref double x1, ref double y1, ref double x2, ref double y2,
            double xmin, double ymin, double xmax, double ymax)
        {
            double t0 = 0, t1 = 1, dx = x2 - x1, dy = y2 - y1;
            double[] p = { -dx, dx, -dy, dy };
            double[] q = { x1 - xmin, xmax - x1, y1 - ymin, ymax - y1 };
            for (int i = 0; i < 4; i++)
            {
                if (p[i] == 0)
                {
                    if (q[i] < 0) return false;
                }
                else
                {
                    double r = q[i] / p[i];
                    if (p[i] < 0)
                    {
                        if (r > t1) return false;
                        if (r > t0) t0 = r;
                    }
                    else
                    {
                        if (r < t0) return false;
                        if (r < t1) t1 = r;
                    }
                }
            }
            double nx1 = x1 + t0 * dx, ny1 = y1 + t0 * dy, nx2 = x1 + t1 * dx, ny2 = y1 + t1 * dy;
            x1 = nx1; y1 = ny1; x2 = nx2; y2 = ny2;
            return true;
        }

        private static System.Windows.Rect BubbleRect(ChartGeometry geo, string text, double x, double y)
        {
            double w = text.Length * 6.2 + 10, h = 16;
            double bx = x + 8;
            if (bx + w > geo.Right) bx = x - 8 - w;
            if (bx < geo.Left) bx = geo.Left;
            double by = y - 22;
            if (by < geo.Top) by = y + 6;
            return new System.Windows.Rect(bx, by, w, h);
        }

        // ---- Placing and deleting drawings ----
        private void OnChartLeftDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            Canvas canvas = sender as Canvas;
            if (canvas == null || activeTool == Tool.None) return;
            ChartGeometry geo;
            if (!geometries.TryGetValue(canvas, out geo)) return;
            Point p = e.GetPosition(canvas);
            if (!InPlot(geo, p)) return;

            DateTime time = TimeAt(geo, p.X);
            double value = ValueAt(geo, p.Y);
            System.Windows.Media.Color color = SelectedColor;

            switch (activeTool)
            {
                case Tool.Line:
                    if (!pendingSet)
                    {
                        pendingSet = true;
                        pendingTime = time;
                        pendingValue = value;
                    }
                    else
                    {
                        PerformanceDrawingStore.Add(new UserDrawing
                        {
                            Kind = DrawKind.Line, T1 = pendingTime, V1 = pendingValue,
                            T2 = time, V2 = value, Color = color
                        });
                        pendingSet = false;
                    }
                    break;
                case Tool.HLine:
                    PerformanceDrawingStore.Add(new UserDrawing { Kind = DrawKind.HLine, V1 = value, Color = color });
                    break;
                case Tool.Bubble:
                    string text = bubbleBox.Text.Trim();
                    if (text.Length == 0) text = FormatDollar(value);
                    PerformanceDrawingStore.Add(new UserDrawing
                    {
                        Kind = DrawKind.Bubble, T1 = time, V1 = value, Text = text, Color = color
                    });
                    break;
            }

            UpdateToolUi();
            RefreshCharts();
            e.Handled = true;
        }

        // Right-click: cancel a half-drawn line, otherwise delete the drawing nearest to the cursor.
        private void OnChartRightDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            Canvas canvas = sender as Canvas;
            if (canvas == null) return;

            if (pendingSet)
            {
                pendingSet = false;
                UpdateToolUi();
                RefreshCharts();
                e.Handled = true;
                return;
            }

            ChartGeometry geo;
            if (!geometries.TryGetValue(canvas, out geo)) return;
            Point p = e.GetPosition(canvas);
            if (!InPlot(geo, p)) return;

            UserDrawing nearest = null;
            double best = 10;   // pixels
            foreach (UserDrawing d in PerformanceDrawingStore.Snapshot())
            {
                double distance = DrawingDistance(geo, d, p);
                if (distance < best)
                {
                    best = distance;
                    nearest = d;
                }
            }

            if (nearest != null)
            {
                PerformanceDrawingStore.Remove(nearest);
                RefreshCharts();
                e.Handled = true;
            }
        }

        private static double DrawingDistance(ChartGeometry geo, UserDrawing d, Point p)
        {
            switch (d.Kind)
            {
                case DrawKind.HLine:
                case DrawKind.Level:
                    return Math.Abs(YOf(geo, d.V1) - p.Y);
                case DrawKind.Bubble:
                {
                    double x = XOf(geo, d.T1), y = YOf(geo, d.V1);
                    System.Windows.Rect r = BubbleRect(geo, d.Text ?? "", x, y);
                    if (r.Contains(p)) return 0;
                    return Math.Sqrt((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y));
                }
                default:
                {
                    double x1 = XOf(geo, d.T1), y1 = YOf(geo, d.V1), x2 = XOf(geo, d.T2), y2 = YOf(geo, d.V2);
                    double dx = x2 - x1, dy = y2 - y1;
                    double lengthSquared = dx * dx + dy * dy;
                    double t = lengthSquared < 1e-9 ? 0 : ((p.X - x1) * dx + (p.Y - y1) * dy) / lengthSquared;
                    t = Math.Max(0, Math.Min(1, t));
                    double cx = x1 + t * dx, cy = y1 + t * dy;
                    return Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy));
                }
            }
        }

        // Draws the user's lines / bubbles / levels. Horizontal lines and P&L levels also add a tag in the
        // right-edge column (through DrawTags, so they never overlap the other tags).
        private void DrawUserDrawings(Canvas canvas, ChartGeometry geo, List<UserDrawing> items, List<TagInfo> tags)
        {
            foreach (UserDrawing d in items)
            {
                Brush brush = FrozenBrush(d.Color.R, d.Color.G, d.Color.B);
                switch (d.Kind)
                {
                    case DrawKind.Line:
                    {
                        double x1 = XOf(geo, d.T1), y1 = YOf(geo, d.V1), x2 = XOf(geo, d.T2), y2 = YOf(geo, d.V2);
                        if (ClipSegment(ref x1, ref y1, ref x2, ref y2, geo.Left, geo.Top, geo.Right, geo.Bottom))
                            AddLine(canvas, x1, y1, x2, y2, brush, 1.5);
                        break;
                    }
                    case DrawKind.HLine:
                    case DrawKind.Level:
                    {
                        double y = YOf(geo, d.V1);
                        if (y < geo.Top || y > geo.Bottom) break;
                        if (d.Kind == DrawKind.Level)
                            AddDashedLine(canvas, geo.Left, y, geo.Right, y, brush);
                        else
                            AddLine(canvas, geo.Left, y, geo.Right, y, brush, 1);
                        tags.Add(new TagInfo
                        {
                            Y = y,
                            Text = d.Kind == DrawKind.Level ? (d.Text ?? FormatDollar(d.V1)) : FormatDollar(d.V1),
                            Fill = brush
                        });
                        break;
                    }
                    case DrawKind.Bubble:
                    {
                        double x = XOf(geo, d.T1), y = YOf(geo, d.V1);
                        if (x < geo.Left || x > geo.Right || y < geo.Top || y > geo.Bottom) break;
                        string text = d.Text ?? "";
                        System.Windows.Rect r = BubbleRect(geo, text, x, y);
                        AddLine(canvas, x, y, x < r.X ? r.Left : r.Right, r.Top + r.Height / 2, brush, 1);

                        Ellipse dot = new Ellipse { Width = 6, Height = 6, Fill = brush, IsHitTestVisible = false };
                        canvas.Children.Add(dot);
                        Canvas.SetLeft(dot, x - 3);
                        Canvas.SetTop(dot, y - 3);

                        double luminance = 0.299 * d.Color.R + 0.587 * d.Color.G + 0.114 * d.Color.B;
                        Border box = new Border
                        {
                            Background = brush,
                            CornerRadius = new CornerRadius(2),
                            Width = r.Width,
                            Height = r.Height,
                            IsHitTestVisible = false,
                            Child = new TextBlock
                            {
                                Text = text,
                                Foreground = luminance > 140 ? Brushes.Black : Brushes.White,
                                FontSize = 10,
                                FontWeight = FontWeights.SemiBold,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        };
                        canvas.Children.Add(box);
                        Canvas.SetLeft(box, r.X);
                        Canvas.SetTop(box, r.Y);
                        break;
                    }
                }
            }
        }

        // ---- Crosshair (the thinkorswim "Cross" cursor) ----
        // A vertical line follows the mouse on both charts (same time on each), a horizontal line on the chart
        // under the mouse, and the dollar value and time are shown in boxes on the axes.
        private void OnChartMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            Canvas canvas = sender as Canvas;
            if (canvas == null) return;
            hoverCanvas = canvas;
            hoverPoint = e.GetPosition(canvas);
            UpdateCrosshair();
        }

        private void OnChartMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            hoverCanvas = null;
            UpdateCrosshair();
        }

        private void UpdateCrosshair()
        {
            Canvas[] charts = { pairCanvas };
            foreach (Canvas chart in charts)
            {
                List<UIElement> items;
                if (crosshairItems.TryGetValue(chart, out items))
                {
                    foreach (UIElement item in items)
                        chart.Children.Remove(item);
                    items.Clear();
                }
            }

            if (hoverCanvas == null) return;
            ChartGeometry hoverGeo;
            if (!geometries.TryGetValue(hoverCanvas, out hoverGeo)) return;
            double mx = hoverPoint.X, my = hoverPoint.Y;
            if (mx < hoverGeo.Left || mx > hoverGeo.Right || my < hoverGeo.Top || my > hoverGeo.Bottom) return;

            DateTime time = hoverGeo.StartTime.AddSeconds(
                (mx - hoverGeo.Left) / (hoverGeo.Right - hoverGeo.Left) * hoverGeo.TotalSeconds);
            double value = hoverGeo.MaxValue -
                (my - hoverGeo.Top) / (hoverGeo.Bottom - hoverGeo.Top) * (hoverGeo.MaxValue - hoverGeo.MinValue);
            string timeText = time.ToString("ddd HH:mm", CultureInfo.GetCultureInfo("en-US"));
            double timeBoxWidth = timeText.Length * 6.4 + 12;

            foreach (Canvas chart in charts)
            {
                ChartGeometry geo;
                if (!geometries.TryGetValue(chart, out geo)) continue;

                double x = geo.Left + ((time - geo.StartTime).TotalSeconds / geo.TotalSeconds) * (geo.Right - geo.Left);
                AddCrosshairLine(chart, x, geo.Top, x, geo.Bottom);
                double boxLeft = Math.Max(0, Math.Min(x - timeBoxWidth / 2, chart.ActualWidth - timeBoxWidth));
                AddCrosshairLabel(chart, timeText, boxLeft, geo.Bottom + 3, timeBoxWidth);

                if (chart == hoverCanvas)
                {
                    AddCrosshairLine(chart, geo.Left, my, geo.Right, my);
                    // Place the crosshair value label on the right axis, alongside the end-of-line price tags.
                    // Occasional overlap with those tags is intentional; the right axis is preferred.
                    string valueText = FormatDollar(value);
                    double valueLabelWidth = Math.Max(60, valueText.Length * 6.4 + 12);
                    AddCrosshairLabel(chart, valueText, geo.Right + 4, my - 8, valueLabelWidth);

                    // Rubber-band preview of the line being drawn.
                    if (activeTool == Tool.Line && pendingSet)
                    {
                        double px1 = XOf(geo, pendingTime), py1 = YOf(geo, pendingValue), px2 = mx, py2 = my;
                        if (ClipSegment(ref px1, ref py1, ref px2, ref py2, geo.Left, geo.Top, geo.Right, geo.Bottom))
                        {
                            System.Windows.Media.Color c = SelectedColor;
                            AddCrosshairItem(chart, new System.Windows.Shapes.Line
                            {
                                X1 = px1, Y1 = py1, X2 = px2, Y2 = py2,
                                Stroke = FrozenBrush(c.R, c.G, c.B), StrokeThickness = 1.5,
                                StrokeDashArray = new DoubleCollection(new double[] { 4, 3 }),
                                SnapsToDevicePixels = true
                            });
                        }
                    }
                }
            }
        }

        private void AddCrosshairItem(Canvas chart, UIElement item)
        {
            item.IsHitTestVisible = false;
            chart.Children.Add(item);
            List<UIElement> items;
            if (!crosshairItems.TryGetValue(chart, out items))
            {
                items = new List<UIElement>();
                crosshairItems[chart] = items;
            }
            items.Add(item);
        }

        private void AddCrosshairLine(Canvas chart, double x1, double y1, double x2, double y2)
        {
            AddCrosshairItem(chart, new System.Windows.Shapes.Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = Brushes.Silver, StrokeThickness = 1, SnapsToDevicePixels = true
            });
        }

        private void AddCrosshairLabel(Canvas chart, string text, double x, double y, double width)
        {
            Border box = new Border
            {
                Background = Brushes.Gainsboro,
                CornerRadius = new CornerRadius(2),
                Width = width,
                Height = 16,
                Child = new TextBlock
                {
                    Text = text,
                    Foreground = Brushes.Black,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(box, x);
            Canvas.SetTop(box, y);
            AddCrosshairItem(chart, box);
        }

        private const double TagAreaWidth = 215;   // right margin reserved for the end-of-line tags

        private static double ProjectY(double value, double minValue, double maxValue, double top, double bottom)
        {
            return bottom - ((value - minValue) / (maxValue - minValue)) * (bottom - top);
        }

        private void DrawChart(Canvas canvas, IList<PerformanceSnapshot> snapshots, string[] seriesNames,
            IDictionary<string, Brush> colors, bool isPairChart, bool weekly, IList<ExtraLine> extras)
        {
            canvas.Children.Clear();
            geometries.Remove(canvas);
            crosshairItems.Remove(canvas);
            double width = canvas.ActualWidth;
            double height = canvas.ActualHeight;
            if (width < 150 || height < 100)
                return;

            bool showTags = width >= 700;
            double left = 68;
            double right = width - (showTags ? TagAreaWidth : 18);
            double top = 12;
            double bottom = height - 32;
            if (right <= left || bottom <= top)
                return;

            if (snapshots == null || snapshots.Count == 0)
            {
                AddText(canvas, "Waiting for synchronized live snapshots…", left + 12, top + 12, Brushes.LightGray, 12);
                AddLine(canvas, left, bottom, right, bottom, Brushes.DimGray, 1);
                return;
            }

            Func<PerformanceSnapshot, string, double?> getValue = (snapshot, name) =>
            {
                double value;
                IDictionary<string, double> values = isPairChart ? snapshot.GetPairSpreads(weekly) : snapshot.GetInstrumentPnl(weekly);
                if (values != null && values.TryGetValue(name, out value)) return value;
                return null;
            };

            // Per-series points, built once and used for both the value scale and the drawing.
            Dictionary<string, List<KeyValuePair<DateTime, double>>> seriesPoints =
                new Dictionary<string, List<KeyValuePair<DateTime, double>>>();
            Dictionary<string, double> seriesSign = new Dictionary<string, double>();
            List<double> allValues = new List<double>();
            foreach (string name in seriesNames)
            {
                List<KeyValuePair<DateTime, double>> points = new List<KeyValuePair<DateTime, double>>();
                foreach (PerformanceSnapshot snapshot in snapshots)
                {
                    double? value = getValue(snapshot, name);
                    if (value.HasValue && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value))
                        points.Add(new KeyValuePair<DateTime, double>(snapshot.Timestamp, value.Value));
                }

                // Pair lines are drawn in their winning direction at the newest snapshot (as in the thinkScript),
                // so every pair line ends at or above zero and its tag's "L x / S y" matches the line. Earlier
                // dips below zero show when that direction was the losing side.
                double sign = isPairChart && points.Count > 0 && points[points.Count - 1].Value < 0 ? -1 : 1;
                if (sign < 0)
                {
                    for (int k = 0; k < points.Count; k++)
                        points[k] = new KeyValuePair<DateTime, double>(points[k].Key, -points[k].Value);
                }
                foreach (KeyValuePair<DateTime, double> point in points)
                    allValues.Add(point.Value);
                seriesSign[name] = sign;
                seriesPoints[name] = points;
            }
            if (extras != null)
            {
                foreach (ExtraLine extra in extras)
                    foreach (KeyValuePair<DateTime, double> point in extra.Points)
                        if (!double.IsNaN(point.Value) && !double.IsInfinity(point.Value))
                            allValues.Add(point.Value);
            }

            // Typed P&L levels widen the value scale so they are always visible.
            List<UserDrawing> userItems = PerformanceDrawingStore.Snapshot();
            foreach (UserDrawing d in userItems)
                if (d.Kind == DrawKind.Level)
                    allValues.Add(d.V1);

            if (allValues.Count == 0)
            {
                AddText(canvas, "Waiting for complete performance values…", left + 12, top + 12, Brushes.LightGray, 12);
                return;
            }

            double minValue = Math.Min(0, allValues.Min());
            double maxValue = Math.Max(0, allValues.Max());
            if (Math.Abs(maxValue - minValue) < 0.000001)
            {
                minValue -= 1;
                maxValue += 1;
            }
            else
            {
                double pad = (maxValue - minValue) * 0.08;
                minValue -= pad;
                maxValue += pad;
            }

            // Horizontal grid at round dollar values (in the hundreds where the scale allows). The step is the
            // smallest round amount that keeps the labels at least 18 px apart.
            double plotHeight = bottom - top;
            double valueRange = maxValue - minValue;
            double yStep = YSteps[YSteps.Length - 1];
            foreach (double candidate in YSteps)
            {
                if (plotHeight * candidate / valueRange >= 18)
                {
                    yStep = candidate;
                    break;
                }
            }
            double gridValue = Math.Ceiling(minValue / yStep) * yStep;
            for (int gridCount = 0; gridValue <= maxValue && gridCount < 200; gridCount++, gridValue += yStep)
            {
                double labelValue = Math.Abs(gridValue) < 1e-9 ? 0 : gridValue;
                double y = ProjectY(labelValue, minValue, maxValue, top, bottom);
                AddLine(canvas, left, y, right, y, Brushes.DarkSlateGray, 0.8);
                AddText(canvas, FormatDollar(labelValue), 2, y - 8, Brushes.LightGray, 10);
            }
            // Explicit zero-P&L reference line, regardless of where zero falls on the scale.
            double zeroY = ProjectY(0, minValue, maxValue, top, bottom);
            AddLine(canvas, left, zeroY, right, zeroY, Brushes.SlateGray, 1.5);

            DateTime endTime = rangeEnd;
            DateTime startTime = endTime.Subtract(SelectedRange);
            double totalSeconds = Math.Max(1, (endTime - startTime).TotalSeconds);
            AddLine(canvas, left, top, left, bottom, Brushes.SlateGray, 1);
            AddLine(canvas, left, bottom, right, bottom, Brushes.SlateGray, 1);
            DrawTimeAxis(canvas, startTime, endTime, left, right, top, bottom);
            ChartGeometry chartGeometry = new ChartGeometry
            {
                Left = left, Right = right, Top = top, Bottom = bottom,
                MinValue = minValue, MaxValue = maxValue,
                StartTime = startTime, TotalSeconds = totalSeconds
            };
            geometries[canvas] = chartGeometry;

            List<TagInfo> tags = new List<TagInfo>();
            foreach (string seriesName in seriesNames)
            {
                List<KeyValuePair<DateTime, double>> points = seriesPoints[seriesName];
                DrawSegments(canvas, points, colors[seriesName], 2, false, startTime, totalSeconds,
                    left, right, top, bottom, minValue, maxValue);
                if (points.Count == 0) continue;

                double last = points[points.Count - 1].Value;
                string text = isPairChart
                    ? LongShort(seriesName, seriesSign[seriesName]) + " " + FormatDollar(Math.Abs(last))
                    : seriesName + " " + FormatDollar(last);
                tags.Add(new TagInfo { Y = ProjectY(last, minValue, maxValue, top, bottom), Text = text, Fill = colors[seriesName] });
            }

            if (extras != null)
            {
                foreach (ExtraLine extra in extras)
                {
                    DrawSegments(canvas, extra.Points, extra.Brush, extra.Thickness, extra.Dashed, startTime,
                        totalSeconds, left, right, top, bottom, minValue, maxValue);
                    if (extra.Points.Count == 0) continue;
                    double last = extra.Points[extra.Points.Count - 1].Value;
                    tags.Add(new TagInfo { Y = ProjectY(last, minValue, maxValue, top, bottom), Text = extra.Tag, Fill = extra.Brush });
                }
            }

            // User drawings go on top of the data lines.
            DrawUserDrawings(canvas, chartGeometry, userItems, tags);

            if (showTags)
                DrawTags(canvas, tags, right, top, bottom);
        }

        // Draws one series as polyline segments, starting a new segment across the daily break, the weekend, or
        // any long data gap so no line is drawn straight across a period with no data (or a Day-anchor reset).
        private void DrawSegments(Canvas canvas, IList<KeyValuePair<DateTime, double>> points, Brush brush,
            double thickness, bool dashed, DateTime startTime, double totalSeconds,
            double left, double right, double top, double bottom, double minValue, double maxValue)
        {
            Polyline line = null;
            DateTime previousStamp = DateTime.MinValue;
            foreach (KeyValuePair<DateTime, double> point in points)
            {
                if (line == null || (point.Key - previousStamp).TotalMinutes > LineBreakGapMinutes)
                {
                    if (line != null && line.Points.Count > 1)
                        canvas.Children.Add(line);
                    line = new Polyline
                    {
                        Stroke = brush,
                        StrokeThickness = thickness,
                        StrokeLineJoin = PenLineJoin.Round,
                        SnapsToDevicePixels = true
                    };
                    if (dashed)
                        line.StrokeDashArray = new DoubleCollection(new double[] { 4, 3 });
                }
                previousStamp = point.Key;

                double x = left + ((point.Key - startTime).TotalSeconds / totalSeconds) * (right - left);
                if (x < left) x = left;
                if (x > right) x = right;
                line.Points.Add(new Point(x, ProjectY(point.Value, minValue, maxValue, top, bottom)));
            }
            if (line != null && line.Points.Count > 1)
                canvas.Children.Add(line);
        }

        // Right-edge tags in the style of the thinkScript bubbles: a filled label in each line's color at the
        // line's newest value. Tags are spread out vertically so they never overlap, with a short connector.
        private void DrawTags(Canvas canvas, List<TagInfo> tags, double right, double top, double bottom)
        {
            if (tags.Count == 0)
                return;

            const double tagHeight = 15;
            List<TagInfo> ordered = tags.OrderBy(t => t.Y).ToList();
            double[] drawY = new double[ordered.Count];
            for (int i = 0; i < ordered.Count; i++)
            {
                double minimum = i == 0 ? top + tagHeight / 2 : drawY[i - 1] + tagHeight;
                drawY[i] = Math.Max(ordered[i].Y, minimum);
            }
            double limit = bottom - tagHeight / 2;
            for (int i = ordered.Count - 1; i >= 0; i--)
            {
                drawY[i] = Math.Min(drawY[i], limit);
                limit = drawY[i] - tagHeight;
            }

            for (int i = 0; i < ordered.Count; i++)
            {
                TagInfo tag = ordered[i];
                SolidColorBrush fill = tag.Fill as SolidColorBrush;
                System.Windows.Media.Color color = fill != null ? fill.Color : System.Windows.Media.Color.FromRgb(128, 128, 128);
                double luminance = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;

                // The line holds its level straight out to the tag column; if the tag had to move to avoid
                // overlapping another, a short vertical bracket links it back to the level.
                AddLine(canvas, right, tag.Y, right + 8, tag.Y, tag.Fill, 1);
                if (Math.Abs(drawY[i] - tag.Y) > 1)
                    AddLine(canvas, right + 8, tag.Y, right + 8, drawY[i], tag.Fill, 1);
                Border box = new Border
                {
                    Background = tag.Fill,
                    CornerRadius = new CornerRadius(2),
                    Padding = new Thickness(5, 0, 5, 0),
                    Height = tagHeight,
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = tag.Text,
                        Foreground = luminance > 140 ? Brushes.Black : Brushes.White,
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                canvas.Children.Add(box);
                Canvas.SetLeft(box, right + 8);
                Canvas.SetTop(box, drawY[i] - tagHeight / 2);
            }
        }

        private static readonly TimeSpan[] AxisSteps =
        {
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30),
            TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(3), TimeSpan.FromHours(4),
            TimeSpan.FromHours(6), TimeSpan.FromHours(12)
        };

        // Time axis in 24-hour Central time, in the style of the thinkorswim chart: clock-aligned HH:mm labels,
        // with the date (ddd MM-dd) shown only at midnight. The tick interval is the smallest round step
        // (5 min ... 12 h) whose labels still fit side by side without touching, so a longer History range
        // automatically gets fewer labels.
        private void DrawTimeAxis(Canvas canvas, DateTime startTime, DateTime endTime,
            double left, double right, double top, double bottom)
        {
            const double fontSize = 10;
            const double charWidth = fontSize * 0.62;        // approximate width of one character
            const double minX = 26;                          // keep clear of the "CT" tag at the far left
            double plotWidth = right - left;
            double totalSeconds = Math.Max(1, (endTime - startTime).TotalSeconds);
            double canvasWidth = canvas.ActualWidth;
            double timeWidth = 5 * charWidth;                // "HH:mm"
            double minSpacing = timeWidth + 16;

            TimeSpan step = AxisSteps[AxisSteps.Length - 1];
            foreach (TimeSpan candidate in AxisSteps)
            {
                if (plotWidth * candidate.TotalSeconds / totalSeconds >= minSpacing)
                {
                    step = candidate;
                    break;
                }
            }

            // Ticks sit on clock times (every step from midnight), so midnight is always a tick.
            List<DateTime> ticks = new List<DateTime>();
            double offsetSeconds = (startTime - startTime.Date).TotalSeconds;
            DateTime tick = startTime.Date.AddSeconds(Math.Ceiling(offsetSeconds / step.TotalSeconds) * step.TotalSeconds);
            while (tick <= endTime && ticks.Count < 500)
            {
                ticks.Add(tick);
                tick = tick.Add(step);
            }

            Brush faintGrid = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 30, 30));
            CultureInfo us = CultureInfo.GetCultureInfo("en-US");
            List<double[]> reserved = new List<double[]>();   // x ranges taken by date labels
            bool dateShown = false;

            AddAxisLabel(canvas, "CT", 4, bottom + 5, Brushes.Gray, fontSize, false);

            // Gridlines, tick marks, and the date label at each midnight.
            foreach (DateTime t in ticks)
            {
                double x = left + ((t - startTime).TotalSeconds / totalSeconds) * plotWidth;
                bool midnight = t.TimeOfDay == TimeSpan.Zero;
                if (midnight)
                    AddDashedLine(canvas, x, top, x, bottom, Brushes.DimGray);
                else
                    AddLine(canvas, x, top, x, bottom, faintGrid, 0.5);
                AddLine(canvas, x, bottom, x, bottom + 4, Brushes.SlateGray, 1);

                if (!midnight) continue;
                string text = t.ToString("ddd MM-dd", us);
                double w = text.Length * charWidth;
                double textLeft = Math.Max(minX, Math.Min(x - w / 2, canvasWidth - w));
                AddAxisLabel(canvas, text, textLeft, bottom + 5, Brushes.White, fontSize, true);
                reserved.Add(new[] { textLeft - 6, textLeft + w + 6 });
                dateShown = true;
            }

            // A range with no midnight in it still gets its date, once, at the left edge.
            if (!dateShown)
            {
                string text = startTime.ToString("ddd MM-dd", us);
                double w = text.Length * charWidth;
                AddAxisLabel(canvas, text, minX, bottom + 5, Brushes.White, fontSize, true);
                reserved.Add(new[] { minX - 6, minX + w + 6 });
            }

            // Time labels, skipping any that would collide with a date label or leave the chart.
            foreach (DateTime t in ticks)
            {
                if (t.TimeOfDay == TimeSpan.Zero) continue;
                double x = left + ((t - startTime).TotalSeconds / totalSeconds) * plotWidth;
                double textLeft = x - timeWidth / 2;
                if (textLeft < minX || textLeft + timeWidth > canvasWidth) continue;
                bool blocked = false;
                foreach (double[] range in reserved)
                {
                    if (textLeft < range[1] && textLeft + timeWidth > range[0]) { blocked = true; break; }
                }
                if (blocked) continue;
                AddAxisLabel(canvas, t.ToString("HH:mm", CultureInfo.InvariantCulture), textLeft, bottom + 5,
                    Brushes.LightGray, fontSize, false);
            }
        }

        private static void AddAxisLabel(Canvas canvas, string text, double x, double y, Brush brush,
            double fontSize, bool bold)
        {
            TextBlock block = new TextBlock
            {
                Text = text,
                Foreground = brush,
                FontSize = fontSize,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                IsHitTestVisible = false
            };
            canvas.Children.Add(block);
            Canvas.SetLeft(block, x);
            Canvas.SetTop(block, y);
        }

        private static void AddDashedLine(Canvas canvas, double x1, double y1, double x2, double y2, Brush brush)
        {
            canvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = brush, StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection(new double[] { 2, 4 }),
                SnapsToDevicePixels = true
            });
        }

        private static string FormatDollar(double value)
        {
            return value.ToString("$#,##0;-$#,##0", CultureInfo.GetCultureInfo("en-US"));
        }

        private static void AddLine(Canvas canvas, double x1, double y1, double x2, double y2, Brush brush, double thickness)
        {
            canvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = brush, StrokeThickness = thickness,
                SnapsToDevicePixels = true
            });
        }

        private static void AddText(Canvas canvas, string text, double x, double y, Brush brush, double fontSize)
        {
            TextBlock block = new TextBlock
            {
                Text = text,
                Foreground = brush,
                FontSize = fontSize,
                IsHitTestVisible = false
            };
            canvas.Children.Add(block);
            Canvas.SetLeft(block, x);
            Canvas.SetTop(block, y);
        }
    }
}