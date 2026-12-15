using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.RandomPicker.Models;
using ClassIsland.RandomPicker.Services;

namespace ClassIsland.RandomPicker.Views;

/// <summary>
/// 局部拍照抽人窗口：实时显示摄像头全画面，用户按住左键拖出选框，松开即按框内的人抽选。
/// </summary>
/// <remarks>
/// <b>一次性</b>是刻意的设计：选框只服务这一次抽选，抽完窗口就关；想换个框，右键悬浮钮重开一次。
/// 这样不用把框写进设置、也不用处理「框该不该留着」的状态，所见即所得。
/// <para/>
/// 拖框期间暂停抓帧，松手时用的就是拖框前那一帧——框在屏幕上，抽的就是同一帧里框住的人，
/// 不会出现「框的是这一帧、抽的是下一帧」的错位。
/// </remarks>
public sealed class PhotoRegionWindow : Window
{
    private const double MaxDisplayWidth = 900;
    private const double MaxDisplayHeight = 560;
    private const int MinFrameSide = 32;

    private readonly PickerSettings _settings;
    private readonly string _pluginDirectory;
    private readonly string _configFolder;
    private readonly DispatcherTimer _previewTimer;
    private readonly Image _image;
    private readonly Border _frameBox;
    private readonly Border _selection;
    private readonly TextBlock _status;

    private CameraPicker.PreviewFrame? _frame;
    private double _displayWidth = 640;
    private double _displayHeight = 400;
    private Point _dragStart;
    private Point _dragEnd;
    private bool _dragging;
    private bool _picking;
    private bool _grabbing;
    private bool _closing;
    private int _failures;

    /// <summary>抽选完成（成功或失败）时通知宿主去弹人像 / 发提醒 / 写记录。</summary>
    public event EventHandler<ShotResult>? PickFinished;

