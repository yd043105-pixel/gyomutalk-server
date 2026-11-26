using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace SchoolMessenger.Desktop;

public static class Appearance
{
    // Roof is the light color of the roof in the 교무톡 mark, which takes the chosen color with the rest of the screen.
    public sealed record Palette(string Id, string Name, string Accent, string Dark, string Tint, string Roof);
    public static readonly Palette[] Palettes =
    [
        new("blue", "맑은 청", "#2463EB", "#0F1B2D", "#E8F0FE", "#A9D9EC"),
        new("green", "숲 그린", "#17745D", "#193D35", "#E3F1EB", "#A2C7BE"),
        new("lavender", "라벤더", "#7050B0", "#34294C", "#EEE8F7", "#C6B9DF"),
        new("rose", "로즈", "#AD4865", "#4D2935", "#F7E7ED", "#DEB6C1"),
        new("slate", "슬레이트", "#506277", "#253341", "#E9EDF2", "#B9C0C9")
    ];
    public static string Selected { get; private set; } = "blue";
    public static bool Glass { get; private set; } = true;
    public static void Apply(string? id, bool glass)
    {
        var palette = Palettes.FirstOrDefault(p => p.Id == id) ?? Palettes[0];
        Selected = palette.Id; Glass = glass;
        var resources = System.Windows.Application.Current.Resources;
        Color ColorOf(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        void Brush(string key, string hex) => resources[key] = new SolidColorBrush(ColorOf(hex));
        Brush("Blue", palette.Accent); Brush("Navy", palette.Dark); Brush("Pale", palette.Tint);
        Brush("Ink", "#0F1B2D"); Brush("Muted", "#5B6B80"); Brush("Line", "#E3E8EF");
        Brush("Soft", "#F4F7FB"); Brush("Surface", "#FFFFFF");
        Brush("Glass", glass ? "#ECFFFFFF" : "#FFFFFF");
        Brush("GlassLine", glass ? "#FFFFFFFF" : "#E3E8EF"); Brush("OnAccent", "#FFFFFF");
        Brush("MessageSectionTint",palette.Tint);Brush("SchoolSectionTint","#E3F1EB");
        resources["Canvas"] = new SolidColorBrush(ColorOf("#F4F7FB"));
        Branding.Tint(resources, ColorOf(palette.Accent), ColorOf(palette.Roof));
        if (SystemParameters.HighContrast)
        {
            foreach (var key in new[] { "Surface", "Glass", "Canvas", "Soft", "Pale", "MessageSectionTint", "SchoolSectionTint" }) resources[key] = SystemColors.WindowBrush;
            foreach (var key in new[] { "Ink", "Muted", "Navy" }) resources[key] = SystemColors.WindowTextBrush;
            resources["Blue"] = SystemColors.HighlightBrush;
            resources["OnAccent"] = SystemColors.HighlightTextBrush;
            resources["Line"] = resources["GlassLine"] = SystemColors.WindowTextBrush;
            // Times kept out of trades: the system's control colour, which its text colour always reads on.
            resources["FixedTint"] = SystemColors.ControlBrush;
        }
    }
}

public sealed class AppearanceWindow : Window
{
    public AppearanceWindow(MainWindow main)
    {
        Owner = main; Title = "화면 · 조직도 · 자리비움 설정"; Width = 390; Height = Math.Min(680,SystemParameters.WorkArea.Height-24);
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)FindResource("SchoolWindow");
        var stack = new StackPanel { Margin = new Thickness(24) }; Content = new ScrollViewer{Content=stack};
        stack.Children.Add(new TextBlock { Text = "나에게 편안한 교무실", FontSize = 22, FontWeight = FontWeights.Bold });
        stack.Children.Add(new TextBlock { Text = "열려 있는 창에도 바로 적용됩니다.", Margin = new Thickness(0, 8, 0, 20) });
        var choices = new ComboBox { ItemsSource = Appearance.Palettes.Select(p => p.Name).ToArray(), SelectedIndex = Array.FindIndex(Appearance.Palettes, p => p.Id == Appearance.Selected) };
        AutomationProperties.SetName(choices, "메신저 색상 테마"); stack.Children.Add(choices);
        var preview = new Border { CornerRadius = new CornerRadius(16), Margin = new Thickness(0, 18, 0, 18), Padding = new Thickness(18), BorderThickness = new Thickness(1) };
        preview.SetResourceReference(Border.BackgroundProperty, "Glass"); preview.SetResourceReference(Border.BorderBrushProperty, "GlassLine");
        var content = new StackPanel(); preview.Child = content;
        var heading = new TextBlock { Text = "오늘의 교무실", FontSize = 16, FontWeight = FontWeights.Bold };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Blue"); content.Children.Add(heading);
        content.Children.Add(new TextBlock { Text = "읽기 편한 글자와 은은한 색감", Margin = new Thickness(0, 8, 0, 14) });
        content.Children.Add(new Button { Content = "색상 미리보기", Style = (Style)FindResource("PrimaryButton"), IsHitTestVisible = false, Focusable = false }); stack.Children.Add(preview);
        var glass = new CheckBox { Content = "유리 느낌의 배경과 반투명 카드", IsChecked = Appearance.Glass };
        stack.Children.Add(glass);
        stack.Children.Add(new TextBlock { Text = "고대비 모드에서는 Windows의 화면 색상을 사용합니다.", FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 16) });
        stack.Children.Add(new TextBlock{Text="자동 자리비움",FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,8,0,8)});
        var minutes=new[]{2,5,10,15,30};var away=new ComboBox{ItemsSource=minutes.Select(m=>m+"분 동안 입력이 없을 때").ToArray(),SelectedIndex=Array.IndexOf(minutes,main.AutomaticAwayMinutes)};
        AutomationProperties.SetName(away,"자동 자리비움 시간");stack.Children.Add(away);
        stack.Children.Add(new TextBlock{Text="키보드·마우스 입력 기준입니다. 입력하면 온라인으로 복귀하며 Windows를 잠그면 즉시 자리비움으로 표시합니다.",FontSize=11,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,16)});
        away.SelectionChanged+=(_,_)=>{if(away.SelectedIndex<0)return;main.SetAutomaticAway(minutes[away.SelectedIndex]);Change();};
        stack.Children.Add(new TextBlock{Text="조직도 보기",FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,8,0,8)});
        var roster=new ComboBox{ItemsSource=new[]{"크게 · 사진과 직책을 두 줄로","작게 · 한 줄에 이름과 부서"},SelectedIndex=main.CompactRoster?1:0};
        AutomationProperties.SetName(roster,"조직도 보기");stack.Children.Add(roster);
        stack.Children.Add(new TextBlock{Text="작게 보면 한 화면에 두 배 가까이 보여 원하는 부서를 덜 내려서 찾습니다.",FontSize=11,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,16)});
        roster.SelectionChanged+=(_,_)=>{if(roster.SelectedIndex<0)return;main.SetCompactRoster(roster.SelectedIndex==1);Change();};
        void Change() { Appearance.Apply(Appearance.Palettes[choices.SelectedIndex].Id, glass.IsChecked == true); main.RefreshAppearance(); try { main.SavePreferences(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Notice.Show(this, "화면은 변경했지만 설정을 저장하지 못했습니다. 저장 공간과 폴더 권한을 확인하세요.", "화면 설정"); } }
        choices.SelectionChanged += (_, _) => Change(); glass.Checked += (_, _) => Change(); glass.Unchecked += (_, _) => Change();
        var done = new Button { Content = "완료", Style = (Style)FindResource("PrimaryButton") }; done.Click += (_, _) => Close(); stack.Children.Add(done);
    }
}
