using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SchoolMessenger.Shared;

namespace SchoolMessenger.Desktop;

// Web addresses in what teachers read become links. A link opens only after the reader sees the full address and agrees,
// so a look-alike address cannot open a page without being noticed.
static class MessageLinks
{
    public static void Open(DependencyObject? source, Uri target)
    {
        var owner = source is null ? null : Window.GetWindow(source);
        var shown = target.AbsoluteUri;
        var real = target.IdnHost != target.Host ? $"\n(실제 주소: {target.Scheme}://{target.IdnHost})" : "";
        if (Notice.Show(owner, $"이 주소를 인터넷 창으로 엽니다.\n\n{shown}{real}\n\n보낸 사람과 주소가 맞는지 확인하세요.", "링크 열기", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        try { Process.Start(new ProcessStartInfo(shown) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Notice.Show(owner, "인터넷 창을 열지 못했습니다. 주소를 복사해 직접 열어 주세요.\n\n" + shown, "링크 열기"); }
    }
    public static Hyperlink Link(Inline content, Uri target)
    {
        var link = new Hyperlink(content) { NavigateUri = target, ToolTip = target.AbsoluteUri, Cursor = Cursors.Hand };
        link.Click += (sender, _) => Open(sender as DependencyObject, target);
        // RequestNavigate would open the page without asking; Click above asks first.
        link.RequestNavigate += (_, e) => e.Handled = true;
        return link;
    }
    // The run's own words with every address in them made into a link, keeping the run's look.
    public static IEnumerable<Inline> Split(Run run)
    {
        var text = run.Text; var at = 0;
        foreach (var (start, length, target) in MessageText.Links(text))
        {
            if (start > at) yield return Copy(run, text[at..start]);
            yield return Link(Copy(run, text.Substring(start, length)), target);
            at = start + length;
        }
        if (at == 0) { yield return run; yield break; }
        if (at < text.Length) yield return Copy(run, text[at..]);
    }
    static Run Copy(Run run, string text)
    {
        var copy = new Run(text) { FontFamily = run.FontFamily, FontSize = run.FontSize, FontWeight = run.FontWeight, FontStyle = run.FontStyle, TextDecorations = run.TextDecorations };
        if (run.ReadLocalValue(TextElement.ForegroundProperty) != DependencyProperty.UnsetValue) copy.Foreground = run.Foreground;
        if (run.ReadLocalValue(TextElement.BackgroundProperty) != DependencyProperty.UnsetValue) copy.Background = run.Background;
        return copy;
    }
}

// A chat line or any plain text: <TextBlock local:LinkText.Text="{Binding Body}"/> shows the words with addresses as links.
// The link takes the text's own colour, so it stays readable on the blue bubble of one's own line.
static class LinkText
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached("Text", typeof(string), typeof(LinkText), new PropertyMetadata(null, Changed));
    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);
    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);
    static void Changed(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBlock block) return;
        block.Inlines.Clear();
        foreach (var inline in MessageLinks.Split(new Run((string?)e.NewValue ?? "")))
        {
            if (inline is Hyperlink link) link.SetBinding(TextElement.ForegroundProperty, new System.Windows.Data.Binding(nameof(TextBlock.Foreground)) { Source = block });
            block.Inlines.Add(inline);
        }
    }
}

// Pictures pasted into a message or chat: read from this PC's locked copy, or fetched once from the server and then kept.
static class MessagePictures
{
    static readonly string[] Kinds = [".png", ".jpg", ".jpeg", ".gif", ".bmp"];
    public static bool IsPicture(string name) => Kinds.Contains(Path.GetExtension(name).ToLowerInvariant());
    static readonly Dictionary<string, Task<BitmapSource?>> loading = new();
    public static Task<BitmapSource?> Load(MainWindow main, string id)
    {
        if (loading.TryGetValue(id, out var task)) return task;
        return loading[id] = Fetch();
        async Task<BitmapSource?> Fetch()
        {
            try { return await main.Archive.Picture(id) is { } bytes ? Decode(new MemoryStream(bytes)) : null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or ApiRequestException or NotSupportedException or InvalidOperationException or System.Security.Cryptography.CryptographicException or TaskCanceledException)
            { loading.Remove(id); return null; }
        }
    }
    public static BitmapSource? Decode(Stream stream)
    {
        try
        {
            var image = new BitmapImage();
            using (stream) { image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream; image.EndInit(); }
            image.Freeze(); return image;
        }
        catch (Exception error) when (error is NotSupportedException or FileFormatException or ArgumentException or IOException) { return null; }
    }
    public static BitmapSource? FromFile(string path) => File.Exists(path) ? Decode(File.OpenRead(path)) : null;
    // What stands where the picture goes: a note while it loads or when it cannot be shown, then the picture itself.
    // A click opens it at full size.
    public static FrameworkElement View(Func<Task<BitmapSource?>> load, double width = 520, PictureFile? file = null)
    {
        var holder = new Border { CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 4, 0, 4), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 8, 12, 8) };
        holder.SetResourceReference(Border.BackgroundProperty, "Soft");
        var note = new TextBlock { Text = "그림 불러오는 중…", FontSize = 12 }; note.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); holder.Child = note;
        _ = Show();
        return holder;
        async Task Show()
        {
            var picture = await load();
            if (picture is null) { note.Text = file?.Attachment.Expired == true ? "보관 기간이 지나 볼 수 없는 그림입니다." : "그림을 불러오지 못했습니다."; if (file is not null) { note.ToolTip = file.Attachment.Name; if (!file.Attachment.Expired) holder.ContextMenu = file.Menu(holder, null); } return; }
            holder.Padding = new Thickness(0); holder.Background = Brushes.Transparent;
            holder.Child = Picture(picture, width, file);
        }
    }
    public static FrameworkElement Picture(BitmapSource picture, double width, PictureFile? file = null)
    {
        var image = new Image { Source = picture, Stretch = Stretch.Uniform, Width = Math.Min(width, picture.Width), Cursor = Cursors.Hand, ToolTip = file is null ? "누르면 크게 봅니다" : "누르면 크게 봅니다 · 오른쪽 클릭: 다운로드, 복사" };
        if (file is not null) { System.Windows.Automation.AutomationProperties.SetName(image, file.Attachment.Name); image.ContextMenu = file.Menu(image, picture); }
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        image.MouseLeftButtonUp += (_, e) => { e.Handled = true; Enlarge(image, picture, file); };
        return image;
    }
    static void Enlarge(DependencyObject source, BitmapSource picture, PictureFile? file)
    {
        var owner = Window.GetWindow(source);
        var area = SystemParameters.WorkArea;
        FrameworkElement view = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new Image { Source = picture, Stretch = Stretch.None } };
        if (file is not null) view = file.WithBar(view, picture);
        var window = new Window { Title = "교무톡 · 그림", Owner = owner, Content = view, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Clamp(picture.Width + 40, file is null ? 160 : 460, area.Width * 0.9), Height = Math.Min(area.Height * 0.9, picture.Height + (file is null ? 60 : 130)) };
        if (owner?.TryFindResource("SchoolWindow") is Style style) window.Style = style;
        window.Show();
    }
}
