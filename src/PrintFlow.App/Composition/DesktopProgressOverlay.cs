using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using PrintFlow.App.Resources;
using PrintFlow.Infrastructure.Automation;

namespace PrintFlow.App.Composition;

internal sealed class DesktopProgressOverlay : Window
{
    private readonly TextBlock _heading = Label(13, Brushes.LightSkyBlue);
    private readonly TextBlock _elapsed = Label(12, Brushes.LightGray);
    private readonly TextBlock _current = Label(17, Brushes.White);
    private readonly TextBlock _history = Label(12, Brushes.Gainsboro);
    private readonly TextBlock _detail = Label(13, Brushes.LightSalmon);

    internal DesktopProgressOverlay()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        Topmost = true;
        IsHitTestVisible = false;
        var area = SystemParameters.WorkArea;
        Width = Math.Min(364, area.Width);
        Left = Math.Max(area.Left, area.Right - Width - 12);
        Top = area.Top + 12;
        SizeToContent = SizeToContent.Height;
        var panel = new StackPanel();
        foreach (var item in new[] { _heading, _current, _elapsed, _history, _detail }) panel.Children.Add(item);
        Content = new Border
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(14, 9, 14, 12),
            Background = new SolidColorBrush(Color.FromArgb(240, 25, 32, 42)), Child = panel,
        };
        // Have a real layered HWND with click-through styles before showing any pixels.
        if (!PassiveOverlayWindow.Configure(new WindowInteropHelper(this).EnsureHandle()))
            throw new InvalidOperationException("Could not configure the passive progress window.");
    }

    private static TextBlock Label(double size, Brush color) => new()
    {
        FontSize = size, Foreground = color, TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = size * 5,
        Margin = new Thickness(0, 4, 0, 0),
    };

    // Some desktop calls are synchronous. Their status must still repaint while they are in flight.
    internal static void Start(IServiceProvider services, CancellationToken shutdown)
    {
        var progress = services.GetRequiredService<DesktopOperationProgress>();
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var stop = shutdown.Register(() => dispatcher.BeginInvokeShutdown(DispatcherPriority.Send));
            DesktopProgressOverlay? window = null;
            DesktopProgressSnapshot? rendered = null;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            timer.Tick += (_, _) =>
            {
                var snapshot = progress.Current;
                if (snapshot is null || snapshot.Status != "Running" &&
                    DateTimeOffset.Now - snapshot.Updated >= TimeSpan.FromSeconds(snapshot.Status == "Completed" ? 3 : 15))
                {
                    if (window?.IsVisible == true) window.Hide();
                    return;
                }
                window ??= new DesktopProgressOverlay();
                if (!ReferenceEquals(snapshot, rendered))
                {
                    window.Render(snapshot);
                    rendered = snapshot;
                }
                var stepTime = snapshot.Steps[^1].Time;
                var end = snapshot.Status == "Running" ? DateTimeOffset.Now : snapshot.Updated;
                var seconds = Math.Max(0, (int)(end - stepTime).TotalSeconds);
                window._elapsed.Text = string.Format(OperatorCulture.Current, Text("Elapsed"), stepTime, seconds);
                if (!window.IsVisible) window.Show();
            };
            try
            {
                timer.Start();
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                // A presentation failure must never affect the operator's job.
                Trace.TraceWarning("Desktop progress display stopped: {0}", ex.Message);
            }
            finally { timer.Stop(); window?.Close(); }
        }) { Name = "PrintFlow desktop progress", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static string Text(string key) => Strings.Resolve("DesktopProgress_" + key);

    internal void Render(DesktopProgressSnapshot snapshot)
    {
        _heading.Text = $"{Text(snapshot.Application)}  ·  {Text(snapshot.Operation)}  ·  {Text(snapshot.Status)}";
        var current = snapshot.Steps[^1];
        string Action(DesktopProgressStep step) => string.Format(OperatorCulture.Current, Text(step.Key), step.Argument);
        _current.Text = $"{current.Number:00}   {Action(current)}";
        _history.Text = string.Join(Environment.NewLine, snapshot.Steps.SkipLast(1)
            .Select(s => $"{s.Time:HH:mm:ss}    {s.Number:00}   {Action(s)}"));
        _history.Visibility = _history.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _detail.Text = snapshot.Detail;
        _detail.Visibility = string.IsNullOrEmpty(snapshot.Detail) ? Visibility.Collapsed : Visibility.Visible;
    }
}
