using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Leaflet.App.Files;

/// <summary>
/// A small window that asks for a new name, with the name without its extension selected, as in Explorer.
/// Used for the pages of the open book, whose list has no box to rename in place.
/// </summary>
public sealed class NameDialog : Window
{
    private readonly TextBox _box;

    private NameDialog(string title, string prompt, string name)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new System.Windows.Media.FontFamily("Yu Gothic UI");
        FontSize = 13;
        UseLayoutRounding = true;

        _box = new TextBox { Text = name, Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(2) };
        var ok = new Button { Content = "OK", MinWidth = 76, Padding = new Thickness(12, 4, 12, 4), IsDefault = true };
        ok.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "キャンセル", MinWidth = 76, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
        panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(_box);
        panel.Children.Add(buttons);
        Content = panel;

        var stem = Path.GetFileNameWithoutExtension(name).Length;
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            _box.Focus();
            _box.Select(0, stem);
        });
    }

    /// <summary>The name typed (trimmed), or null when cancelled.</summary>
    public static string? Ask(Window owner, string title, string prompt, string name)
    {
        var dialog = new NameDialog(title, prompt, name) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog._box.Text.Trim() : null;
    }
}
