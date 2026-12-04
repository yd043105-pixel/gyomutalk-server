using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SchoolMessenger.Desktop;

// A window that holds something unfinished besides typed text (chosen files, ticked answers, drafted swaps).
interface IUnsaved { bool Unsaved { get; } }

// Esc closes a window of the teacher program, like pressing its X. What the teacher was writing is asked about first;
// the compose window keeps its own draft. The roster, the remote support window (Esc belongs to the other PC) and the
// administrator pages stay open.
static class EscClose
{
    // What a text box held when the teacher first stepped into it.
    static readonly ConditionalWeakTable<Control, string> began = new();
    internal static void Register()
    {
        EventManager.RegisterClassHandler(typeof(Window), Keyboard.PreviewKeyDownEvent, new KeyEventHandler(ClosePopup));
        EventManager.RegisterClassHandler(typeof(Window), Keyboard.KeyDownEvent, new KeyEventHandler(CloseWindow));
        EventManager.RegisterClassHandler(typeof(TextBoxBase), Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(Begin), true);
        EventManager.RegisterClassHandler(typeof(PasswordBox), Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(Begin), true);
    }
    static void Begin(object sender, KeyboardFocusChangedEventArgs e) { if (sender is Control box && !began.TryGetValue(box, out _)) began.Add(box, Written(box)); }
    static string Written(Control box) => box switch { TextBox text => text.Text, MessageEditor editor => editor.Text, PasswordBox password => password.Password, _ => "" };
    static bool Plain(KeyEventArgs e) => e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None;

    // An open drop-down, calendar or bubble closes first, and the window stays. A list under a text box closes itself.
    static void ClosePopup(object sender, KeyEventArgs e)
    {
        if (!Plain(e) || sender is not Window window || Excluded(window)) return;
        var open = Below<Popup>(window).Where(p => p.IsOpen).ToArray();
        if (open.Length == 0) return;
        foreach (var popup in open)
            if (popup.TemplatedParent is ComboBox combo) combo.IsDropDownOpen = false;
            else if (popup.TemplatedParent is DatePicker date) date.IsDropDownOpen = false;
            else popup.IsOpen = false;
        e.Handled = true;
    }
    static void CloseWindow(object sender, KeyEventArgs e)
    {
        if (!Plain(e) || e.IsRepeat || sender is not Window window || Excluded(window)) return;
        // A dialog with its own cancel button already answers Esc with it.
        if (PresentationSource.FromVisual(window) is { } source && AccessKeyManager.IsKeyRegistered(source, "\x1B")) return;
        e.Handled = true; Close(window);
    }
    internal static bool Excluded(Window window) => window is MainWindow or RemoteWindow or Toast or ServerManagementWindow or OfficeWindow { Administrative: true }
        || window.Owner is { } owner and not MainWindow && Excluded(owner);
    internal static bool HasUnsaved(Window window) => window is not ComposeWindow &&
        (window is IUnsaved { Unsaved: true } || Below<Control>(window).Any(c => c.IsVisible && began.TryGetValue(c, out var first) && !Search(c) && Written(c) != first));
    static bool Search(Control box) => System.Windows.Automation.AutomationProperties.GetName(box).Contains("검색", StringComparison.Ordinal) || box is TextBox { IsReadOnly: true };
    internal static Func<Window, bool>? Asking { get; set; }
    internal static void Close(Window window)
    {
        if (HasUnsaved(window) && !(Asking?.Invoke(window) ?? Notice.Show(window, "쓰던 내용이 있습니다. 닫으면 사라집니다.\n창을 닫을까요?", "창 닫기",
            MessageBoxButton.YesNo, defaultResult: MessageBoxResult.No) == MessageBoxResult.Yes)) return;
        window.Close();
    }
    internal static IEnumerable<T> Below<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) yield return found;
            foreach (var deeper in Below<T>(child)) yield return deeper;
        }
    }
}
