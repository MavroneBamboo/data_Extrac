using System.Windows;

namespace AcceptanceFormExtractor;

public partial class LearningStatusWindow : Window
{
    public bool RetryRequested { get; private set; }

    public LearningStatusWindow(int confirmed, int completed, int waiting, int failed, string explanation)
    {
        InitializeComponent();
        ConfirmedCount.Text = confirmed.ToString("N0");
        CompletedCount.Text = completed.ToString("N0");
        WaitingCount.Text = waiting.ToString("N0");
        FailedCount.Text = failed.ToString("N0");
        ExplanationText.Text = explanation;
        RetryButton.IsEnabled = failed > 0;
        if (failed == 0)
            RetryButton.Content = "No checks to retry";
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (!RetryButton.IsEnabled) return;
        RetryRequested = true;
        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
