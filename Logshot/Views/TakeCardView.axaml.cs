using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Logshot.ViewModels;

namespace Logshot.Views;

public partial class TakeCardView : UserControl
{
    public TakeCardView()
    {
        InitializeComponent();
    }

    private void DeleteTake_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is TakeViewModel takeVm)
        {
            // Traverse up the visual/logical tree to find the DayViewModel
            Control? curr = this;
            while (curr != null)
            {
                if (curr is UserControl uc && uc.DataContext is DayViewModel dayVm)
                {
                    if (dayVm.PromptDeleteTakeCommand.CanExecute(takeVm))
                    {
                        dayVm.PromptDeleteTakeCommand.Execute(takeVm);
                    }
                    break;
                }
                curr = curr.Parent as Control ?? curr.GetVisualParent() as Control;
            }
        }
    }

    private void CloseFlyout_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (btn.Tag is Flyout flyout)
                {
                    flyout.Hide();
                }
                else
                {
                    var flyoutPresenter = btn.FindAncestorOfType<FlyoutPresenter>();
                    if (flyoutPresenter?.Parent is Popup popupCtrl)
                    {
                        popupCtrl.IsOpen = false;
                    }
                }
            });
        }
    }

    private async void CameraRoll_LostFocus(object? sender, Avalonia.Input.FocusChangedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            bool toggledNoRoll = false;
            var text = textBox.Text?.Trim();
            if (text == "---" || text == "----")
            {
                if (textBox.DataContext is TakeViewModel takeVm)
                {
                    // This handles CAM A and CAM B
                    string camLabel = textBox.Tag?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(camLabel))
                    {
                        await takeVm.ToggleCameraNoRollCommand.ExecuteAsync(camLabel);
                        toggledNoRoll = true;
                    }
                }
                else if (textBox.DataContext is CameraRollCell extraCell)
                {
                    // This handles dynamically added Extra Cameras
                    await extraCell.ToggleNoRollCommand.ExecuteAsync(null);
                    toggledNoRoll = true;
                }
            }

            if (!toggledNoRoll)
            {
                if (textBox.DataContext is TakeViewModel vm)
                {
                    await vm.FlushPendingTextSaveAsync();
                }
                else if (textBox.DataContext is CameraRollCell cell)
                {
                    await cell.Owner.FlushPendingTextSaveAsync();
                }
            }
        }
    }

    private async void SoundRoll_LostFocus(object? sender, Avalonia.Input.FocusChangedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            var text = textBox.Text?.Trim();
            if (text == "---" || text == "----")
            {
                if (textBox.DataContext is TakeViewModel takeVm)
                {
                    await takeVm.ToggleSoundNoRollCommand.ExecuteAsync(null);
                }
            }

            if (textBox.DataContext is TakeViewModel takeViewModel)
            {
                await takeViewModel.FlushPendingTextSaveAsync();
            }
        }
    }

    private async void TextNotes_LostFocus(object? sender, Avalonia.Input.FocusChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: TakeViewModel takeViewModel })
        {
            await takeViewModel.FlushPendingTextSaveAsync();
        }
    }
}