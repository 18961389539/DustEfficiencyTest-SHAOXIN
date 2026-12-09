namespace DustEfficiencyTest.Wpf.Services;

public interface IDialogService
{
    void ShowSettings(object dataContext);
    string? ShowSaveFileDialog(string title, string filter, string defaultFileName);
    void OpenFile(string filePath);
    void ShowInfo(string title, string message);
    void ShowError(string title, string message);
    bool Confirm(string title, string message);
}
