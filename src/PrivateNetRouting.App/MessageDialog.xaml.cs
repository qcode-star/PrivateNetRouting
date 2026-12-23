using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using PrivateNetRouting.App.Localization;

namespace PrivateNetRouting.App;

/// <summary>
/// The application's own message box: the questions and warnings in the look and the language of
/// the windows (the system box follows the Windows theme and language). It keeps the contract of
/// <see cref="MessageBox"/>: Enter is Yes/OK, Esc and the close button are No, Ctrl+C copies the text.
/// </summary>
public partial class MessageDialog : Window
{
    private MessageDialog(string text, string title, MessageBoxButton buttons, MessageBoxImage kind)
    {
        InitializeComponent();
        Icon = AppIcons.WindowIcon;
        WindowTheme.UseDarkTitleBar(this);
        Title = title;
        MessageText.Text = text;
        AutomationProperties.SetHelpText(this, text); // a screen reader announces it with the window
        var (sign, brush) = kind switch
        {
            MessageBoxImage.Error => ("×", Theme.Bad),
            MessageBoxImage.Warning => ("!", Theme.Warn),
            MessageBoxImage.Question => ("?", Theme.TextSecondary),
            _ => ("i", Theme.TextSecondary),
        };
        KindSign.Text = sign;
        KindSign.Foreground = KindRing.Stroke = brush;

        var asks = buttons == MessageBoxButton.YesNo;
        BtnYes.Content = Loc.S(asks ? "Dialog.Yes" : "Dialog.Ok");
        BtnYes.IsDefault = true;
        BtnYes.IsCancel = !asks;
        BtnNo.Content = Loc.S("Dialog.No");
        BtnNo.Visibility = asks ? Visibility.Visible : Visibility.Collapsed;
        BtnNo.IsCancel = asks;
        Loaded += (_, _) =>
        {
            Activate();
            BtnYes.Focus();
        };
    }

    /// <summary>
    /// Shows the message and waits for the answer. An owner that is not on screen (none yet, hidden
    /// in the tray, minimized) would hide the dialog with it: such a dialog stands on its own, on top.
    /// </summary>
    public static MessageBoxResult Show(
        Window? owner, string text, string title, MessageBoxButton buttons, MessageBoxImage kind)
    {
        MessageDialog dialog;
        try
        {
            dialog = new MessageDialog(text, title, buttons, kind);
        }
        catch (Exception)
        {
            // a failure of the interface itself must still be able to say so
            return MessageBox.Show(text, title, buttons, kind);
        }

        if (owner is { IsVisible: true } && owner.WindowState != WindowState.Minimized)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            dialog.ShowInTaskbar = false;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
        }

        var accepted = dialog.ShowDialog() == true;
        return buttons == MessageBoxButton.YesNo
            ? accepted ? MessageBoxResult.Yes : MessageBoxResult.No
            : MessageBoxResult.OK;
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCopy(object sender, ExecutedRoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(MessageText.Text);
        }
        catch (ExternalException)
        {
            // another process holds the clipboard: the next Ctrl+C will do
        }
    }
}
