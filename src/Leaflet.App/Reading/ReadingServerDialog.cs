using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Leaflet.Core.Reading;

namespace Leaflet.App.Reading;

/// <summary>
/// Sets the reading server: whether to use one, its URL and its token, with a button that tries them.
/// </summary>
public sealed class ReadingServerDialog : Window
{
    private readonly CheckBox _enabled;
    private readonly TextBox _url;
    private readonly TextBox _token;
    private readonly TextBlock _result;
    private readonly Button _check;

    private ReadingServerDialog(ReadingServerOptions? current)
    {
        Title = "読書記録サーバーとの連携";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Yu Gothic UI");
        FontSize = 13;
        UseLayoutRounding = true;

        _enabled = new CheckBox { Content = "読書記録サーバーと連携する", IsChecked = current is not null, Margin = new Thickness(0, 10, 0, 0) };
        _url = new TextBox { Text = current?.Url ?? ReadingServerOptions.DefaultUrl, Padding = new Thickness(2), Margin = new Thickness(0, 2, 0, 0) };
        _token = new TextBox { Text = current?.Token ?? "", Padding = new Thickness(2), Margin = new Thickness(0, 2, 0, 0) };
        _check = new Button { Content = "接続を確認", Padding = new Thickness(12, 3, 12, 3), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        _check.Click += async (_, _) => await CheckAsync();
        _result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

        var fields = new StackPanel { Margin = new Thickness(20, 4, 0, 0) };
        fields.Children.Add(new TextBlock { Text = "URL", Margin = new Thickness(0, 6, 0, 0) });
        fields.Children.Add(_url);
        fields.Children.Add(new TextBlock { Text = "トークン", Margin = new Thickness(0, 8, 0, 0) });
        fields.Children.Add(_token);
        fields.Children.Add(_check);
        fields.Children.Add(_result);
        fields.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(CheckBox.IsChecked)) { Source = _enabled });

        var ok = new Button { Content = "OK", MinWidth = 76, Padding = new Thickness(12, 4, 12, 4), IsDefault = true };
        ok.Click += (_, _) =>
        {
            if (_enabled.IsChecked == true && ReadingServerClient.ParseUrl(_url.Text) is null)
            {
                _result.Text = "URL は http:// か https:// で始まる形で指定してください。";
                _result.Foreground = Brushes.Firebrick;
                return;
            }
            DialogResult = true;
        };
        var cancel = new Button { Content = "キャンセル", MinWidth = 76, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var panel = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
        panel.Children.Add(new TextBlock
        {
            Text = "読んだ書庫（書庫ファイルのパス、開いた回数、表示したページ数）をサーバーに送り、"
                + "サーバーがすすめる書庫をアドレスバーの右の「おすすめ」に出します。ページの画像は送りません。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(_enabled);
        panel.Children.Add(fields);
        panel.Children.Add(buttons);
        Content = panel;
    }

    private ReadingServerOptions Options => new(_url.Text.Trim(), _token.Text.Trim());

    private async Task CheckAsync()
    {
        _check.IsEnabled = false;
        _result.Foreground = SystemColors.ControlTextBrush;
        _result.Text = "確認しています…";
        try
        {
            using var client = new ReadingServerClient(Options);
            var status = await client.CheckAsync();
            _result.Text = $"接続できました（{status.App} {status.Version}、登録 {status.Books} 冊）。";
        }
        catch (ReadingServerException ex)
        {
            _result.Foreground = Brushes.Firebrick;
            _result.Text = ex.Message;
        }
        finally
        {
            _check.IsEnabled = true;
        }
    }

    /// <summary>False when cancelled. Otherwise <paramref name="options"/> is the server to use, or null for none.</summary>
    public static bool Ask(Window owner, ReadingServerOptions? current, out ReadingServerOptions? options)
    {
        var dialog = new ReadingServerDialog(current) { Owner = owner };
        options = null;
        if (dialog.ShowDialog() != true) return false;
        if (dialog._enabled.IsChecked == true) options = dialog.Options;
        return true;
    }
}
