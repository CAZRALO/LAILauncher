using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Launcher.AI;
using Launcher.App.Services;

namespace Launcher.App;

public partial class AIStreamingWindow : Window
{
    private static SolidColorBrush FreezeBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly SolidColorBrush CompletedBg = FreezeBrush(0x22, 0x10, 0xB9, 0x81);
    private static readonly SolidColorBrush CompletedBorder = FreezeBrush(0x44, 0x10, 0xB9, 0x81);
    private static readonly SolidColorBrush CompletedFg = FreezeBrush(0xFF, 0x10, 0xB9, 0x81);
    private static readonly SolidColorBrush StoppedBg = FreezeBrush(0x22, 0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush StoppedBorder = FreezeBrush(0x44, 0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush StoppedFg = FreezeBrush(0xFF, 0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush ErrorBg = FreezeBrush(0x22, 0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush ErrorBorder = FreezeBrush(0x44, 0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush ErrorFg = FreezeBrush(0xFF, 0xEF, 0x44, 0x44);

    private readonly IAIProvider _aiProvider;
    private readonly string _prompt;
    private readonly string _model;
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _stopwatch = new();
    private readonly DispatcherTimer _timer = new();
    private readonly DispatcherTimer _flushTimer = new();
    private readonly ConcurrentQueue<string> _pendingTokens = new();
    private readonly StringBuilder _responseBuilder = new();
    private bool _isStreaming = true;
    private bool _firstTokenPending = true;
    private bool _ctsDisposed;

    public AIStreamingWindow(IAIProvider aiProvider, string prompt, string? model = null)
    {
        InitializeComponent();
        _aiProvider = aiProvider;
        _prompt = prompt;
        _model = !string.IsNullOrWhiteSpace(model) ? model : aiProvider.DefaultModel;

        PromptText.Text = _prompt;
        ModelBadgeText.Text = _model;

        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += (s, e) =>
        {
            if (_stopwatch.IsRunning)
            {
                TimeElapsedText.Text = $"⏱ {_stopwatch.Elapsed.TotalSeconds:F1}s";
            }
        };

        _flushTimer.Interval = TimeSpan.FromMilliseconds(40);
        _flushTimer.Tick += (s, e) => FlushPendingTokens();

        Loaded += OnLoaded;
        Closing += (s, e) =>
        {
            CancelStreamingSafely();
            _timer.Stop();
            _flushTimer.Stop();
        };
    }

    private void CancelStreamingSafely()
    {
        if (_ctsDisposed) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.EnableWindowBlur(this);
        ResponseTextBox.Text = "Đang kết nối tới Ollama...\n";
        _stopwatch.Start();
        _timer.Start();
        _flushTimer.Start();

        try
        {
            var tokenCt = _cts.Token;
            await foreach (var token in _aiProvider.GenerateStreamAsync(_prompt, _model, tokenCt))
            {
                _pendingTokens.Enqueue(token);
            }

            _flushTimer.Stop();
            FlushPendingTokens();
            _isStreaming = false;
            _stopwatch.Stop();
            SetStatusCompleted();
        }
        catch (OperationCanceledException)
        {
            _flushTimer.Stop();
            FlushPendingTokens();
            _isStreaming = false;
            _stopwatch.Stop();
            SetStatusStopped();
        }
        catch (Exception ex)
        {
            _flushTimer.Stop();
            FlushPendingTokens();
            _isStreaming = false;
            _stopwatch.Stop();
            SetStatusError($"Lỗi kết nối: {ex.Message}\n\nHãy đảm bảo Ollama đang chạy trên máy (mặc định tại {_aiProvider.CurrentEndpoint}).\nKhởi động bằng cách mở Terminal và gõ: ollama run {_model}");
        }
        finally
        {
            _ctsDisposed = true;
            _cts.Dispose();
        }
    }

    private void FlushPendingTokens()
    {
        if (_pendingTokens.IsEmpty) return;

        var chunk = new StringBuilder();
        while (_pendingTokens.TryDequeue(out var token))
        {
            chunk.Append(token);
        }

        if (chunk.Length == 0) return;

        if (_firstTokenPending)
        {
            ResponseTextBox.Clear();
            _firstTokenPending = false;
        }

        var text = chunk.ToString();
        _responseBuilder.Append(text);
        ResponseTextBox.AppendText(text);
        ResponseScrollViewer.ScrollToEnd();

        var words = _responseBuilder.Length / 5; // heuristic approximation
        TokenEstimateText.Text = $"~{words} từ";
    }

    private void SetStatusCompleted()
    {
        StatusBorder.Background = CompletedBg;
        StatusBorder.BorderBrush = CompletedBorder;
        StatusBadgeText.Text = "Hoàn tất";
        StatusBadgeText.Foreground = CompletedFg;
        StopButton.IsEnabled = false;
    }

    private void SetStatusStopped()
    {
        StatusBorder.Background = StoppedBg;
        StatusBorder.BorderBrush = StoppedBorder;
        StatusBadgeText.Text = "Đã dừng";
        StatusBadgeText.Foreground = StoppedFg;
        StopButton.IsEnabled = false;
    }

    private void SetStatusError(string errorMessage)
    {
        StatusBorder.Background = ErrorBg;
        StatusBorder.BorderBrush = ErrorBorder;
        StatusBadgeText.Text = "Không thể kết nối";
        StatusBadgeText.Foreground = ErrorFg;
        StopButton.IsEnabled = false;

        ResponseTextBox.AppendText($"\n\n[Lỗi kết nối Ollama]\n{errorMessage}");
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private async void OnCopyClicked(object sender, RoutedEventArgs e)
    {
        var text = ResponseTextBox.Text;
        if (!string.IsNullOrEmpty(text))
        {
            Launcher.Core.Utilities.ClipboardHelper.SetText(text);
            CopyButton.Content = "✓ Đã sao chép!";
            await Task.Delay(1500);
            CopyButton.Content = "Sao chép (Ctrl+C)";
        }
    }

    private void OnStopClicked(object sender, RoutedEventArgs e)
    {
        if (_isStreaming)
        {
            CancelStreamingSafely();
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        CancelStreamingSafely();
        Close();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_isStreaming)
            {
                CancelStreamingSafely();
                _isStreaming = false;
            }
            else
            {
                Close();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (ResponseTextBox.SelectionLength == 0)
            {
                OnCopyClicked(sender, e);
                e.Handled = true;
            }
        }
    }
}
