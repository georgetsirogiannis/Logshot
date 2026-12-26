using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Logshot.ViewModels;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Logshot.Views.Android;

public partial class AndroidMainView : UserControl
{
    private MainViewModel? _boundViewModel;
    private readonly HashSet<TextBox> _focusedMultilineTextBoxes = new();
    private bool _suppressNextDayTap;
    private IPointer? _activeDayPointer;
    private FlyoutPresenter? _shiftedFlyoutPresenter;
    private double _currentFlyoutShiftY;

    public AndroidMainView()
    {
        InitializeComponent();

        if (DaysListBox != null)
        {
            DaysListBox.AddHandler(InputElement.PointerPressedEvent, DaysListBox_PointerPressed, RoutingStrategies.Tunnel);
            DaysListBox.AddHandler(InputElement.PointerReleasedEvent, DaysListBox_PointerReleased, RoutingStrategies.Tunnel);
            DaysListBox.AddHandler(InputElement.TappedEvent, DaysListBox_Tapped, RoutingStrategies.Tunnel);
            DaysListBox.AddHandler(InputElement.HoldingEvent, DaysListBox_Holding, RoutingStrategies.Bubble);
        }

        DataContextChanged += (_, _) =>
        {
            if (_boundViewModel != null)
            {
                _boundViewModel.AppViewModel.PropertyChanged -= AppViewModel_PropertyChanged;
            }

            if (DataContext is MainViewModel vm)
            {
                _boundViewModel = vm;
                vm.AppViewModel.PropertyChanged += AppViewModel_PropertyChanged;
                vm.InitializeApplicationCommand.Execute(null);
            }
            else
            {
                _boundViewModel = null;
            }
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.InputPane != null)
        {
            topLevel.InputPane.StateChanged += InputPane_StateChanged;
        }
        topLevel?.AddHandler(InputElement.GotFocusEvent, MainView_GotFocus, RoutingStrategies.Bubble);
        topLevel?.AddHandler(InputElement.LostFocusEvent, MainView_LostFocus, RoutingStrategies.Bubble);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.InputPane != null)
        {
            topLevel.InputPane.StateChanged -= InputPane_StateChanged;
        }
        topLevel?.RemoveHandler(InputElement.GotFocusEvent, MainView_GotFocus);
        topLevel?.RemoveHandler(InputElement.LostFocusEvent, MainView_LostFocus);

