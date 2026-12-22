using System.Windows;

namespace AmperDock.App;

/// <summary>"There's an update": a new version has downloaded. Update closes AmperDock and reopens it on the new version.</summary>
public partial class UpdateReadyWindow : Window
{
    /// <summary>True when the person clicked Update.</summary>
    public bool UpdateChosen { get; private set; }

    public UpdateReadyWindow(string version, string? notes)
    {
        InitializeComponent();
        TitleText.Text = $"AmperDock {version} is ready";
        if (notes is not null)
        {
            NotesText.Text = notes;
            NotesPanel.Visibility = Visibility.Visible;
        }
    }

    private void OnUpdate(object sender, RoutedEventArgs e)
    {
        UpdateChosen = true;
        Close();
    }

    private void OnLater(object sender, RoutedEventArgs e) => Close();
}
