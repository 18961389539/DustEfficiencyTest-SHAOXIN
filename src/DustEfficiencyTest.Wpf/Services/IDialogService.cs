namespace DustEfficiencyTest.Wpf.Services;

public interface IDialogService
{
    void ShowSettings(object dataContext);
    /// <summary>弹出密码输入框；输入与 expectedPassword 一致时返回 true，取消或密码错误返回 false。</summary>
    bool PromptPassword(string title, string message, string expectedPassword);
    void ShowHistoryData();
    string? ShowSaveFileDialog(string title, string filter, string defaultFileName);
    string? ShowOpenFileDialog(string title, string filter);
    string? ShowFolderBrowserDialog(string title, string? initialDirectory = null);
    void OpenFile(string filePath);
    void ShowInfo(string title, string message);
    void ShowError(string title, string message);
    bool Confirm(string title, string message);
}
