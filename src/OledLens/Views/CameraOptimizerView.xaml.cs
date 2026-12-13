using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using OledLens.ViewModels;

namespace OledLens.Views;

public partial class CameraOptimizerView : UserControl
{
    public CameraOptimizerView()
    {
        InitializeComponent();
    }

    private async void BrowsePhotos_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not CameraOptimizerViewModel vm) return;

        var dialog = new OpenFileDialog
        {
            Title = "Select iPhone or Camera Photos of Monitor Text",
            Filter = "Images (*.jpg;*.jpeg;*.png;*.heic)|*.jpg;*.jpeg;*.png;*.heic|All files (*.*)|*.*",
            Multiselect = true
        };

        if (dialog.ShowDialog() == true && dialog.FileNames.Length > 0)
        {
            await vm.ImportLocalFilesAsync(dialog.FileNames);
        }
    }

    private void SelectWatchFolder_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not CameraOptimizerViewModel vm) return;

        var dialog = new OpenFolderDialog
        {
            Title = "Choose Auto-Import Folder for iPhone Photos"
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            vm.SetWatchFolder(dialog.FolderName);
        }
    }
}
