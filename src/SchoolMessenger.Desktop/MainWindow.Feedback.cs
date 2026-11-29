using System.Windows;

namespace SchoolMessenger.Desktop;

public partial class MainWindow
{
    // Error reports and requests go straight to the makers through the survey; the school server takes none.
    void OpenFeedback(object sender,RoutedEventArgs e)
    {
        var address=SchoolMessenger.Contracts.FeedbackSurvey.For(SchoolMessenger.Contracts.FeedbackSurvey.Windows,typeof(App).Assembly.GetName().Version?.ToString(3)??"");
        try{System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address){UseShellExecute=true})?.Dispose();StatusLabel.Text="인터넷 창에 오류 신고·개선 의견 설문을 열었습니다.";}
        catch(System.ComponentModel.Win32Exception){StatusLabel.Text="인터넷 창을 열지 못했습니다. 기본 브라우저가 정해져 있는지 확인하세요.";}
    }
}
