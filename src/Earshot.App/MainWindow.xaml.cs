using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Earshot.App.ViewModels;

namespace Earshot.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Graph.Engine = viewModel.Engine;
        HeroIsland.Controller = viewModel.Island;
        Services.ThemeService.Track(this);

        SourceInitialized += (_, _) => UseRoundedCorners();
        StateChanged += (_, _) =>
        {
            // WindowChrome overhangs the screen edges when maximised; keep the content inside.
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };
        Loaded += (_, _) => StartLivePulse();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_viewModel.IsPickerOpen) _viewModel.ClosePickerCommand.Execute(null);
            else if (_viewModel.IsEditorOpen) _viewModel.CloseEditorCommand.Execute(null);
        };
        viewModel.PropertyChanged += OnViewModelChanged;
        Closed += (_, _) => viewModel.PropertyChanged -= OnViewModelChanged;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsEditorOpen) && _viewModel.IsEditorOpen)
        {
            // Slide the drawer in from the right.
            var slide = new DoubleAnimation(60, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut } };
            DrawerShift.BeginAnimation(TranslateTransform.XProperty, slide);
            Drawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }
        else if (e.PropertyName == nameof(MainViewModel.StatusKey))
        {
            UpdateHalo();
        }
    }

    private void StartLivePulse()
    {
        var scale = new DoubleAnimation(1, 2.6, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever };
        var fade = new DoubleAnimation(0.5, 0, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever };
        LiveHalo.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        LiveHalo.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        LiveHalo.BeginAnimation(OpacityProperty, fade);
        UpdateHalo();
    }

    private void UpdateHalo() =>
        LiveHalo.Visibility = _viewModel.StatusKey == "live" ? Visibility.Visible : Visibility.Hidden;

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void PickerBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => _viewModel.ClosePickerCommand.Execute(null);

    private void EditorBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => _viewModel.CloseEditorCommand.Execute(null);

    /// <summary>Windows 11 rounds the corners of the frameless window and gives it a shadow.</summary>
    private void UseRoundedCorners()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int preference = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
