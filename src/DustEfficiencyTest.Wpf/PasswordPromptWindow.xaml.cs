using System.Windows;
using System.Windows.Input;
using MahApps.Metro.Controls;

namespace DustEfficiencyTest.Wpf;

/// <summary>
/// 系统设置等受保护操作的密码验证弹窗。
/// </summary>
public partial class PasswordPromptWindow : MetroWindow
{
    private readonly string _expectedPassword;

    public PasswordPromptWindow(string expectedPassword, string? message = null)
    {
        InitializeComponent();
        _expectedPassword = expectedPassword;
        if (!string.IsNullOrWhiteSpace(message))
        {
            MessageText.Text = message;
        }

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PasswordInput.Focus();
        Keyboard.Focus(PasswordInput);
    }

    private void OnPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        TryConfirm();
        e.Handled = true;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e) => TryConfirm();

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void TryConfirm()
    {
        if (string.Equals(PasswordInput.Password, _expectedPassword, StringComparison.Ordinal))
        {
            DialogResult = true;
            return;
        }

        ErrorMessage.Text = string.IsNullOrEmpty(PasswordInput.Password)
            ? "请输入密码。"
            : "密码错误，请重新输入。";
        ErrorMessage.Visibility = Visibility.Visible;
        PasswordInput.SelectAll();
        PasswordInput.Focus();
    }
}
