using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using OledLens.ViewModels;

namespace OledLens.Views;

public partial class GuidedWizardView : UserControl
{
    public GuidedWizardView()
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

    private async void BrowseCurrentConfigPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not CameraOptimizerViewModel vm) return;

        var dialog = new OpenFileDialog
        {
            Title = "Select iPhone Photo for Active Config",
            Filter = "Images (*.jpg;*.jpeg;*.png;*.heic)|*.jpg;*.jpeg;*.png;*.heic|All files (*.*)|*.*",
            Multiselect = true
        };

        if (dialog.ShowDialog() == true && dialog.FileNames.Length > 0)
        {
            await vm.ImportPhotoForCurrentConfigAsync(dialog.FileNames);
        }
    }

    private void SelectWatchFolder_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not CameraOptimizerViewModel vm) return;

        var dialog = new OpenFolderDialog
        {
            Title = "Choose Auto-Import Folder (e.g. iCloud Photos or AirDrop/USB Drop Folder)"
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            vm.SetWatchFolder(dialog.FolderName);
        }
    }
}
