using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Leaflet.App.Files;

/// <summary>
/// A small window over the main one while an archive is written again, which takes a while on a network drive.
/// The main window takes no input until the work is done (the book is closed meanwhile: Esc would quit the app).
/// The window is there from the start but only seen after a moment, so that quick work does not flash.
/// </summary>
public sealed class BusyDialog : Window
{
    private static readonly TimeSpan ShowAfter = TimeSpan.FromMilliseconds(400);

    private readonly TextBlock _step;
    private readonly ProgressBar _bar;
    private bool _finished;

    private BusyDialog(string what, string step)
    {
        Title = "Leaflet";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;  // for the opacity
        Opacity = 0;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Yu Gothic UI");
        FontSize = 13;
        UseLayoutRounding = true;

        _step = new TextBlock { Text = step };
        _bar = new ProgressBar { Height = 14, Margin = new Thickness(0, 10, 0, 0), Maximum = 1, IsIndeterminate = true };
        var panel = new StackPanel { Margin = new Thickness(16, 14, 16, 16) };
        panel.Children.Add(new TextBlock { Text = what, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(_step);
        panel.Children.Add(_bar);
        Content = new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Background = SystemColors.WindowBrush, Child = panel };
    }

    /// <summary>For the dialogs Windows shows during the work: in front of this one.</summary>
    public nint Handle => new WindowInteropHelper(this).Handle;

    /// <summary>What is being done now. How far it is, is not known until <see cref="Report"/>.</summary>
    public void Step(string text)
    {
        _step.Text = text;
        _bar.IsIndeterminate = true;
    }

    /// <summary>How far the step is, from 0 to 1. From any thread.</summary>
    public void Report(double done) => Dispatcher.BeginInvoke(() =>
    {
        _bar.IsIndeterminate = false;
        _bar.Value = done;
    });

    /// <summary>Does the work with the window shown, and returns when it is done. What the work throws is thrown here.</summary>
    /// <param name="what">What the work is on (the archive's name).</param>
    public static void Run(Window owner, string what, string step, Func<BusyDialog, Task> work)
    {
        var dialog = new BusyDialog(what, step) { Owner = owner };
        ExceptionDispatchInfo? error = null;
        var timer = new DispatcherTimer { Interval = ShowAfter };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            dialog.Opacity = 1;
        };
        dialog.Loaded += async (_, _) =>
        {
            timer.Start();
            try
            {
                await work(dialog);
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
            timer.Stop();
            dialog._finished = true;
            // Not from inside Loaded, when the work was done at once.
            _ = dialog.Dispatcher.BeginInvoke(dialog.Close);
        };
        dialog.ShowDialog();
        error?.Throw();
    }

    /// <summary>Alt+F4 does not close it: the work goes on.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_finished) e.Cancel = true;
        base.OnClosing(e);
    }
}
