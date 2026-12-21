using System.Windows;
namespace ElevenPorts.UI;

public partial class Ask : Window
{
    Ask(Window? owner, string head, string body)
    {
        InitializeComponent(); Icon = Tray.WindowIcon();
        if (owner is { IsVisible: true }) Owner = owner; else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Head.Text = head; Body.Text = body.Trim(); Body.Visibility = Body.Text == "" ? Visibility.Collapsed : Visibility.Visible;
    }
    void Yes_Click(object s, RoutedEventArgs e) => DialogResult = true;

    /// <summary>Enter means Cancel here, because the other button often stops something.</summary>
    public static bool Confirm(Window? owner, string head, string body, string yes) { var a = new Ask(owner, head, body); a.Yes.Content = yes; return a.ShowDialog() == true; }
    public static void Tell(Window? owner, string head, string body) { var a = new Ask(owner, head, body); a.Yes.Visibility = Visibility.Collapsed; a.No.Content = "Close"; a.ShowDialog(); }
}
