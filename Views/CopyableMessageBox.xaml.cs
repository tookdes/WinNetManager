using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace WinNetManager.Views;

public partial class CopyableMessageBox : Window
{
    public CopyableMessageBox(string message, string title, MessageBoxImage icon)
    {
        InitializeComponent();
        Title = title;
        TxtContent.Text = message;
        ConfigureIcon(icon);
    }

    private void ConfigureIcon(MessageBoxImage icon)
    {
        switch (icon)
        {
            case MessageBoxImage.Error:
                // Circle with X
                IconPath.Data = Geometry.Parse("M12,2C17.53,2 22,6.47 22,12C22,17.53 17.53,22 12,22C6.47,22 2,17.53 2,12C2,6.47 6.47,2 12,2M15.59,7L12,10.59L8.41,7L7,8.41L10.59,12L7,15.59L8.41,17L12,13.41L15.59,17L17,15.59L13.41,12L17,8.41L15.59,7Z");
                IconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "DangerBrush");
                break;
            case MessageBoxImage.Warning:
                // Alert triangle
                IconPath.Data = Geometry.Parse("M12,2L1,21H23M12,6L19.53,19H4.47M11,10V14H13V10M11,16V18H13V16");
                IconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "WarningTextBrush");
                break;
            case MessageBoxImage.Question:
                // Help question
                IconPath.Data = Geometry.Parse("M12,2A10,10 0 0,0 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2M12,20A8,8 0 0,1 4,12A8,8 0 0,1 12,4A8,8 0 0,1 20,12A8,8 0 0,1 12,20M11,16H13V18H11V16M12,6A3.5,3.5 0 0,0 8.5,9.5H10.5A1.5,1.5 0 0,1 12,8A1.5,1.5 0 0,1 13.5,9.5C13.5,10.5 12.8,11.08 12.2,11.58C11.57,12.08 11,12.71 11,14H13C13,13.1 13.5,12.65 14.1,12.2C14.8,11.7 15.5,11.03 15.5,9.5A3.5,3.5 0 0,0 12,6Z");
                IconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "InfoBrush");
                break;
            default:
                // Info circle
                IconPath.Data = Geometry.Parse("M12,2A10,10 0 0,1 22,12A10,10 0 0,1 12,22A10,10 0 0,1 2,12A10,10 0 0,1 12,2M12,4A8,8 0 0,0 4,12A8,8 0 0,0 12,20A8,8 0 0,0 20,12A8,8 0 0,0 12,4M11,16.5L11,11H13V16.5H11M12,9A1.25,1.25 0 0,0 13.25,7.75A1.25,1.25 0 0,0 12,6.5A1.25,1.25 0 0,0 10.75,7.75A1.25,1.25 0 0,0 12,9Z");
                IconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "InfoBrush");
                break;
        }
    }

    private void BtnCopy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(TxtContent.Text); } catch { }
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
    }

    /// <summary>
    /// Shows a copyable message box. Text content can be selected and copied.
    /// </summary>
    public static void Show(string message, string title = "提示",
        MessageBoxImage icon = MessageBoxImage.Information, Window? owner = null)
    {
        var dlg = new CopyableMessageBox(message, title, icon) { Owner = owner };
        dlg.ShowDialog();
    }
}
