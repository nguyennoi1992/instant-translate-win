using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Wpf.Ui.Controls;

namespace InstantTranslateWin.App;

public partial class HotkeyProgressPopup : FluentWindow
{
    public event EventHandler? RestartAppRequested;

    private static readonly TimeSpan HoverCloseDelay = TimeSpan.FromSeconds(3);
    private const uint MonitorDefaultToNearest = 0x00000002;

    private CancellationTokenSource? _closeCts;
    private bool _isPointerHovering;
    private bool _autoCloseRequested;

    private readonly SolidColorBrush _successBadgeBrush = new(Color.FromRgb(54, 158, 94));
    private readonly SolidColorBrush _errorBadgeBrush = new(Color.FromRgb(216, 76, 76));
    private readonly SolidColorBrush _infoBadgeBrush = new(Color.FromRgb(70, 125, 204));
    private readonly SolidColorBrush _processingBadgeBrush = new(Color.FromRgb(210, 138, 38));
    private readonly SolidColorBrush _clipboardBadgeBrush = new(Color.FromRgb(45, 152, 146));
    private readonly SolidColorBrush _historyBadgeBrush = new(Color.FromRgb(113, 91, 186));

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref NativeMonitorInfo lpmi);

    public HotkeyProgressPopup()
    {
        InitializeComponent();
    }

    public void ShowNearCursor()
    {
        if (!IsVisible)
        {
            Show();
            UpdateLayout();
        }

        try
        {
            PositionNearCursor();
        }
        catch
        {
            // Fallback to default location if measuring/positioning fails.
            var workArea = SystemParameters.WorkArea;
            var width = ActualWidth > 0 ? ActualWidth : Width;
            var height = ActualHeight > 0 ? ActualHeight : Height;
            if (double.IsNaN(width) || width <= 0)
            {
                width = 320;
            }

            if (double.IsNaN(height) || height <= 0)
            {
                height = 110;
            }

            Left = workArea.Right - width - 16;
            Top = workArea.Bottom - height - 16;
        }
    }

    public void BeginProgress(string title, string subtitle)
    {
        CancelScheduledClose();
        _autoCloseRequested = false;

        TitleTextBlock.Text = title;
        SetCurrentStep("Khởi tạo...", SymbolRegular.Rocket24);
        SetSourcePreview(subtitle);

        LoadingPage.Visibility = Visibility.Visible;
        ResultPage.Visibility = Visibility.Hidden;
        RestartAppButton.Visibility = Visibility.Collapsed;
        WorkingProgressRing.IsIndeterminate = true;
        WorkingProgressRing.Visibility = Visibility.Visible;
    }

    public void AddStep(string step)
    {
        var normalizedStep = NormalizeSingleLine(step, 80);
        var icon = ResolveStepIcon(normalizedStep);
        SetCurrentStep(normalizedStep, icon);
    }

    public void SetProgressState(string subtitle, double? progressPercent = null)
    {
        _ = progressPercent;
        var normalizedStep = NormalizeSingleLine(subtitle, 80);
        SetCurrentStep(normalizedStep, ResolveStepIcon(normalizedStep));
    }

    public void SetSourcePreview(string sourceText)
    {
        SourcePreviewTextBlock.Text = $"Nguồn: {NormalizeSingleLine(sourceText, 92)}";
    }

    public void SetSuccessState(string subtitle, string resultText)
    {
        LoadingPage.Visibility = Visibility.Hidden;
        ResultPage.Visibility = Visibility.Visible;
        RestartAppButton.Visibility = Visibility.Collapsed;

        ResultStateIcon.Symbol = SymbolRegular.Checkmark24;
        ResultIconBadge.Background = _successBadgeBrush;
        ResultStateIcon.Foreground = new SolidColorBrush(Colors.White);

        ResultTitleTextBlock.Text = "Dịch thành công";
        ResultMessageTextBlock.Text = resultText?.Trim() ?? string.Empty;
        ResultMessageTextBlock.FontSize = ResolveResultFontSize(resultText);
        ApplyResultLayout(resultText);
        TitleTextBlock.Text = NormalizeSingleLine(subtitle, 72);
        UpdateLayout();
        PositionNearCursor();
    }

    public void SetErrorState(string subtitle, bool showRestartAction = false)
    {
        LoadingPage.Visibility = Visibility.Hidden;
        ResultPage.Visibility = Visibility.Visible;
        RestartAppButton.Visibility = showRestartAction ? Visibility.Visible : Visibility.Collapsed;

        ResultStateIcon.Symbol = SymbolRegular.ErrorCircle24;
        ResultIconBadge.Background = _errorBadgeBrush;
        ResultStateIcon.Foreground = new SolidColorBrush(Colors.White);

        ResultTitleTextBlock.Text = "Dịch thất bại";
        ResultMessageTextBlock.Text = subtitle?.Trim() ?? string.Empty;
        ResultMessageTextBlock.FontSize = 14;
        ApplyResultLayout(subtitle);
        TitleTextBlock.Text = "Có lỗi xảy ra";
        UpdateLayout();
        PositionNearCursor();
    }

    public void ScheduleClose(TimeSpan delay)
    {
        _autoCloseRequested = true;
        if (_isPointerHovering)
        {
            CancelScheduledClose();
            return;
        }

        StartCloseCountdown(delay);
    }

    private void ShellBorder_OnMouseEnter(object sender, MouseEventArgs e)
    {
        _isPointerHovering = true;
        if (_autoCloseRequested)
        {
            CancelScheduledClose();
        }
    }

    private void ShellBorder_OnMouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerHovering = false;
        if (_autoCloseRequested)
        {
            StartCloseCountdown(HoverCloseDelay);
        }
    }

    private void ShellBorder_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || IsInteractiveElement(e.OriginalSource as DependencyObject))
        {
            return;
        }

        try
        {
            DragMove();
            e.Handled = true;
        }
        catch
        {
            // Ignore drag failures for lightweight popup.
        }
    }

    private void StartCloseCountdown(TimeSpan delay)
    {
        CancelScheduledClose();
        _closeCts = new CancellationTokenSource();
        var token = _closeCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isPointerHovering)
                    {
                        return;
                    }

                    CloseSafely();
                });
            }
            catch (OperationCanceledException)
            {
                // Ignore cancel.
            }
        }, token);
    }

    private void PositionNearCursor()
    {
        if (!IsLoaded)
        {
            return;
        }

        var width = ActualWidth;
        if (width <= 0 || double.IsNaN(width))
        {
            width = Width;
        }

        var height = ActualHeight;
        if (height <= 0 || double.IsNaN(height))
        {
            height = Height;
        }

        if (double.IsNaN(width) || double.IsNaN(height) || width <= 0 || height <= 0)
        {
            UpdateLayout();
            width = ActualWidth;
            height = ActualHeight;
        }

        if (double.IsNaN(width) || double.IsNaN(height) || width <= 0 || height <= 0)
        {
            return;
        }

        var workArea = ResolveCurrentMonitorWorkArea(out var cursorPosition);
        const double edgeMargin = 16;
        const double cursorOffsetX = 18;
        const double cursorOffsetY = 20;

        var targetLeft = cursorPosition.X + cursorOffsetX;
        var targetTop = cursorPosition.Y + cursorOffsetY;

        if (targetLeft + width + edgeMargin > workArea.Right)
        {
            targetLeft = cursorPosition.X - width - cursorOffsetX;
        }

        if (targetTop + height + edgeMargin > workArea.Bottom)
        {
            targetTop = cursorPosition.Y - height - cursorOffsetY;
        }

        var minLeft = workArea.Left + edgeMargin;
        var minTop = workArea.Top + edgeMargin;

        var maxLeft = workArea.Right - width - edgeMargin;
        var maxTop = workArea.Bottom - height - edgeMargin;

        if (maxLeft < minLeft)
        {
            maxLeft = minLeft;
        }

        if (maxTop < minTop)
        {
            maxTop = minTop;
        }

        Left = Math.Clamp(targetLeft, minLeft, maxLeft);
        Top = Math.Clamp(targetTop, minTop, maxTop);
    }

    private Rect ResolveCurrentMonitorWorkArea(out Point cursorPosition)
    {
        if (!GetCursorPos(out var cursorPoint))
        {
            cursorPosition = new Point(SystemParameters.WorkArea.Right - 24, SystemParameters.WorkArea.Bottom - 24);
            return SystemParameters.WorkArea;
        }

        var monitor = MonitorFromPoint(cursorPoint, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            cursorPosition = new Point(cursorPoint.X, cursorPoint.Y);
            return SystemParameters.WorkArea;
        }

        var monitorInfo = new NativeMonitorInfo
        {
            Size = Marshal.SizeOf<NativeMonitorInfo>()
        };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
        {
            cursorPosition = new Point(cursorPoint.X, cursorPoint.Y);
            return SystemParameters.WorkArea;
        }

        var source = PresentationSource.FromVisual(this);
        var transformFromDevice = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;

        cursorPosition = transformFromDevice.Transform(new Point(cursorPoint.X, cursorPoint.Y));
        var topLeft = transformFromDevice.Transform(new Point(monitorInfo.Work.Left, monitorInfo.Work.Top));
        var bottomRight = transformFromDevice.Transform(new Point(monitorInfo.Work.Right, monitorInfo.Work.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    private void CancelScheduledClose()
    {
        if (_closeCts is null)
        {
            return;
        }

        _closeCts.Cancel();
        _closeCts.Dispose();
        _closeCts = null;
    }

    protected override void OnClosed(EventArgs e)
    {
        CancelScheduledClose();
        _autoCloseRequested = false;
        base.OnClosed(e);
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e)
    {
        _autoCloseRequested = false;
        CloseSafely();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        e.Handled = true;
        _autoCloseRequested = false;
        CloseSafely();
    }

    private void RestartAppButton_OnClick(object sender, RoutedEventArgs e)
    {
        _autoCloseRequested = false;
        RestartAppRequested?.Invoke(this, EventArgs.Empty);
    }

    private static string NormalizeSingleLine(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "chưa có nội dung";
        }

        var normalized = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (normalized.Contains("  ", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        return $"{normalized[..(maxLength - 3)]}...";
    }

    private static double ResolveResultFontSize(string? resultText)
    {
        var length = resultText?.Trim().Length ?? 0;
        if (length <= 120)
        {
            return 17;
        }

        if (length <= 260)
        {
            return 16;
        }

        return 15;
    }

    private void ApplyResultLayout(string? resultText)
    {
        var text = resultText?.Trim() ?? string.Empty;
        var longestLineLength = text.Split(["\r\n", "\n"], StringSplitOptions.None)
            .Select(line => line.Trim().Length)
            .DefaultIfEmpty(0)
            .Max();

        if (longestLineLength <= 80)
        {
            Width = 560;
            ResultMessageTextBlock.MaxWidth = 500;
            ResultScrollViewer.MaxHeight = 300;
            return;
        }

        if (longestLineLength <= 140)
        {
            Width = 680;
            ResultMessageTextBlock.MaxWidth = 620;
            ResultScrollViewer.MaxHeight = 340;
            return;
        }

        Width = 780;
        ResultMessageTextBlock.MaxWidth = 720;
        ResultScrollViewer.MaxHeight = 420;
    }

    private void SetCurrentStep(string step, SymbolRegular icon)
    {
        StepStatusTextBlock.Text = step;
        StepStatusIcon.Symbol = icon;
        StepIconBadge.Background = GetStepBadgeBrush(icon);
    }

    private SymbolRegular ResolveStepIcon(string stepText)
    {
        var normalized = stepText.ToLowerInvariant();

        if (normalized.Contains("lỗi", StringComparison.Ordinal) || normalized.Contains("thất bại", StringComparison.Ordinal))
        {
            return SymbolRegular.ErrorCircle24;
        }

        if (normalized.Contains("clipboard", StringComparison.Ordinal) || normalized.Contains("copy", StringComparison.Ordinal))
        {
            return SymbolRegular.Clipboard24;
        }

        if (normalized.Contains("lưu", StringComparison.Ordinal) || normalized.Contains("lịch sử", StringComparison.Ordinal))
        {
            return SymbolRegular.History24;
        }

        if (normalized.Contains("kết quả", StringComparison.Ordinal)
            || normalized.Contains("hoàn tất", StringComparison.Ordinal)
            || normalized.Contains("thành công", StringComparison.Ordinal))
        {
            return SymbolRegular.Checkmark24;
        }

        if (normalized.Contains("dịch", StringComparison.Ordinal))
        {
            return SymbolRegular.Translate24;
        }

        if (normalized.Contains("khởi tạo", StringComparison.Ordinal)
            || normalized.Contains("nhận tác vụ", StringComparison.Ordinal)
            || normalized.Contains("chuẩn bị", StringComparison.Ordinal))
        {
            return SymbolRegular.Rocket24;
        }

        return SymbolRegular.ArrowSync24;
    }

    private Brush GetStepBadgeBrush(SymbolRegular icon)
    {
        return icon switch
        {
            SymbolRegular.Checkmark24 => _successBadgeBrush,
            SymbolRegular.ErrorCircle24 => _errorBadgeBrush,
            SymbolRegular.Clipboard24 => _clipboardBadgeBrush,
            SymbolRegular.History24 => _historyBadgeBrush,
            SymbolRegular.Translate24 => _processingBadgeBrush,
            SymbolRegular.ArrowSync24 => _processingBadgeBrush,
            _ => _infoBadgeBrush
        };
    }

    private void CloseSafely()
    {
        try
        {
            Close();
        }
        catch
        {
            // Ignore close failures for non-critical popup.
        }
    }

    private static bool IsInteractiveElement(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.Button ||
                source is System.Windows.Controls.TextBox ||
                source is ScrollViewer)
            {
                return true;
            }

            source = source switch
            {
                Visual visual => VisualTreeHelper.GetParent(visual),
                Visual3D visual3D => VisualTreeHelper.GetParent(visual3D),
                _ => null
            };
        }

        return false;
    }
}
