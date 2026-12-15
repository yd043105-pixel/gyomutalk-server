namespace SchoolMessenger.Desktop;

public partial class ComposeWindow
{
    // The tools row is shared with the survey notice (FormattingBar).
    void InitializeEditor() => FormattingToolbar.Attach(BodyBox, why => Feedback.Text = why);
}
