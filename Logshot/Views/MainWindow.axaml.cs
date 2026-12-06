using Avalonia.Controls;
using Logshot.ViewModels;

namespace Logshot.Views;

public partial class MainWindow : Window
{
    private bool _isClosingConfirmed;
    private bool _isShuttingDown;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (_isClosingConfirmed || e.IsProgrammatic)
            return;

        // Cancel the initial close synchronously so Avalonia doesn't tear down mid-await
        e.Cancel = true;

        // Ignore repeated clicks on the X button while shutdown sync is already running
        if (_isShuttingDown)
            return;

        _isShuttingDown = true;

        try
        {
            // Commit any currently focused TextBox before flushing
            FocusManager?.Focus(null);

            if (DataContext is MainViewModel vm)
            {
                await vm.PrepareForShutdownAsync();
            }
        }
        finally
        {
            _isClosingConfirmed = true;
            Close();
        }
    }
}