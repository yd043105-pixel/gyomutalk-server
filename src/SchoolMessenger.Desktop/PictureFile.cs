using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace SchoolMessenger.Desktop;

// A chat picture as a file: saved from its right-click menu or the large view, and copied. It is written from the copy kept
// on this PC, so it can be saved after the server has deleted the attachment too.
sealed class PictureFile(Attachment attachment, MainWindow main)
{
    public Attachment Attachment => attachment;
    public ContextMenu Menu(FrameworkElement from, BitmapSource? picture)
    {
        async Task Keep(bool elsewhere)
        {
            var window = Window.GetWindow(from);
            if (window is null) return;
            try { if (await Save(window, elsewhere) is { } path) Notice.Show(window, Downloads.Saved(path), "다운로드"); }
            catch (Exception error) when (Known(error)) { Notice.Show(window, Reason(error), "다운로드"); }
        }
        var menu = Downloads.Menu(() => Keep(false), () => Keep(true), attachment);
        if (picture is null) return menu;
        var copy = new MenuItem { Header = "사진 복사" };
        copy.Click += (_, _) => { if (Copy(picture) is { } problem && Window.GetWindow(from) is { } window) Notice.Show(window, problem, "사진 복사"); };
        menu.Items.Insert(2, copy);
        return menu;
    }
    // The large view: the picture, and a bar under it with its name and the buttons.
    public FrameworkElement WithBar(FrameworkElement view, BitmapSource picture)
    {
        var dock = new DockPanel();
        var bar = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16, 10, 16, 10) };
        bar.SetResourceReference(Border.BackgroundProperty, "Surface"); bar.SetResourceReference(Border.BorderBrushProperty, "Line");
        var row = new DockPanel(); bar.Child = row;
        var save = new Button { Content = "다운로드" }; save.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton"); DockPanel.SetDock(save, Dock.Right); row.Children.Add(save);
        var copy = new Button { Content = "복사", Margin = new Thickness(8, 0, 8, 0) }; DockPanel.SetDock(copy, Dock.Right); row.Children.Add(copy);
        var said = new TextBlock { Text = attachment.Name + " · " + Attachment.SizeText(attachment.Size), ToolTip = attachment.Name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        said.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); row.Children.Add(said);
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            try { if (await Save(Window.GetWindow(save)!, false) is { } path) { said.Text = Downloads.Saved(path); said.ToolTip = path; } }
            catch (Exception error) when (Known(error)) { said.Text = Reason(error); said.ToolTip = said.Text; }
            finally { save.IsEnabled = true; }
        };
        save.ContextMenu = Menu(save, null);
        copy.Click += (_, _) => said.Text = Copy(picture) ?? "사진을 복사했습니다. 붙여 넣을 곳에서 Ctrl+V를 누르세요.";
        DockPanel.SetDock(bar, Dock.Bottom); dock.Children.Add(bar); dock.Children.Add(view);
        return dock;
    }
    internal async Task<string?> Save(Window owner, bool elsewhere)
    {
        var bytes = await main.Archive.Picture(attachment.Id) ?? throw new IOException("사진을 불러오지 못했습니다. 잠시 뒤 다시 하세요.");
        if ((elsewhere ? Downloads.AskPath(owner, attachment.Name) : Downloads.FolderPath(owner, attachment.Name)) is not { } path) return null;
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }
    internal static string? Copy(BitmapSource picture)
    {
        try { Clipboard.SetImage(picture); return null; }
        catch (ExternalException) { return "다른 프로그램이 클립보드를 쓰고 있어 복사하지 못했습니다. 잠시 뒤 다시 하세요."; }
    }
    static bool Known(Exception error) => error is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or ApiRequestException or InvalidOperationException or TaskCanceledException;
    static string Reason(Exception error) => Api.Network(error) ? MainWindow.ServerQuiet : error.Message;
}
