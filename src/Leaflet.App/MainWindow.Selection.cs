using System.IO;
using System.Windows;
using System.Windows.Controls;
using Leaflet.App.Files;
using Leaflet.App.Imaging;
using Leaflet.Core.Books;

namespace Leaflet.App;

// ---- The selection on the image view: copy, save, make the title -------------------------
//
// A rectangle dragged on the pages (SpreadView.Selection.cs) is cut out of the pages at their own pixels
// (across a spread, the two pages are joined). The right-click menu and Ctrl+C / Ctrl+S act on it, and it can
// become the book's title image, as a whole page can from the file list (docs/04-file-operations.md 5).
public partial class MainWindow
{
    private void Viewer_SelectionChanged(object? sender, EventArgs e)
    {
        if (Viewer.SelectionPlan() is not { } plan)
        {
            StatusText.Text = "";
            return;
        }
        StatusText.Text = plan.Parts is [var only]
            ? $"選択範囲: {only.Source.X}, {only.Source.Y} – {plan.Width} × {plan.Height}"
            : $"選択範囲: {plan.Width} × {plan.Height}（{plan.Parts.Count} ページ）";
    }

    /// <summary>The items of the right-click menu for the selection, at the top of <paramref name="items"/>.</summary>
    private void AddSelectionItems(ItemCollection items)
    {
        if (!Viewer.HasSelection || _cache is null) return;
        var book = _cache.Book;
        var canTitle = CanTakeTitle(book);
        var index = 0;
        items.Insert(index++, Item("選択範囲をコピー(_C)", false, () => _ = CopySelectionAsync(), "Ctrl+C"));
        items.Insert(index++, Item("選択範囲をファイルへ保存(_S)...", false, () => _ = SaveSelectionAsync(), "Ctrl+S"));
        items.Insert(index++, Enabled(Item(canTitle ? "選択範囲をタイトルに設定(_L)" : "選択範囲をタイトルに設定（ZIP の書庫だけ）", false,
            () => _ = SetSelectionAsTitleAsync()), canTitle));
        items.Insert(index++, Item("選択を解除", false, Viewer.ClearSelection, "Esc"));
        items.Insert(index, new Separator());
    }

    /// <summary>
    /// The selection cut out of the pages shown. Null when there is nothing to cut or it failed; the status bar
    /// then says why (the menu's actions are not awaited, so an error would otherwise go unseen).
    /// </summary>
    private SelectionCut? CutSelection()
    {
        try
        {
            if (Viewer.SelectionPlan() is { } plan && SelectionCut.Make(Viewer.Pages, plan) is { } cut) return cut;
            StatusText.Text = "切り抜ける範囲がありません";
        }
        catch (Exception ex)
        {
            StatusText.Text = "切り抜けませんでした: " + ex.Message;
        }
        return null;
    }

    /// <summary>Ctrl+C or the menu: the selection as a picture (for paint programs) and as a file (for Explorer).</summary>
    private async Task CopySelectionAsync()
    {
        if (CutSelection() is not { } cut) return;
        var (picture, extension, name) = (cut.Picture, cut.Extension, cut.Name);
        StatusText.Text = "コピーしています…";
        string file;
        try
        {
            file = await Task.Run(() =>
            {
                var folder = PageExport.NewCopyFolder(Path.Combine(Path.GetTempPath(), "Leaflet", "Copied"));
                var path = Path.Combine(folder, name);
                File.WriteAllBytes(path, SelectionCut.Encode(picture, extension));
                return path;
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = "コピーできませんでした: " + ex.Message;
            return;
        }
        var error = FileClipboard.Put([file], cut: false, picture);
        StatusText.Text = error ?? $"選択範囲（{picture.PixelWidth} × {picture.PixelHeight}）をコピーしました";
    }

    /// <summary>Ctrl+S or the menu: the selection to a file named in the dialog.</summary>
    private async Task SaveSelectionAsync()
    {
        if (CutSelection() is not { } cut) return;
        var (picture, extension, name) = (cut.Picture, cut.Extension, cut.Name);
        var start = _settings.LastSaveFolder is { } last && Directory.Exists(last)
            ? last
            : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "選択範囲をファイルへ保存",
            FileName = name,
            InitialDirectory = start,
            DefaultExt = extension,
            Filter = extension == ".jpg" ? "JPEG ファイル|*.jpg|PNG ファイル|*.png" : "PNG ファイル|*.png|JPEG ファイル|*.jpg",
        };
        if (dialog.ShowDialog(this) != true) return;
        var path = dialog.FileName;
        // The type chosen in the dialog (or typed as the extension) decides the format.
        var chosen = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => ".png",
            ".jpg" or ".jpeg" => ".jpg",
            _ => extension,
        };
        _settings.LastSaveFolder = Path.GetDirectoryName(path);
        StatusText.Text = "保存しています…";
        try
        {
            await Task.Run(() => File.WriteAllBytes(path, SelectionCut.Encode(picture, chosen)));
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存できませんでした: " + ex.Message;
            return;
        }
        // Done with it: the wheel turns pages again (the status is set after, as ending it clears the status).
        Viewer.ClearSelection();
        StatusText.Text = $"{Path.GetFileName(path)} を保存しました";
    }

    /// <summary>The menu: the selection becomes the book's title image.</summary>
    private async Task SetSelectionAsTitleAsync()
    {
        if (_cache is null || !CanTakeTitle(_cache.Book) || CutSelection() is not { } cut) return;
        byte[] bytes;
        try
        {
            bytes = await Task.Run(() => SelectionCut.Encode(cut.Picture, cut.Extension));
        }
        catch (Exception ex)
        {
            StatusText.Text = "画像を作れませんでした: " + ex.Message;
            return;
        }
        // Done with it (the book is opened again anyway, which ends it too).
        Viewer.ClearSelection();
        await SetTitleAsync(cut.Extension, bytes, "選択範囲");
    }
}
