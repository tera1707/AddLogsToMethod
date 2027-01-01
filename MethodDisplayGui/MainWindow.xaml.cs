using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MethodDisplayGui
{
    public partial class MainWindow : Window
    {
        private const double GridSpacing = 20;
        private const double GridPointSize = 3;
        private readonly RectangleStore _rectangleStore = new();
        private readonly List<RegisteredRectangle> _registeredRectangles = new();
        private Rectangle? _dragPreview;
        private Point _dragStart;
        private bool _isDragging;
        private readonly Queue<string> _glowQueue = new();
        private DispatcherTimer? _glowDispatchTimer;
        private bool _isDispatchingGlow;
        private Process? _logWatcherProcess;

        public MainWindow()
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
            Closed += MainWindow_Closed;
            SourceInitialized += MainWindow_SourceInitialized;
        }

        private void MainWindow_SourceInitialized(object? sender, EventArgs e)
        {
            var windowHandle = new WindowInteropHelper(this).Handle;
            var source = HwndSource.FromHwnd(windowHandle);
            source?.AddHook(WndProc);
        }

        private IntPtr WndProc(
            IntPtr hwnd,
            int message,
            IntPtr wParam,
            IntPtr lParam,
            ref bool handled)
        {
            const int WmCopyData = 0x004A;

            if (message != WmCopyData)
            {
                return IntPtr.Zero;
            }

            try
            {
                var copyData = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
                if (copyData.lpData == IntPtr.Zero || copyData.cbData == 0)
                {
                    handled = true;
                    return IntPtr.Zero;
                }

                var rectangleName = Marshal.PtrToStringUni(
                    copyData.lpData,
                    checked((int)copyData.cbData / sizeof(char)));

                rectangleName = rectangleName?.TrimEnd('\0');
                if (!string.IsNullOrEmpty(rectangleName))
                {
                    Dispatcher.Invoke(() => GlowRectangle(rectangleName));
                }

                handled = true;
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(() =>
                    MessageBox.Show(
                        this,
                        $"WM_COPYDATAの受信に失敗しました。\n{ex.Message}",
                        "ウィンドウメッセージエラー",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error));
                handled = true;
            }

            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COPYDATASTRUCT
        {
            public nuint dwData;
            public uint cbData;
            public nint lpData;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            DrawGridPoints();
            StartLogWatcher();

            try
            {
                var document = _rectangleStore.LoadDocument();
                if (document.WindowWidth > 0)
                {
                    Width = document.WindowWidth;
                }
                if (document.WindowHeight > 0)
                {
                    Height = document.WindowHeight;
                }

                foreach (var rectangleData in document.Rectangles)
                {
                    AddRegisteredRectangle(rectangleData);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    $"四角形のデータを読み込めませんでした。\n{ex.Message}",
                    "読み込みエラー",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            _glowDispatchTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _glowDispatchTimer.Tick += GlowDispatchTimer_Tick;
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            if (_glowDispatchTimer != null)
            {
                _glowDispatchTimer.Stop();
                _glowDispatchTimer.Tick -= GlowDispatchTimer_Tick;
                _isDispatchingGlow = false;
            }

            try
            {
                var rectangles = _registeredRectangles
                    .Select(item => item.Data)
                    .ToList();
                _rectangleStore.Save(
                    rectangles,
                    Width,
                    Height);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"ウィンドウサイズを保存できませんでした。\n{ex.Message}",
                    "保存エラー",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            if (_logWatcherProcess != null)
            {
                try
                {
                    if (!_logWatcherProcess.HasExited)
                    {
                        _logWatcherProcess.CloseMainWindow();
                        if (!_logWatcherProcess.WaitForExit(1000))
                        {
                            _logWatcherProcess.Kill();
                            _logWatcherProcess.WaitForExit();
                        }
                    }
                }
                catch (InvalidOperationException)
                {
                }
                finally
                {
                    _logWatcherProcess.Dispose();
                    _logWatcherProcess = null;
                }
            }
        }

        private void StartLogWatcher()
        {
            var desktop = Environment.GetFolderPath(
                Environment.SpecialFolder.DesktopDirectory);
            var logDirectory = System.IO.Path.Combine(desktop, "Log");
            Directory.CreateDirectory(logDirectory);

            var logFile = System.IO.Path.Combine(logDirectory, "MethodExecuteLog.log");
            if (!File.Exists(logFile))
            {
                File.WriteAllText(logFile, string.Empty);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WorkingDirectory = logDirectory,
                UseShellExecute = true
            };
            startInfo.ArgumentList.Add("-NoExit");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add("Get-Content -LiteralPath .\\MethodExecuteLog.log -Wait");

            _logWatcherProcess = Process.Start(startInfo);
        }

        private void DrawingCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed)
            {
                return;
            }

            _dragStart = SnapToGrid(ClampToCanvas(e.GetPosition(DrawingCanvas)));
            _isDragging = true;

            _dragPreview = new Rectangle
            {
                Stroke = Brushes.Black,
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 2 },
                Fill = new SolidColorBrush(Color.FromArgb(38, 255, 255, 0))
            };

            Canvas.SetLeft(_dragPreview, _dragStart.X);
            Canvas.SetTop(_dragPreview, _dragStart.Y);
            _dragPreview.Width = 0;
            _dragPreview.Height = 0;
            DrawingCanvas.Children.Add(_dragPreview);
            DrawingCanvas.CaptureMouse();
        }

        private void DrawingCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDragging || _dragPreview == null)
            {
                return;
            }

            var currentPoint = SnapToGrid(
                ClampToCanvas(e.GetPosition(DrawingCanvas)));
            UpdateDragPreview(currentPoint);
        }

        private void DrawingCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDragging)
            {
                return;
            }

            _isDragging = false;
            DrawingCanvas.ReleaseMouseCapture();

            if (_dragPreview == null)
            {
                return;
            }

            var endPoint = SnapToGrid(ClampToCanvas(e.GetPosition(DrawingCanvas)));
            UpdateDragPreview(endPoint);

            var previewLeft = Canvas.GetLeft(_dragPreview);
            var previewTop = Canvas.GetTop(_dragPreview);
            if (_dragPreview.Width < 2 || _dragPreview.Height < 2)
            {
                DrawingCanvas.Children.Remove(_dragPreview);
                _dragPreview = null;
                return;
            }

            var dialog = new RectangleNameDialog
            {
                Owner = this
            };

            if (dialog.ShowDialog() != true)
            {
                DrawingCanvas.Children.Remove(_dragPreview);
                _dragPreview = null;
                return;
            }

            var name = dialog.RectangleName.Trim();
            if (string.IsNullOrEmpty(name))
            {
                DrawingCanvas.Children.Remove(_dragPreview);
                _dragPreview = null;
                return;
            }

            var rectangleData = new RectangleData
            {
                X = previewLeft,
                Y = previewTop,
                Width = _dragPreview.Width,
                Height = _dragPreview.Height,
                Name = name
            };

            try
            {
                _rectangleStore.Save(
                    _rectangleStore.Load().Append(rectangleData),
                    Width,
                    Height);
                DrawingCanvas.Children.Remove(_dragPreview);
                _dragPreview = null;
                AddRegisteredRectangle(rectangleData);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    $"四角形を保存できませんでした。\n{ex.Message}",
                    "保存エラー",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                DrawingCanvas.Children.Remove(_dragPreview);
                _dragPreview = null;
            }
        }

        private Point ClampToCanvas(Point point)
        {
            var x = Math.Max(0, Math.Min(DrawingCanvas.ActualWidth, point.X));
            var y = Math.Max(0, Math.Min(DrawingCanvas.ActualHeight, point.Y));
            return new Point(x, y);
        }

        private Point SnapToGrid(Point point)
        {
            var x = Math.Round(point.X / GridSpacing, MidpointRounding.AwayFromZero)
                    * GridSpacing;
            var y = Math.Round(point.Y / GridSpacing, MidpointRounding.AwayFromZero)
                    * GridSpacing;
            return new Point(
                Math.Max(0, Math.Min(DrawingCanvas.ActualWidth, x)),
                Math.Max(0, Math.Min(DrawingCanvas.ActualHeight, y)));
        }

        private void DrawingCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            DrawGridPoints();
        }

        private void DrawGridPoints()
        {
            var gridPoints = DrawingCanvas.Children
                .OfType<Ellipse>()
                .Where(point => Equals(point.Tag, "GridPoint"))
                .ToList();

            foreach (var gridPoint in gridPoints)
            {
                DrawingCanvas.Children.Remove(gridPoint);
            }

            if (DrawingCanvas.ActualWidth <= 0 || DrawingCanvas.ActualHeight <= 0)
            {
                return;
            }

            for (var x = 0d; x <= DrawingCanvas.ActualWidth; x += GridSpacing)
            {
                for (var y = 0d; y <= DrawingCanvas.ActualHeight; y += GridSpacing)
                {
                    var gridPoint = new Ellipse
                    {
                        Width = GridPointSize,
                        Height = GridPointSize,
                        Fill = Brushes.Gray,
                        IsHitTestVisible = false,
                        Tag = "GridPoint"
                    };

                    Canvas.SetLeft(
                        gridPoint,
                        x - GridPointSize / 2);
                    Canvas.SetTop(
                        gridPoint,
                        y - GridPointSize / 2);
                    DrawingCanvas.Children.Insert(0, gridPoint);
                }
            }
        }

        private void UpdateDragPreview(Point currentPoint)
        {
            if (_dragPreview == null)
            {
                return;
            }

            var left = Math.Min(_dragStart.X, currentPoint.X);
            var top = Math.Min(_dragStart.Y, currentPoint.Y);
            var width = Math.Abs(currentPoint.X - _dragStart.X);
            var height = Math.Abs(currentPoint.Y - _dragStart.Y);

            Canvas.SetLeft(_dragPreview, left);
            Canvas.SetTop(_dragPreview, top);
            _dragPreview.Width = width;
            _dragPreview.Height = height;
        }

        private void AddRegisteredRectangle(RectangleData rectangleData)
        {
            var fill = new SolidColorBrush(Colors.Yellow);
            fill.Opacity = 0;

            var rectangle = new Rectangle
            {
                Width = rectangleData.Width,
                Height = rectangleData.Height,
                Stroke = Brushes.Black,
                StrokeThickness = 1,
                Fill = fill
            };
            rectangle.MouseRightButtonUp += RegisteredRectangle_MouseRightButtonUp;

            Canvas.SetLeft(rectangle, rectangleData.X);
            Canvas.SetTop(rectangle, rectangleData.Y);
            DrawingCanvas.Children.Add(rectangle);

            var nameLabel = new TextBlock
            {
                Text = rectangleData.Name,
                Foreground = Brushes.Black,
                FontSize = 12,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(nameLabel, rectangleData.X + 4);
            Canvas.SetTop(nameLabel, rectangleData.Y + 2);
            DrawingCanvas.Children.Add(nameLabel);

            _registeredRectangles.Add(
                new RegisteredRectangle(rectangleData.Name, rectangle, fill, nameLabel, rectangleData));
        }

        private void RegisteredRectangle_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Rectangle clickedRectangle)
            {
                return;
            }

            var registeredRectangle = _registeredRectangles
                .FirstOrDefault(item => item.Rectangle == clickedRectangle);
            if (registeredRectangle == null)
            {
                return;
            }

            e.Handled = true;

            DrawingCanvas.Children.Remove(registeredRectangle.Rectangle);
            DrawingCanvas.Children.Remove(registeredRectangle.NameLabel);
            _registeredRectangles.Remove(registeredRectangle);

            try
            {
                var remainingRectangles = _rectangleStore.Load()
                    .Where(item =>
                        item.X != registeredRectangle.Data.X ||
                        item.Y != registeredRectangle.Data.Y ||
                        item.Width != registeredRectangle.Data.Width ||
                        item.Height != registeredRectangle.Data.Height ||
                        item.Name != registeredRectangle.Data.Name);

                _rectangleStore.Save(
                    remainingRectangles,
                    Width,
                    Height);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    $"四角形の登録を削除できませんでした。\n{ex.Message}",
                    "削除エラー",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        public void GlowRectangle(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            var hasMatchingRectangle = _registeredRectangles.Any(item =>
                !string.IsNullOrEmpty(item.Name) &&
                name.Contains(item.Name, StringComparison.OrdinalIgnoreCase));
            if (!hasMatchingRectangle)
            {
                return;
            }

            _glowQueue.Enqueue(name);
            if (_glowDispatchTimer == null)
            {
                return;
            }

            if (!_isDispatchingGlow)
            {
                _isDispatchingGlow = true;
                DispatchNextGlow();
                _glowDispatchTimer.Start();
            }
        }

        private void GlowDispatchTimer_Tick(object? sender, EventArgs e)
        {
            DispatchNextGlow();
            if (_glowQueue.Count == 0)
            {
                _glowDispatchTimer?.Stop();
                _isDispatchingGlow = false;
            }
        }

        private void DispatchNextGlow()
        {
            if (_glowQueue.Count == 0)
            {
                return;
            }

            var name = _glowQueue.Dequeue();
            var matches = _registeredRectangles
                .Where(item =>
                    !string.IsNullOrEmpty(item.Name) &&
                    name.Contains(item.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var item in matches)
            {
                var fill = item.Fill;
                fill.BeginAnimation(Brush.OpacityProperty, null);
                fill.Opacity = 0;

                var animation = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromSeconds(1)
                };

                animation.KeyFrames.Add(
                    new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                animation.KeyFrames.Add(
                    new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.25))));
                animation.KeyFrames.Add(
                    new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.5))));

                fill.BeginAnimation(
                    Brush.OpacityProperty,
                    animation,
                    HandoffBehavior.SnapshotAndReplace);
            }
        }

        private sealed record RegisteredRectangle(
            string Name,
            Rectangle Rectangle,
            SolidColorBrush Fill,
            TextBlock NameLabel,
            RectangleData Data);
    }

    public sealed class RectangleData
    {
        public double X { get; init; }
        public double Y { get; init; }
        public double Width { get; init; }
        public double Height { get; init; }
        public string Name { get; init; } = "";
    }

    public sealed class RectangleDocumentData
    {
        public double WindowWidth { get; set; }
        public double WindowHeight { get; set; }
        public List<RectangleData> Rectangles { get; set; } = new();
    }

    public sealed class RectangleStore
    {
        private readonly string _filePath = System.IO.Path.Combine(
            AppContext.BaseDirectory,
            "MethodDisplayGui.json");

        public IReadOnlyList<RectangleData> Load()
        {
            return LoadDocument().Rectangles;
        }

        public RectangleDocumentData LoadDocument()
        {
            if (!File.Exists(_filePath))
            {
                return new RectangleDocumentData();
            }

            var json = File.ReadAllText(_filePath);
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };

            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                var rectangles = JsonSerializer.Deserialize<List<RectangleData>>(json, options)
                                 ?? new List<RectangleData>();
                return new RectangleDocumentData
                {
                    Rectangles = rectangles
                };
            }

            return JsonSerializer.Deserialize<RectangleDocumentData>(json, options)
                   ?? new RectangleDocumentData();
        }

        public void Save(IEnumerable<RectangleData> rectangles)
        {
            var existing = LoadDocument();
            Save(
                rectangles,
                existing.WindowWidth,
                existing.WindowHeight);
        }

        public void Save(
            IEnumerable<RectangleData> rectangles,
            double windowWidth,
            double windowHeight)
        {
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };

            var document = new RectangleDocumentData
            {
                WindowWidth = windowWidth,
                WindowHeight = windowHeight,
                Rectangles = rectangles.ToList()
            };

            var json = JsonSerializer.Serialize(document, options);
            var temporaryPath = _filePath + ".tmp";
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, _filePath, true);
        }
    }
}