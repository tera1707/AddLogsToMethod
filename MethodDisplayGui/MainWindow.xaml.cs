using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MethodDisplayGui
{
    public partial class MainWindow : Window
    {
        private readonly RectangleStore _rectangleStore = new();
        private readonly List<RegisteredRectangle> _registeredRectangles = new();
        private Rectangle? _dragPreview;
        private Point _dragStart;
        private bool _isDragging;
        private readonly string[] _glowNames = ["AAA", "BBB", "CCC"];
        private int _glowIndex;
        private DispatcherTimer? _glowTimer;

        public MainWindow()
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
            Closed += MainWindow_Closed;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                foreach (var rectangleData in _rectangleStore.Load())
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

            _glowTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _glowTimer.Tick += GlowTimer_Tick;
            _glowTimer.Start();

            GlowRectangle(_glowNames[_glowIndex]);
        }

        private void GlowTimer_Tick(object? sender, EventArgs e)
        {
            _glowIndex = (_glowIndex + 1) % _glowNames.Length;
            GlowRectangle(_glowNames[_glowIndex]);
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            if (_glowTimer != null)
            {
                _glowTimer.Stop();
                _glowTimer.Tick -= GlowTimer_Tick;
            }
        }

        private void DrawingCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed)
            {
                return;
            }

            _dragStart = ClampToCanvas(e.GetPosition(DrawingCanvas));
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

            UpdateDragPreview(ClampToCanvas(e.GetPosition(DrawingCanvas)));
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

            var endPoint = ClampToCanvas(e.GetPosition(DrawingCanvas));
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
                    _rectangleStore.Load().Append(rectangleData));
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

                _rectangleStore.Save(remainingRectangles);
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
            var matches = _registeredRectangles
                .Where(item => string.Equals(item.Name, name, StringComparison.Ordinal))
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

    public sealed class RectangleStore
    {
        private readonly string _filePath = System.IO.Path.Combine(
            AppContext.BaseDirectory,
            "MethodDisplayGui.json");

        public IReadOnlyList<RectangleData> Load()
        {
            if (!File.Exists(_filePath))
            {
                return Array.Empty<RectangleData>();
            }

            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<List<RectangleData>>(json,
                       new JsonSerializerOptions
                       {
                           PropertyNameCaseInsensitive = true
                       })
                   ?? new List<RectangleData>();
        }

        public void Save(IEnumerable<RectangleData> rectangles)
        {
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };

            var json = JsonSerializer.Serialize(rectangles.ToList(), options);
            var temporaryPath = _filePath + ".tmp";
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, _filePath, true);
        }
    }
}