        foreach (var textBox in _focusedMultilineTextBoxes)
        {
            _boundViewModel?.EndTextEditing();
        }
        _focusedMultilineTextBoxes.Clear();
        ResetShiftedFlyout();
    }

    private void MainView_GotFocus(object? sender, RoutedEventArgs e)
    {
        if (e.Source is TextBox { AcceptsReturn: true, IsReadOnly: false } textBox &&
            _focusedMultilineTextBoxes.Add(textBox))
        {
            _boundViewModel?.BeginTextEditing();
        }

        if (e.Source is Control focusedControl)
        {
            var flyoutPresenter = focusedControl.FindAncestorOfType<FlyoutPresenter>();
            if (flyoutPresenter != null)
            {
                var topLevel = TopLevel.GetTopLevel(this);
                double keyboardHeight = topLevel?.InputPane?.OccludedRect.Height ?? 0;
                if (topLevel != null && keyboardHeight > 0)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                    {
                        await Task.Delay(100);
                        double currentHeight = topLevel.InputPane?.OccludedRect.Height ?? 0;
                        if (currentHeight > 0 && TopLevel.GetTopLevel(flyoutPresenter) != null)
                        {
                            AdjustFlyoutForKeyboard(topLevel, flyoutPresenter, currentHeight);
                        }
                    }, Avalonia.Threading.DispatcherPriority.Render);
                }
            }
            else if (_shiftedFlyoutPresenter != null)
            {
                ResetShiftedFlyout();
            }
        }
    }

    private void MainView_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (e.Source is TextBox textBox && _focusedMultilineTextBoxes.Remove(textBox))
        {
            _boundViewModel?.EndTextEditing();
        }
    }

    private void InputPane_StateChanged(object? sender, InputPaneStateEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        double keyboardHeight = topLevel.InputPane.OccludedRect.Height;
        var bottomInset = new Thickness(0, 0, 0, keyboardHeight);

        var workspaceViewport = this.FindControl<Grid>("WorkspaceViewport");
        if (workspaceViewport != null)
        {
            workspaceViewport.Margin = bottomInset;
        }

        var drawerPaneBorder = this.FindControl<Border>("DrawerPaneBorder");
        if (drawerPaneBorder != null)
        {
            drawerPaneBorder.Padding = new Thickness(20, 20, 20, 20 + keyboardHeight);
        }

        foreach (var scrollName in new[]
                 {
                     "LoginOverlayScroll",
                     "AccountCreationOverlayScroll",
                     "ProjectPopupScroll",
                     "DeleteProjectConfirmScroll",
                     "EditDayPopupScroll",
                     "AddScenePopupScroll",
                     "ManageCamerasScroll"
                 })
        {
            var scroll = this.FindControl<ScrollViewer>(scrollName);
            if (scroll != null)
            {
                scroll.Margin = bottomInset;
            }
        }

        if (keyboardHeight > 0)
        {
            var focusedControl = topLevel.FocusManager?.GetFocusedElement() as Control;
            if (focusedControl != null)
            {
                var flyoutPresenter = focusedControl.FindAncestorOfType<FlyoutPresenter>();
                if (flyoutPresenter != null)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                    {
                        await Task.Delay(100);
                        double currentHeight = topLevel.InputPane?.OccludedRect.Height ?? 0;
                        if (currentHeight > 0 && TopLevel.GetTopLevel(flyoutPresenter) != null)
                        {
                            AdjustFlyoutForKeyboard(topLevel, flyoutPresenter, currentHeight);
                        }
                    }, Avalonia.Threading.DispatcherPriority.Render);
                }
                else
                {
                    ResetShiftedFlyout();
                    Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                    {
                        await Task.Delay(100);
                        focusedControl.BringIntoView(new Rect(0, 0, Math.Max(focusedControl.Bounds.Width, 100), Math.Max(focusedControl.Bounds.Height, 40) + 30));
                    }, Avalonia.Threading.DispatcherPriority.Render);
                }
            }
        }
        else
        {
            ResetShiftedFlyout();
        }
    }

    private void AdjustFlyoutForKeyboard(TopLevel topLevel, FlyoutPresenter flyoutPresenter, double keyboardHeight)
    {
        if (keyboardHeight <= 0)
        {
            ResetShiftedFlyout();
            return;
        }

        if (!ReferenceEquals(_shiftedFlyoutPresenter, flyoutPresenter))
        {
            ResetShiftedFlyout();
            _shiftedFlyoutPresenter = flyoutPresenter;
            _shiftedFlyoutPresenter.DetachedFromVisualTree += ShiftedFlyoutPresenter_DetachedFromVisualTree;
        }

        var topLeft = flyoutPresenter.TranslatePoint(new Point(0, 0), topLevel);
        if (!topLeft.HasValue)
            return;

        double unshiftedTop = topLeft.Value.Y - _currentFlyoutShiftY;
        double unshiftedBottom = unshiftedTop + flyoutPresenter.Bounds.Height;
        double visibleBottom = topLevel.Bounds.Height - keyboardHeight - 16;

        double overlap = unshiftedBottom - visibleBottom;
        double maxShift = Math.Max(0, unshiftedTop - 16);
        double targetShift = overlap > 0 ? -Math.Min(overlap, maxShift) : 0;

        if (Math.Abs(targetShift - _currentFlyoutShiftY) > 0.5)
        {
            _currentFlyoutShiftY = targetShift;
            flyoutPresenter.RenderTransform = targetShift < 0
                ? new TranslateTransform(0, targetShift)
                : null;
        }
    }

    private void ResetShiftedFlyout()
    {
        if (_shiftedFlyoutPresenter != null)
        {
            _shiftedFlyoutPresenter.DetachedFromVisualTree -= ShiftedFlyoutPresenter_DetachedFromVisualTree;
            _shiftedFlyoutPresenter.RenderTransform = null;
            _shiftedFlyoutPresenter = null;
        }

        _currentFlyoutShiftY = 0;
    }

    private void ShiftedFlyoutPresenter_DetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        ResetShiftedFlyout();
    }

    private void AppViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.CurrentDay) &&
            _boundViewModel?.AppViewModel.CurrentDay != null)
        {
            _boundViewModel.IsSidebarOpen = false;
        }
    }

    private void DaysListBox_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _suppressNextDayTap = false;
        _activeDayPointer = e.Pointer;
    }

    private void DaysListBox_Holding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started)
        {
            if (_suppressNextDayTap)
                e.Handled = true;
            return;
        }

        if (_boundViewModel == null)
            return;

        var source = e.Source as Visual;
        var day = (source as Control)?.DataContext as DayViewModel
                  ?? source?.FindAncestorOfType<ListBoxItem>()?.DataContext as DayViewModel;

        if (day == null)
            return;

        _suppressNextDayTap = true;
        _activeDayPointer?.Capture(null);
        _activeDayPointer = null;
        e.Handled = true;

        _boundViewModel.AppViewModel.OpenEditDayDialogCommand.Execute(day);
    }

    private void DaysListBox_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _activeDayPointer = null;

        if (_suppressNextDayTap)
        {
            e.Handled = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _suppressNextDayTap = false;
            }, Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private void DaysListBox_Tapped(object? sender, TappedEventArgs e)
    {
        if (_suppressNextDayTap)
        {
            e.Handled = true;
            _suppressNextDayTap = false;
            return;
        }

        if (_boundViewModel == null)
            return;

        if (e.Source is Visual sourceVisual && sourceVisual.FindAncestorOfType<ListBoxItem>() != null)
        {
            _boundViewModel.IsSidebarOpen = false;
        }
    }

    private void DeleteDayFromEditDialog_Click(object? sender, RoutedEventArgs e)
    {
        if (_boundViewModel?.AppViewModel.DayBeingEdited is { } day)
        {
            _boundViewModel.AppViewModel.CancelDayDialogCommand.Execute(null);
            _boundViewModel.AppViewModel.PromptDeleteDayCommand.Execute(day);
        }
    }

    private async void AndroidAddCamera_Click(object? sender, RoutedEventArgs e)
    {
        var dayVm = _boundViewModel?.AppViewModel.CurrentDay;
        if (dayVm == null)
            return;

        var textBox = this.FindControl<TextBox>("AndroidNewCameraLabelBox");
        var label = textBox?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(label))
            return;

        await dayVm.AddCameraCommand.ExecuteAsync(label);

        if (textBox != null)
            textBox.Text = string.Empty;
    }
}