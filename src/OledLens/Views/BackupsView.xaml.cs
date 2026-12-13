using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using OledLens.Models;
using OledLens.ViewModels;

namespace OledLens.Views;

public partial class BackupsView : UserControl
{
    public BackupsView()
    {
        InitializeComponent();
    }

    private async void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not FrameworkElement { Tag: SettingsBackup backup }) return;

        var dialog = new SaveFileDialog
        {
            Title = "Export OledLens Profile",
            Filter = "OledLens JSON (*.json)|*.json",
            FileName = $"{backup.Id}.json"
        };

        if (dialog.ShowDialog() == true)
        {
            await vm.ExportBackupAsync(backup, dialog.FileName);
        }
    }

    private async void ImportBackup_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        var dialog = new OpenFileDialog
        {
            Title = "Import OledLens Profile",
            Filter = "OledLens JSON (*.json)|*.json"
        };

        if (dialog.ShowDialog() == true)
        {
            await vm.ImportBackupAsync(dialog.FileName);
        }
    }

    private void RefreshRegistry_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.RefreshRegistryEntries();
        }
    }
}
