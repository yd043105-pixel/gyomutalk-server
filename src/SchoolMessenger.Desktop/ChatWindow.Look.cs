using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace SchoolMessenger.Desktop;

// A room window can float over other work: always on top, and see-through from 100% down to 40%.
// Both are kept on this PC and apply to every room window at once. The chat list window stays as it is.
public partial class ChatWindow
{
    [DllImport("user32.dll")] static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(nint window, int index, int value);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    const int ExStyle = -20, Layered = 0x80000, StyleChanging = 0x7C; const uint UseAlpha = 2;
    delegate nint Subclass(nint window, int message, nint which, nint data, nint id, nint reference);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint window, Subclass procedure, nint id, nint reference);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint window, Subclass procedure, nint id);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint window, int message, nint which, nint data);
    Subclass? keepLayered;
    // WPF takes the see-through style off a window it did not create see-through. This runs around WPF's own handling
    // and puts it back afterwards, while a see-through look is chosen.
    nint KeepLayered(nint window, int message, nint which, nint data, nint id, nint reference)
    {
        var result = DefSubclassProc(window, message, which, data);
        if (message == StyleChanging && which == ExStyle && single && main.ChatOpacity < 1) Marshal.WriteInt32(data, 4, Marshal.ReadInt32(data, 4) | Layered);
        return result;
    }
    public const double LeastOpacity = 0.4;
    static readonly int[] LookSteps = [100, 90, 80, 70, 60, 50, 40];

    internal void ApplyLook()
    {
        Topmost = single && main.ChatTopmost;
        TopmostIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, Topmost ? "Blue" : "Muted");
        Mark(TopmostButton, Topmost);
        TopmostButton.ToolTip = Topmost ? "항상 위에 두기 켜짐 · 누르면 끕니다" : "항상 위에 두기";
        System.Windows.Automation.AutomationProperties.SetName(TopmostButton, Topmost ? "항상 위에 두기 끄기" : "항상 위에 두기");
        var opacity = single ? Math.Clamp(main.ChatOpacity, LeastOpacity, 1) : 1;
        LookIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, opacity < 1 ? "Blue" : "Muted");
        Mark(LookButton, opacity < 1);
        LookButton.ToolTip = $"창 투명도 {Math.Round(opacity * 100)}%";
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        if (keepLayered is null && single)
        {
            keepLayered = KeepLayered; SetWindowSubclass(handle, keepLayered, 1, 0);
            Closed += (_, _) => RemoveWindowSubclass(handle, keepLayered, 1);
        }
        // A layered window with one alpha for the whole window: the WPF window itself keeps its normal frame and drawing.
        var style = GetWindowLong(handle, ExStyle);
        if (opacity >= 1 && (style & Layered) == 0) return;
        if ((style & Layered) == 0) SetWindowLong(handle, ExStyle, style | Layered);
        SetLayeredWindowAttributes(handle, 0, (byte)Math.Round(opacity * 255), UseAlpha);
    }
    // "Transparent" is no theme colour: asked for by that name the button had no background and only its drawn lines took a click.
    static void Mark(Button button, bool on) { if (on) button.SetResourceReference(BackgroundProperty, "Pale"); else button.Background = System.Windows.Media.Brushes.Transparent; }
    static void ApplyLookEverywhere(MainWindow main)
    {
        foreach (var window in main.SessionWindows.OfType<ChatWindow>()) window.ApplyLook();
    }
    void ToggleTopmost(object sender, RoutedEventArgs e)
    {
        main.ChatTopmost = !main.ChatTopmost; ApplyLookEverywhere(main); Keep();
        Feedback.Text = main.ChatTopmost ? "대화방 창을 다른 창보다 항상 위에 둡니다." : "항상 위에 두기를 껐습니다.";
    }
    void ShowLook(object sender, RoutedEventArgs e)
    {
        LookChoices.Children.Clear();
        var now = (int)Math.Round(Math.Clamp(main.ChatOpacity, LeastOpacity, 1) * 100);
        foreach (var step in LookSteps)
        {
            var on = step == now;
            var chip = new Button { Content = step + "%", Margin = new Thickness(0, 0, 6, 6), MinWidth = 48 };
            chip.SetResourceReference(StyleProperty, "FilterButton");
            chip.SetResourceReference(BackgroundProperty, on ? "Blue" : "Surface"); chip.SetResourceReference(BorderBrushProperty, on ? "Blue" : "Line"); chip.SetResourceReference(ForegroundProperty, on ? "OnAccent" : "Muted");
            System.Windows.Automation.AutomationProperties.SetName(chip, $"투명도 {step}%");
            chip.Click += (_, _) => { SetOpacity(step / 100.0); ShowLook(sender, e); };
            LookChoices.Children.Add(chip);
        }
        LookPopup.IsOpen = true;
    }
    internal void SetOpacity(double opacity)
    {
        main.ChatOpacity = Math.Clamp(opacity, LeastOpacity, 1); ApplyLookEverywhere(main); Keep();
    }
    void Keep()
    {
        try { main.SavePreferences(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Feedback.Text = "설정을 이 PC에 저장하지 못했습니다. 다음에 열면 처음 설정으로 돌아갑니다."; }
    }
    // The check: both choices reach the window and the preferences file, then go back to how they were.
    internal void VerifyLook()
    {
        var (opacity, topmost) = (main.ChatOpacity, main.ChatTopmost);
        try
        {
            foreach (var (top, seen) in new[] { (false, 1.0), (true, 0.7) })
            {
                main.ChatTopmost = top; SetOpacity(seen); UpdateLayout();
                foreach (var button in new[] { BellButton, TopmostButton, LookButton })
                    foreach (var at in new[] { new Point(3, 3), new Point(button.ActualWidth - 3, button.ActualHeight - 3) })
                        if (button.ActualWidth < 32 || button.ActualHeight < 32 || button.InputHitTest(at) is null) throw new InvalidOperationException($"{button.Name}의 가장자리가 눌리지 않음 (켜짐 {top})");
            }
            main.ChatTopmost = false; SetOpacity(0.7); ToggleTopmost(this, new RoutedEventArgs());
            var handle = new WindowInteropHelper(this).Handle;
            if (!Topmost) throw new InvalidOperationException("채팅 창 항상 위가 창에 적용되지 않음");
            if ((GetWindowLong(handle, ExStyle) & Layered) == 0) throw new InvalidOperationException($"채팅 창 투명도가 창에 적용되지 않음 ({handle}, {GetWindowLong(handle, ExStyle):X}, {main.ChatOpacity}, {single})");
            var saved = System.Text.Json.JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(main.LocalDirectory, "preferences.json")))!;
            if (Math.Abs(saved.ChatOpacity - 0.7) > 0.001 || !saved.ChatTopmost) throw new InvalidOperationException("채팅 창 투명도·항상 위 저장 실패");
        }
        finally { main.ChatTopmost = topmost; SetOpacity(opacity); Feedback.Text = ""; }
    }
}
