using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace SchoolMessenger.Desktop;

// Files received in 교무톡 land in one folder without asking: 문서\GyomutalkFiles. Right-click offers that folder
// (showing where it is) or 다른 이름으로 저장 to choose the place and name.
static class Downloads
{
    // Test runs (their own data folder) save beside that folder, never into the real documents folder.
    // Test runs (and the screen tour pressing every button) open no program or folder window; the last one asked for is kept.
    static bool Testing => Environment.GetEnvironmentVariable("SCHOOL_UI_LOCALDIR") is { Length: > 0 };
    internal static string? LastShown { get; private set; }
    internal static string Folder => Environment.GetEnvironmentVariable("SCHOOL_UI_LOCALDIR") is { Length: > 0 } test ? Path.Combine(test, "GyomutalkFiles")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GyomutalkFiles");

    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

    // The sender chose the name: only its last part is kept, characters Windows refuses become _, and it stays short.
    internal static string CleanName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = string.Concat((name ?? "").Replace('\\', '/').Split('/')[^1].Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c)).Trim().TrimEnd('.', ' ');
        if (clean.Length == 0) clean = "받은 파일";
        var stem = Path.GetFileNameWithoutExtension(clean); var extension = Path.GetExtension(clean);
        if (extension.Length > 20) { stem = clean; extension = ""; }
        if (stem.Length > 120) stem = stem[..120];
        if (stem.Length == 0 || Reserved.Contains(stem)) stem = "_" + stem;
        return stem + extension;
    }

    // A free path in the folder: a file already there is kept, and the new one becomes "이름 (2).확장자".
    internal static string FreePath(string? name)
    {
        Directory.CreateDirectory(Folder);
        var clean = CleanName(name);
        var stem = Path.GetFileNameWithoutExtension(clean); var extension = Path.GetExtension(clean);
        var path = Path.Combine(Folder, clean);
        for (var n = 2; File.Exists(path) || Directory.Exists(path); n++) path = Path.Combine(Folder, $"{stem} ({n}){extension}");
        return path;
    }

    // Left click: into the folder, then the file opens. A file of the same name already there is the teacher's call:
    // 덮어쓰기 replaces it, 파일명 변경 saves "이름 (2)", 건너뛰기 keeps it and opens it, 취소 does nothing.
    // Returns the saved path, or null when nothing was saved.
    internal static async Task<string?> ToFolder(Window owner, Api api, Attachment file) => await ToFolder(owner, api, file, true);
    // open: a single file opens once received; 모두 받기 opens the folder at the end instead of every file.
    static async Task<string?> ToFolder(Window owner, Api api, Attachment file, bool open)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, CleanName(file.Name));
        if (File.Exists(path))
        {
            switch (Notice.Choose(owner, $"GyomutalkFiles 폴더에 이름이 같은 파일이 있습니다.\n{Path.GetFileName(path)}\n\n어떻게 할까요?", "같은 이름의 파일",
                ["취소", "건너뛰기", "파일명 변경", "덮어쓰기"], 0))
            {
                case 0: return null;
                case 1: if (open) Open(owner, path); return null;
                case 2: path = FreePath(file.Name); break;
            }
        }
        else if (Directory.Exists(path)) path = FreePath(file.Name);
        if (!await AttachmentTransferWindow.Save(owner, api, file.Id, path)) return null;
        if (open) Open(owner, path);
        return path;
    }

    // Opens a saved file with its program. Only the document types the school server accepts are opened by themselves.
    internal static void Open(Window owner, string path)
    {
        if (Testing) { LastShown = path; return; }
        try { SchoolMessenger.Shared.FilePolicy.Name(path); }
        catch (SchoolMessenger.Shared.FilePolicyException) { ShowInFolder(path); return; }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        { Notice.Show(owner, "파일을 열 프로그램을 찾지 못했습니다. 받은 파일 폴더를 엽니다.\n" + Path.GetFileName(path)); ShowInFolder(path); }
    }

    // The folder, with the file selected when it is there.
    internal static void ShowInFolder(string? path)
    {
        if (Testing) { LastShown = path ?? Folder; return; }
        if (path is null || !File.Exists(path)) { OpenFolder(); return; }
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path }, UseShellExecute = false })?.Dispose();
    }

    // The folder button beside a received file: shows that file in the folder when it was already saved there.
    internal static void ShowFile(Attachment? file) => ShowInFolder(file is null ? null : Path.Combine(Folder, CleanName(file.Name)));

    internal static async Task<string?> SaveAs(Window owner, Api api, Attachment file) =>
        AskPath(owner, file.Name) is { } path && await AttachmentTransferWindow.Save(owner, api, file.Id, path) ? path : null;

    internal static string? AskPath(Window owner, string name)
    {
        Directory.CreateDirectory(Folder);
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = CleanName(name), InitialDirectory = Folder };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    // Where a picture already on this PC goes in the folder; null when the teacher keeps the file already there.
    internal static string? FolderPath(Window owner, string name)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, CleanName(name));
        if (Directory.Exists(path)) return FreePath(name);
        if (!File.Exists(path)) return path;
        return Notice.Choose(owner, $"GyomutalkFiles 폴더에 이름이 같은 파일이 있습니다.\n{Path.GetFileName(path)}\n\n어떻게 할까요?", "같은 이름의 파일",
            ["취소", "파일명 변경", "덮어쓰기"], 0) switch { 1 => FreePath(name), 2 => path, _ => null };
    }

    internal static string Saved(string path) =>
        Path.GetDirectoryName(path) == Folder ? $"GyomutalkFiles 폴더에 저장했습니다 · {Path.GetFileName(path)}" : "파일을 저장했습니다 · " + path;

    internal static void OpenFolder()
    {
        Directory.CreateDirectory(Folder);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { Folder }, UseShellExecute = false })?.Dispose();
    }

    static Task Act(Window owner, Api? api, Func<Attachment?> file, Func<Func<Task>, Task> run, Action<string> report, Func<Window, Api, Attachment, Task<string?>> how) =>
        run(async () => { if (api is not null && file() is { } chosen && await how(owner, api, chosen) is { } path) report(Saved(path)); });

    // 모두 받기: every file that can still be received goes into GyomutalkFiles, one after another (a name already there is
    // asked about as for one file), and the folder opens on the last one.
    internal static Task ReceiveAll(Window owner, Api? api, IReadOnlyList<Attachment> files, Func<Func<Task>, Task> run, Action<string> report) =>
        run(async () =>
        {
            if (api is null) return; var saved = new List<string>();
            foreach (var file in files.Where(f => f.Available)) if (await ToFolder(owner, api, file, false) is { } path) saved.Add(path);
            if (saved.Count == 0) return;
            ShowInFolder(saved[^1]); report($"{saved.Count}개를 받았습니다 · {Folder}");
        });

    // A click on a received file.
    internal static Task Receive(Window owner, Api? api, Func<Attachment?> file, Func<Func<Task>, Task> run, Action<string> report) =>
        Act(owner, api, file, run, report, ToFolder);

    // Gives a received-file button its right-click menu once; the file is read when the menu is used.
    internal static void Wire(Button button, Window owner, Func<Api?> api, Func<Attachment?> file, Func<Func<Task>, Task> run, Action<string> report)
    {
        if (button.ContextMenu is not null) return;
        button.ContextMenu = Menu(() => Act(owner, api(), file, run, report, ToFolder), () => Act(owner, api(), file, run, report, SaveAs));
        button.ToolTip = "누르면 GyomutalkFiles 폴더에 받고 엽니다 · 오른쪽 클릭: 다른 이름으로 저장";
    }

    // The right-click menu of a received file: the folder (with its path), another place, and the folder itself.
    internal static ContextMenu Menu(Func<Task> toFolder, Func<Task> saveAs, Attachment? shown = null)
    {
        var menu = new ContextMenu();
        var into = new MenuItem();
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = "지정된 폴더에 다운로드" });
        var where = new TextBlock { Text = Folder, FontSize = 11, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 360, ToolTip = Folder };
        where.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        words.Children.Add(where); into.Header = words;
        System.Windows.Automation.AutomationProperties.SetName(into, "지정된 폴더에 다운로드 " + Folder);
        into.Click += async (_, _) => await toFolder();
        var other = new MenuItem { Header = "다른 이름으로 저장…" };
        other.Click += async (_, _) => await saveAs();
        var open = new MenuItem { Header = "받은 파일 폴더 열기" };
        open.Click += (_, _) => { if (shown is null) OpenFolder(); else ShowFile(shown); };
        menu.Items.Add(into); menu.Items.Add(other); menu.Items.Add(new Separator()); menu.Items.Add(open);
        return menu;
    }
}
