using System.Windows;

namespace NXModel;

public partial class WelcomeWindow : Window
{
    private readonly Func<Window, bool> _chooseInstall;

    internal WelcomeWindow(Func<Window, bool> chooseInstall)
    {
        _chooseInstall = chooseInstall;
        InitializeComponent();
    }

    private void ChooseInstallClicked(object sender, RoutedEventArgs e)
    {
        if (_chooseInstall(this)) DialogResult = true;
    }
}