    public PhotoRegionWindow(PickerSettings settings, string pluginDirectory, string configFolder)
    {
        _settings = settings;
        _pluginDirectory = pluginDirectory;
        _configFolder = configFolder;

        Title = "局部拍照抽人（框选）";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        Topmost = true;
        ShowActivated = true;
        Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x26));

        _image = new Image { Stretch = Stretch.Fill };
        _selection = new Border
        {
            BorderBrush = new SolidColorBrush(Colors.Red),
            BorderThickness = new Thickness(2),
            Background = new SolidColorBrush(Colors.Red, 0.18),
            IsVisible = false,
            IsHitTestVisible = false
        };

        var overlay = new Canvas { Background = Brushes.Transparent };
        overlay.Children.Add(_selection);

        _frameBox = new Border
        {
            Width = _displayWidth,
            Height = _displayHeight,
            Background = Brushes.Black,
            BorderBrush = new SolidColorBrush(Colors.White, 0.16),
            BorderThickness = new Thickness(1),
            Child = new Grid { Children = { _image, overlay } }
        };

        _frameBox.PointerPressed += OnPointerPressed;
        _frameBox.PointerMoved += OnPointerMoved;
        _frameBox.PointerReleased += OnPointerReleased;

        var title = new TextBlock
        {
            Text = "局部拍照抽人 · 框选",
            FontWeight = FontWeight.SemiBold,
            FontSize = 15,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        };
        _status = new TextBlock
        {
            Text = "正在打开摄像头…",
            Foreground = new SolidColorBrush(Colors.White, 0.75),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0)
        };

        var hint = new TextBlock
        {
            Text = "在画面上按住左键拖出选框，松开即抽选框内的人；Esc 取消。要改选框请重新右键选择「局部拍照抽人」。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Colors.White, 0.6),
            FontSize = 12,
            MaxWidth = 780,
            VerticalAlignment = VerticalAlignment.Center
        };
        var cancel = new Button { Content = "取消", VerticalAlignment = VerticalAlignment.Center };
        cancel.Click += (_, _) => Close();

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 10),
            Children = { title, _status }
        };
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { hint, cancel }
        };

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.Children.Add(header);
        root.Children.Add(_frameBox);
        root.Children.Add(footer);
        Grid.SetRow(_frameBox, 1);
        Grid.SetRow(footer, 2);

        Content = root;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };

        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _previewTimer.Tick += OnPreviewTick;
        Opened += (_, _) => _previewTimer.Start();
    }

    #region 实时预览

    private void OnPreviewTick(object? sender, EventArgs e)
    {
        if (_closing || _grabbing || _picking || _dragging)
        {
            return;
        }

        _grabbing = true;
        _ = GrabAsync();
    }

    private async Task GrabAsync()
    {
        try
        {
            var frame = await CameraPicker.GrabPreviewFrameAsync(_settings);
            if (_closing)
            {
                return;
            }

            if (frame is null)
            {
                if (++_failures >= 25)
                {
                    _status.Text = "无法打开摄像头，请检查设备与权限";
                    _previewTimer.Stop();
                }

                return;
            }

            _failures = 0;
            var first = _frame is null;
            _frame = frame;
            _image.Source = frame.Display;

            if (!first)
            {
                return;
            }

            var scale = Math.Min(MaxDisplayWidth / frame.Width, MaxDisplayHeight / frame.Height);
            _displayWidth = Math.Max(1, frame.Width * scale);
            _displayHeight = Math.Max(1, frame.Height * scale);
            _frameBox.Width = _displayWidth;
            _frameBox.Height = _displayHeight;
            _status.Text = "按住左键拖出选框，松开即抽取";
        }
        catch (Exception ex)
        {
            _status.Text = $"预览失败：{ex.Message}";
        }
        finally
        {
            _grabbing = false;
        }
    }

    #endregion

    #region 拖框

    private Point Clamp(Point p) => new(Math.Clamp(p.X, 0, _displayWidth), Math.Clamp(p.Y, 0, _displayHeight));

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_picking || _closing || _frame is null ||
            !e.GetCurrentPoint(_frameBox).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var p = Clamp(e.GetPosition(_frameBox));
        _dragging = true;
        _dragStart = p;
        _dragEnd = p;
        e.Pointer.Capture(_frameBox);
        UpdateSelection();
        e.Handled = true;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragEnd = Clamp(e.GetPosition(_frameBox));
        UpdateSelection();
        e.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragEnd = Clamp(e.GetPosition(_frameBox));
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;

        if (_picking || _closing || _frame is null)
        {
            return;
        }

        if (Math.Abs(_dragEnd.X - _dragStart.X) < 10 || Math.Abs(_dragEnd.Y - _dragStart.Y) < 10)
        {
            _status.Text = "选框太小，请重新拖动";
            _selection.IsVisible = false;
            return;
        }

        _picking = true;
        _previewTimer.Stop();
        _status.Text = "正在按选框抽人…";
        var box = ToFrameBox();
        _ = PickAsync(box);
    }

    private void UpdateSelection()
    {
        var x = Math.Min(_dragStart.X, _dragEnd.X);
        var y = Math.Min(_dragStart.Y, _dragEnd.Y);
        Canvas.SetLeft(_selection, x);
        Canvas.SetTop(_selection, y);
        _selection.Width = Math.Abs(_dragEnd.X - _dragStart.X);
        _selection.Height = Math.Abs(_dragEnd.Y - _dragStart.Y);
        _selection.IsVisible = true;
    }

    /// <summary>把显示坐标里的选框换算成整帧像素框，最小边长与固定选区一致。</summary>
    private FaceBox ToFrameBox()
    {
        var frame = _frame!;
        var left = Math.Min(_dragStart.X, _dragEnd.X) / _displayWidth;
        var top = Math.Min(_dragStart.Y, _dragEnd.Y) / _displayHeight;
        var right = Math.Max(_dragStart.X, _dragEnd.X) / _displayWidth;
        var bottom = Math.Max(_dragStart.Y, _dragEnd.Y) / _displayHeight;

        var x = (int)Math.Clamp(Math.Round(left * frame.Width), 0, frame.Width - 1);
        var y = (int)Math.Clamp(Math.Round(top * frame.Height), 0, frame.Height - 1);
        var w = Math.Min(Math.Max(MinFrameSide, (int)Math.Round(right * frame.Width) - x),
            frame.Width - x);
        var h = Math.Min(Math.Max(MinFrameSide, (int)Math.Round(bottom * frame.Height) - y),
            frame.Height - y);
        return new FaceBox(x, y, w, h, 1);
    }

    private async Task PickAsync(FaceBox box)
    {
        ShotResult result;
        try
        {
            var count = Math.Clamp(_settings.PhotoPickCount, 1, 12);
            result = await CameraPicker.PickFromRegionAsync(_frame!, box, _settings,
                _pluginDirectory, _configFolder, count);
        }
        catch (Exception ex)
        {
            result = new ShotResult { Success = false, Message = ex.Message };
        }

        if (_closing)
        {
            return;
        }

        PickFinished?.Invoke(this, result);
        Close();
    }

    #endregion

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        _previewTimer.Stop();
        // 预览期间刻意没安排摄像头自动关闭，这里补上，避免指示灯一直亮着。
        CameraPicker.ReleasePreview(_settings);
        base.OnClosed(e);
    }
}
