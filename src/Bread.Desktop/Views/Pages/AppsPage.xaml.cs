using Avalonia.Controls;

namespace Bread.Desktop.Views.Pages;

/// <summary>
/// Apps page: first-party Bread apps with launch, open-folder and build actions. All state
/// and commands live in <see cref="ViewModels.AppsViewModel"/>.
/// </summary>
public partial class AppsPage : UserControl
{
    public AppsPage()
    {
        InitializeComponent();
    }
}
