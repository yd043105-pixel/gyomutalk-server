using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

// The row of formatting tools over a message editor: font, size, bold, italic, underline, strike, colour, highlight, table
// and clear. The message window and the survey notice use this one row, so both look and work the same.
public sealed class FormattingBar : WrapPanel
{
    readonly ComboBox fontChoice = new() { Width = 124, FontSize = 12, ToolTip = "이 컴퓨터에 설치된 글꼴", Margin = new Thickness(0, 0, 4, 0) };
    readonly ComboBox sizeChoice = new() { Width = 60, FontSize = 12, ToolTip = "글자 크기 · pt", Margin = new Thickness(0, 0, 8, 0) };
    readonly ComboBox colorChoice = new() { MinWidth = 92, FontSize = 12, ToolTip = "글자 색", Margin = new Thickness(0, 0, 4, 0) };
    readonly ComboBox highlightChoice = new() { MinWidth = 92, FontSize = 12, ToolTip = "배경 강조", Margin = new Thickness(0, 0, 4, 0) };
    public Button TableButton { get; }
    MessageEditor? editor;
    bool updating;
    sealed record InkChoice(string Label, string? Value);
    public FormattingBar()
    {
        Children.Add(fontChoice); Children.Add(sizeChoice);
        Tool("B", "굵게 · Ctrl+B", () => EditingCommands.ToggleBold.Execute(null, editor), b => b.FontWeight = FontWeights.Bold);
        Tool("I", "기울임 · Ctrl+I", () => EditingCommands.ToggleItalic.Execute(null, editor), b => b.FontStyle = FontStyles.Italic);
        Tool("U", "밑줄 · Ctrl+U", () => EditingCommands.ToggleUnderline.Execute(null, editor));
        Tool("S", "취소선", Strike, b => b.Margin = new Thickness(0, 0, 8, 0));
        Children.Add(colorChoice); Children.Add(highlightChoice);
        TableButton = Tool("표", "빈 표 넣기 · 한글이나 엑셀에서 복사한 표는 Ctrl+V로 넣습니다", () => { if (editor is { IsEnabled: true }) MessageTables.Picker(TableButton!, editor.InsertTable).IsOpen = true; }, b => b.FontSize = 12, focus: false);
        System.Windows.Automation.AutomationProperties.SetName(TableButton, "표 넣기");
        Tool("지우기", "선택한 글자의 서식 지우기", () => editor!.Selection.ClearAllProperties(), b => b.FontSize = 12);
        updating = true;
        fontChoice.ItemsSource = Fonts.SystemFontFamilies.Select(f => f.Source).Where(MessageFormatRules.FontAllowed).Distinct().Order().ToArray();
        fontChoice.SelectedItem = "Malgun Gothic";
        sizeChoice.ItemsSource = new double[] { 8, 9, 10, 11, 12, 14, 16, 18, 20, 24, 28, 32, 36, 48, 72 }; sizeChoice.SelectedItem = 12d;
        colorChoice.DisplayMemberPath = highlightChoice.DisplayMemberPath = "Label";
        colorChoice.ItemsSource = new[] { new InkChoice("글자 색", "#0F1B2D"), new InkChoice("빨강", "#BA3434"), new InkChoice("파랑", "#245BC6"), new InkChoice("초록", "#17745D"), new InkChoice("보라", "#7050B0") };
        highlightChoice.ItemsSource = new[] { new InkChoice("강조 없음", null), new InkChoice("노랑", "#FFF09A"), new InkChoice("연두", "#D8F1C1"), new InkChoice("분홍", "#FFD9E3"), new InkChoice("하늘", "#D7EAFE") };
        colorChoice.SelectedIndex = highlightChoice.SelectedIndex = 0;
        updating = false;
        fontChoice.SelectionChanged += (_, _) => { if (fontChoice.SelectedItem is string font) Apply(TextElement.FontFamilyProperty, new FontFamily(font)); };
        sizeChoice.SelectionChanged += (_, _) => { if (sizeChoice.SelectedItem is double size) Apply(TextElement.FontSizeProperty, size * 96 / 72); };
        colorChoice.SelectionChanged += (_, _) => { if (colorChoice.SelectedItem is InkChoice { Value: { } color }) Apply(TextElement.ForegroundProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString(color))); };
        highlightChoice.SelectionChanged += (_, _) => { if (highlightChoice.SelectedItem is InkChoice color) Apply(TextElement.BackgroundProperty, color.Value is null ? Brushes.Transparent : new SolidColorBrush((Color)ColorConverter.ConvertFromString(color.Value))); };
    }
    // The editor this row works on; refused tells the window why something could not be pasted.
    public void Attach(MessageEditor target, Action<string>? refused = null)
    {
        editor = target;
        if (refused is not null) target.Refused += refused;
        target.SelectionChanged += (_, _) =>
        {
            updating = true;
            try
            {
                if (target.Selection.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily font) fontChoice.SelectedItem = font.Source;
                if (target.Selection.GetPropertyValue(TextElement.FontSizeProperty) is double size) sizeChoice.SelectedItem = Math.Round(size * 72 / 96, 1);
            }
            finally { updating = false; }
        };
    }
    Button Tool(string text, string tip, Action act, Action<Button>? look = null, bool focus = true)
    {
        var button = new Button { Content = text, ToolTip = tip, Focusable = false };
        button.SetResourceReference(StyleProperty, "FormatButton");
        look?.Invoke(button);
        button.Click += (_, _) => { if (editor is null) return; if (focus) editor.Focus(); act(); if (focus) editor.Focus(); };
        Children.Add(button); return button;
    }
    void Apply(DependencyProperty property, object value)
    { if (updating || editor is not { IsEnabled: true }) return; editor.Selection.ApplyPropertyValue(property, value); editor.Focus(); }
    void Strike()
    {
        var old = editor!.Selection.GetPropertyValue(Inline.TextDecorationsProperty) as TextDecorationCollection;
        var decorations = old?.Clone() ?? new TextDecorationCollection();
        if (decorations.Any(d => d.Location == TextDecorationLocation.Strikethrough))
            foreach (var item in decorations.Where(d => d.Location == TextDecorationLocation.Strikethrough).ToArray()) decorations.Remove(item);
        else decorations.Add(TextDecorations.Strikethrough[0]);
        Apply(Inline.TextDecorationsProperty, decorations);
    }
}
