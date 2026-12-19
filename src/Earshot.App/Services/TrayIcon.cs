using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace Earshot.App.Services;

/// <summary>Notification-area icon with a themed WPF menu (the WinForms one looks dated).</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly System.Drawing.Icon _activeIcon;
    private readonly System.Drawing.Icon _pausedIcon;
    private readonly ContextMenu _menu;
    private readonly MenuItem _toggleItem;
    private readonly MenuItem _clutchItem;
    private readonly Separator _header;
    private readonly Separator _presetLabel;
    private readonly List<MenuItem> _presetItems = new();
    private readonly Style _itemStyle;
    private readonly int _presetInsertIndex;

    public TrayIcon(string hotkey)
    {
        _activeIcon = LoadIcon(grayscale: false);
        _pausedIcon = LoadIcon(grayscale: true);

        _icon = new Forms.NotifyIcon { Icon = _activeIcon, Text = "Earshot", Visible = true };
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) OpenRequested?.Invoke(this, EventArgs.Empty);
            else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
        };

        var app = Application.Current;
        _menu = new ContextMenu { Style = (Style)app.FindResource("TrayMenu"), Placement = PlacementMode.MousePoint };
        var itemStyle = _itemStyle = (Style)app.FindResource("TrayMenuItem");
        var separatorStyle = (Style)app.FindResource("TraySeparator");

        _header = new Separator { Template = HeaderTemplate(), Focusable = false };
        _menu.Items.Add(_header);
        _menu.Items.Add(new Separator { Style = separatorStyle });

        var open = new MenuItem { Header = "Open Earshot", Style = itemStyle };
        open.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        _toggleItem = new MenuItem { Header = "Pause ducking", InputGestureText = hotkey, Style = itemStyle };
        _toggleItem.Click += (_, _) => ToggleRequested?.Invoke(this, EventArgs.Empty);
        _clutchItem = new MenuItem { Header = "Clutch: hold music down", Style = itemStyle };
        _clutchItem.Click += (_, _) => ClutchRequested?.Invoke(this, EventArgs.Empty);
        _presetLabel = new Separator { Template = LabelTemplate(), Focusable = false, Tag = "Preset" };
        var quit = new MenuItem { Header = "Quit", Style = itemStyle };
        quit.Click += (_, _) => QuitRequested?.Invoke(this, EventArgs.Empty);

        _menu.Items.Add(open);
        _menu.Items.Add(_toggleItem);
        _menu.Items.Add(_clutchItem);
        _menu.Items.Add(new Separator { Style = separatorStyle });
        _menu.Items.Add(_presetLabel);
        _presetInsertIndex = _menu.Items.Count;
        _menu.Items.Add(new Separator { Style = separatorStyle });
        _menu.Items.Add(quit);
    }

    public event EventHandler? OpenRequested;
    public event EventHandler? ToggleRequested;
    public event EventHandler? ClutchRequested;
    public event EventHandler<string>? PresetRequested;

    /// <summary>Raised just before the menu opens so the owner can refresh it.</summary>
    public event EventHandler? MenuOpening;
    public event EventHandler? QuitRequested;

    public void Update(bool enabled, string status, string hotkey, bool clutch, string clutchHotkey,
        IReadOnlyList<(string Id, string Name)> presets, string currentPresetId, string presetContext)
    {
        _clutchItem.Header = clutch ? "Release clutch" : "Clutch: hold music down";
        _clutchItem.InputGestureText = clutchHotkey;
        _clutchItem.IsChecked = clutch;
        _presetLabel.Tag = presetContext;

        foreach (var item in _presetItems) _menu.Items.Remove(item);
        _presetItems.Clear();
        int index = _presetInsertIndex;
        foreach (var (id, name) in presets)
        {
            var item = new MenuItem { Header = name, Style = _itemStyle, IsChecked = id == currentPresetId };
            string captured = id;
            item.Click += (_, _) => PresetRequested?.Invoke(this, captured);
            _menu.Items.Insert(index++, item);
            _presetItems.Add(item);
        }

        _icon.Icon = enabled ? _activeIcon : _pausedIcon;
        string text = $"Earshot · {status}";
        _icon.Text = text.Length > 63 ? text[..63] : text;
        _toggleItem.Header = enabled ? "Pause ducking" : "Resume ducking";
        _toggleItem.InputGestureText = hotkey;
        _header.Tag = status;
    }

    public void ShowBalloon(string title, string text)
    {
        _icon.BalloonTipTitle = title;
        _icon.BalloonTipText = text;
        _icon.ShowBalloonTip(4000);
    }

    private void ShowMenu()
    {
        MenuOpening?.Invoke(this, EventArgs.Empty);
        _menu.IsOpen = true;
        // The menu must own the foreground or it won't close when the user clicks elsewhere.
        if (PresentationSource.FromVisual(_menu) is HwndSource source)
            SetForegroundWindow(source.Handle);
    }

    private static ControlTemplate HeaderTemplate()
    {
        const string xaml = """
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Separator">
                <StackPanel Margin="16,6,16,4">
                    <TextBlock Text="Earshot" FontFamily="Segoe UI Variable Display, Segoe UI" FontWeight="SemiBold" FontSize="16" Foreground="{DynamicResource Text}"/>
                    <TextBlock Text="{TemplateBinding Tag}" FontFamily="Segoe UI Variable Text, Segoe UI"
                               FontSize="12.5" Foreground="{DynamicResource Text2}" Margin="0,0,0,0"/>
                </StackPanel>
            </ControlTemplate>
            """;
        return (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
    }

    private static ControlTemplate LabelTemplate()
    {
        const string xaml = """
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Separator">
                <TextBlock Text="{TemplateBinding Tag}" Margin="16,6,16,3" FontSize="11.5" FontWeight="SemiBold" Foreground="{DynamicResource Text3}"/>
            </ControlTemplate>
            """;
        return (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
    }

    private static System.Drawing.Icon LoadIcon(bool grayscale)
    {
        var uri = new Uri("pack://application:,,,/Earshot;component/Assets/earshot.ico");
        using var stream = Application.GetResourceStream(uri)!.Stream;
        if (!grayscale)
            return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);

        var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 32)).First();
        var gray = new FormatConvertedBitmap(frame, PixelFormats.Gray8, null, 0);
        // Keep the alpha channel: draw the grey version through the original as an opacity mask.
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushOpacityMask(new ImageBrush(frame));
            dc.PushOpacity(0.75);
            dc.DrawImage(gray, new Rect(0, 0, frame.PixelWidth, frame.PixelHeight));
        }
        var bitmap = new RenderTargetBitmap(frame.PixelWidth, frame.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var png = new MemoryStream();
        encoder.Save(png);
        png.Position = 0;
        using var bmp = new System.Drawing.Bitmap(png);
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _activeIcon.Dispose();
        _pausedIcon.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
