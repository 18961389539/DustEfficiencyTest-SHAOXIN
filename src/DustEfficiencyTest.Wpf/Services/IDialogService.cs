namespace DustEfficiencyTest.Wpf.Services;

public interface IDialogService
{
    void ShowSettings(object dataContext);
    void ShowHistoryData();
    string? ShowSaveFileDialog(string title, string filter, string defaultFileName);
    string? ShowOpenFileDialog(string title, string filter);
    string? ShowFolderBrowserDialog(string title, string? initialDirectory = null);
    void OpenFile(string filePath);
    void ShowInfo(string title, string message);
    void ShowError(string title, string message);
    bool Confirm(string title, string message);
}
