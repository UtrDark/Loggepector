using System;
using System.IO;
using System.Linq;
using System.ComponentModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Loggepector.Models;
using Loggepector.ViewModels;

namespace Loggepector.Views;

public partial class WebSocketWindow : Window
{
    private bool _copying;
    private bool _followTail = true;
    private bool _scrollPending;
    private bool _closed;
    private ScrollViewer? _logScroll;
    private PixelPoint _normalPosition;
    private Size _normalSize;
    private WindowState _lastWindowState = WindowState.Normal;

    private void MessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_followTail) QueueScrollToEnd();
    }

    private void QueueScrollToEnd()
    {
        if (_scrollPending) return;
        _scrollPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed && _followTail && _logScroll is { } scroll && LogsList.ItemCount > 0)
            {
                LogsList.ScrollIntoView(LogsList.Items[LogsList.ItemCount - 1]);
                scroll.ScrollToEnd();
            }
            _scrollPending = false;
        }, DispatcherPriority.Loaded);
    }

    private void LogScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_scrollPending || _closed || _logScroll is not { } scroll) return;
        if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0)
        {
            if (_followTail) QueueScrollToEnd();
            return;
        }
        if (e.OffsetDelta.Y == 0) return;
        var model = (WebSocketViewModel)DataContext!;
        _followTail = !model.IsFindVisible && string.IsNullOrWhiteSpace(model.Query) && !model.HasSearchBadges
            && scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y <= 1;
    }
    public WebSocketWindow()
    {
        InitializeComponent();
        _normalSize = new Size(Width, Height);
        PositionChanged += (_, _) => { if (WindowState == WindowState.Normal) _normalPosition = Position; };
        SizeChanged += (_, _) => { if (WindowState == WindowState.Normal) _normalSize = Bounds.Size; };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized) _lastWindowState = WindowState;
        };
        AddHandler(KeyDownEvent, HandleKeys, RoutingStrategies.Tunnel);
        LogsList.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (e.Delta.Y > 0) _followTail = false;
        }, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            var model = (WebSocketViewModel)DataContext!;
            model.PropertyChanged += ViewModelChanged;
            model.Messages.CollectionChanged += MessagesChanged;
            _logScroll = LogsList.GetVisualDescendants().OfType<ScrollViewer>().First();
            _logScroll.ScrollChanged += LogScrollChanged;
            QueueScrollToEnd();
        };
        Closed += (_, _) =>
        {
            var model = (WebSocketViewModel)DataContext!;
            _closed = true;
            model.PropertyChanged -= ViewModelChanged;
            model.Messages.CollectionChanged -= MessagesChanged;
            if (_logScroll is { } scroll) scroll.ScrollChanged -= LogScrollChanged;
            model.Close();
        };
    }

    public WebSocketWindowSettings CaptureSettings()
    {
        var size = WindowState == WindowState.Normal ? Bounds.Size : _normalSize;
        var position = WindowState == WindowState.Normal ? Position : _normalPosition;
        return ((WebSocketViewModel)DataContext!).CaptureSettings() with
        {
            X = position.X,
            Y = position.Y,
            Width = size.Width,
            Height = size.Height,
            State = _lastWindowState.ToString(),
            FollowTail = _followTail
        };
    }

    public void RestoreSettings(WebSocketWindowSettings settings)
    {
        ((WebSocketViewModel)DataContext!).RestoreSettings(settings);
        var screen = Screens.All.FirstOrDefault(screen => screen.WorkingArea.Contains(new PixelPoint(settings.X + 40, settings.Y + 20)))
            ?? Screens.Primary ?? throw new InvalidOperationException("Не найден экран для восстановления окна.");
        Width = Math.Max(MinWidth, Math.Min(settings.Width, screen.WorkingArea.Width / screen.Scaling));
        Height = Math.Max(MinHeight, Math.Min(settings.Height, screen.WorkingArea.Height / screen.Scaling));
        var area = screen.WorkingArea;
        Position = new PixelPoint(Math.Clamp(settings.X, area.X, Math.Max(area.X, area.Right - (int)(Width * screen.Scaling))),
            Math.Clamp(settings.Y, area.Y, Math.Max(area.Y, area.Bottom - (int)(Height * screen.Scaling))));
        _normalPosition = Position;
        _normalSize = new Size(Width, Height);
        _followTail = settings.FollowTail;
        WindowState = settings.State switch
        {
            "Normal" => WindowState.Normal,
            "Maximized" => WindowState.Maximized,
            "FullScreen" => WindowState.FullScreen,
            _ => throw new ArgumentException("Неизвестное состояние окна.")
        };
    }

    private void ViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        var model = (WebSocketViewModel)DataContext!;
        if (e.PropertyName is nameof(WebSocketViewModel.Query) or nameof(WebSocketViewModel.FindText) ||
            (e.PropertyName == nameof(WebSocketViewModel.IsFindVisible) && model.IsFindVisible) ||
            (e.PropertyName == nameof(WebSocketViewModel.HasSearchBadges) && model.HasSearchBadges))
            _followTail = false;
        if (e.PropertyName == nameof(WebSocketViewModel.CurrentFindMessage) &&
            ((WebSocketViewModel)DataContext!).CurrentFindMessage is { } entry)
            Dispatcher.UIThread.Post(() => LogsList.ScrollIntoView(entry));
    }

    private async void HandleKeys(object? sender, KeyEventArgs e)
    {
        var model = (WebSocketViewModel)DataContext!;
        if (LogsList.IsKeyboardFocusWithin && e.Key is Key.Up or Key.PageUp or Key.Home)
            _followTail = false;
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            model.IsFindVisible = true;
            Dispatcher.UIThread.Post(() => { FindBox.Focus(); FindBox.SelectAll(); });
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && model.IsFindVisible)
        {
            model.CloseFindCommand.Execute(null);
            LogsList.Focus();
            e.Handled = true;
        }
        else if ((e.Key == Key.F3 || (e.Key == Key.Enter && FindBox.IsKeyboardFocusWithin)) && model.IsFindVisible)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) model.FindPreviousCommand.Execute(null);
            else model.FindNextCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && LogsList.SelectedItems!.Count > 0)
        {
            if (e.Source is not Visual visual || !visual.GetVisualAncestors().Prepend(visual).Contains(LogsList)) return;
            e.Handled = true;
            if (_copying) return;
            _copying = true;
            try
            {
                var clipboard = Clipboard ?? throw new InvalidOperationException("Буфер обмена недоступен.");
                var selected = LogsList.SelectedItems.Cast<WebSocketLog>().OrderBy(entry => entry.Id)
                    .Select(entry => new LogEntryViewModel(new LogEntry(entry.Received.LocalDateTime, entry.Type, entry.Text, 0),
                        entry.Received.LocalDateTime, relative: false, parts: entry.Parts)).ToArray();
                using var bitmap = LogImageRenderer.Render(selected, ActualThemeVariant == ThemeVariant.Dark, false);
                using var stream = new MemoryStream();
                bitmap.Save(stream);
                var item = new DataTransferItem();
                item.SetBitmap(bitmap);
                item.Set(DataFormat.CreateBytesPlatformFormat(OperatingSystem.IsWindows() ? "PNG" : "image/png"), stream.ToArray());
                var data = new DataTransfer();
                data.Add(item);
                await clipboard.SetDataAsync(data);
                await clipboard.FlushAsync();
                _ = model.ShowCopyNoticeAsync();
            }
            catch (Exception exception) { model.CopyNotice = $"Не удалось скопировать: {exception.Message}"; }
            finally { _copying = false; }
        }
    }
}
