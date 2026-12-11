using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.ViewModels;

namespace FloatingMediaController;

/// <summary>Settings panel: appearance, sources, window behaviour and the global shortcut.</summary>
public partial class SettingsWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _capturing;

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        PreviewKeyDown += OnPreviewKeyDown;
        Deactivated += (_, _) => EndCapture(cancelled: true);
        Closed += (_, _) => EndCapture(cancelled: true);
    }

    /// <summary>Opens next to the widget, on whichever side has room, inside the same monitor's work area.</summary>
    public void PlaceNear(Window widget)
    {
        var work = SystemParameters.WorkArea;
        if (widget.IsVisible && widget.WindowState == WindowState.Normal)
        {
            // Across all monitors (DIPs): beside the widget, flipping to its left at the right edge.
            var screenLeft = SystemParameters.VirtualScreenLeft;
            var screenRight = screenLeft + SystemParameters.VirtualScreenWidth;
            var screenTop = SystemParameters.VirtualScreenTop;
            var screenBottom = screenTop + SystemParameters.VirtualScreenHeight;
            var right = widget.Left + widget.ActualWidth;
            Left = right - 6 + Width <= screenRight ? right - 6 : Math.Max(screenLeft, widget.Left - Width + 6);
            Top = Math.Max(screenTop, Math.Min(widget.Top, screenBottom - 660));
        }
        else
        {
            Left = work.Right - Width - 16;
            Top = work.Top + 16;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.Primitives.ButtonBase)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // released before the drag began
            }
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ---------------------------------------------------------------- themes

    private void Theme_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { DataContext: ThemeDefinition theme } radio)
        {
            radio.IsChecked = theme.Name == _viewModel.SelectedTheme.Name;
        }
    }

    // Checked, not Click: a swatch chosen with the keyboard or a screen reader must apply the theme too.
    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { DataContext: ThemeDefinition theme } && theme.Name != _viewModel.SelectedTheme.Name)
        {
            _viewModel.SelectedTheme = theme;
        }
    }

    // ---------------------------------------------------------------- shortcut capture

    private void ChangeHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (_capturing)
        {
            EndCapture(cancelled: true);
            return;
        }

        _capturing = true;
        // The current shortcut is released while recording, or pressing it again would trigger it instead.
        _viewModel.BeginHotkeyCapture();
        HotkeyLabel.Text = "Press the new shortcut…  (Esc to cancel)";
        HotkeyBox.BorderBrush = (System.Windows.Media.Brush)FindResource("AccentBrush");
        ChangeButton.Content = "Cancel";
        Activate();
        Focus();
    }

    private void ClearHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (_capturing)
        {
            EndCapture(cancelled: true);
        }

        _viewModel.TrySetHotkey(null);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_capturing)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }

            return;
        }

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            EndCapture(cancelled: true);
            return;
        }

        var modifiers = Keyboard.Modifiers;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin))
        {
            modifiers |= ModifierKeys.Windows;
        }

        var candidate = Hotkey.FromKeyPress(e.Key, e.SystemKey, modifiers);
        if (Hotkey.IsModifierKey(key))
        {
            // Show the modifiers held so far.
            var held = candidate.ToString();
            HotkeyLabel.Text = held[..Math.Max(0, held.LastIndexOf('+') + 1)] + "…";
            return;
        }

        EndCapture(cancelled: false, candidate);
    }

    private void EndCapture(bool cancelled, Hotkey? chosen = null)
    {
        if (!_capturing)
        {
            return;
        }

        _capturing = false;
        _viewModel.EndHotkeyCapture(cancelled ? null : chosen, cancelled);
        HotkeyLabel.SetBinding(TextBlock.TextProperty, nameof(MainViewModel.HotkeyText));
        HotkeyBox.SetResourceReference(Border.BorderBrushProperty, "PanelBorderBrush");
        ChangeButton.Content = "Change";
    }
}
