using System.IO;
using System.Windows;
using System.Diagnostics;
using Microsoft.Win32;

namespace DustEfficiencyTest.Wpf.Services;

public sealed class WpfDialogService : IDialogService
{
    private readonly Func<HistoryWindow> _historyWindowFactory;
    private HistoryWindow? _historyWindow;

    public WpfDialogService(Func<HistoryWindow> historyWindowFactory)
    {
        _historyWindowFactory = historyWindowFactory;
    }

    public void ShowSettings(object dataContext)
    {
        var window = new SettingsWindow
        {
            Owner = Application.Current?.MainWindow,
            DataContext = dataContext
        };
        window.ShowDialog();
    }

    public bool PromptPassword(string title, string message, string expectedPassword)
    {
        var window = new PasswordPromptWindow(expectedPassword, message)
        {
            Title = title,
            Owner = Application.Current?.MainWindow
        };
        return window.ShowDialog() == true;
    }

    public void ShowHistoryData()
    {
        if (_historyWindow is not null && _historyWindow.IsLoaded)
        {
            _historyWindow.Activate();
            return;
        }

        var window = _historyWindowFactory();
        _historyWindow = window;
        window.Owner = Application.Current?.MainWindow;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_historyWindow, window))
            {
                _historyWindow = null;
            }
        };
        window.Show();
    }

    public string? ShowSaveFileDialog(string title, string filter, string defaultFileName)
    {
        var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = filter,
            FileName = defaultFileName,
            AddExtension = true
        };
        var defaultDirectory = Path.IsPathRooted(defaultFileName)
            ? Path.GetDirectoryName(defaultFileName)
            : DustEfficiencyTest.Core.Models.ReportOutputDefaults.DefaultDirectory;
        if (!string.IsNullOrWhiteSpace(defaultDirectory) && Directory.Exists(defaultDirectory))
        {
            dialog.InitialDirectory = defaultDirectory;
        }

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? ShowOpenFileDialog(string title, string filter)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true,
            Multiselect = false
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? ShowFolderBrowserDialog(string title, string? initialDirectory = null)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            Multiselect = false
        };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public void OpenFile(string filePath) =>
        Process.Start(new ProcessStartInfo
        {
            FileName = filePath,
            UseShellExecute = true
        });

    public void ShowInfo(string title, string message) =>
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    public void ShowError(string title, string message) =>
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);

    public bool Confirm(string title, string message) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
}
