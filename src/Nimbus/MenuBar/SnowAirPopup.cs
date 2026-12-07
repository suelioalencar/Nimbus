using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Nimbus.Core;
using ShapePath = System.Windows.Shapes.Path;

namespace Nimbus.MenuBar;

/// <summary>Dropdown menu for SnowAir capture, recording, OCR, pin, and productivity tools.</summary>
public sealed class SnowAirPopup : BarPopup
{
    private readonly StackPanel _root = new() { Margin = new Thickness(12, 12, 12, 10) };

    public SnowAirPopup() : base(320)
    {
        FallbackCornerRadius = 14;
        Content = _root;
        Build();
    }

    private void Build()
    {
        _root.Children.Clear();

        string exe = SnowAirBridge.ResolveExecutablePath(SettingsStore.Current.SnowAirExecutablePath);
        bool installed = exe != null;
        bool running = installed && SnowAirBridge.IsRunning();

        _root.Children.Add(BuildHeader(installed, running));

        if (!installed)
        {
            _root.Children.Add(BuildInstallCard());
        }
        else
        {
            _root.Children.Add(BuildToolList());
        }

        _root.Children.Add(BuildFooter());
        UpdatePopupHeight();
    }

    private UIElement BuildHeader(bool installed, bool running)
    {
        var logoPath = new ShapePath
        {
            Data = SnowAirBridge.CreateLogoGeometry(),
            Stretch = Stretch.Uniform
        };
        logoPath.SetResourceReference(ShapePath.FillProperty, "Brush.Accent");

        var logoBox = new Viewbox
        {
            Width = 18,
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 10, 0),
            Child = logoPath
        };

        var title = new TextBlock
        {
            Text = "SnowAir",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5
        };

        string statusText = !installed ? "Not installed" : running ? "Running" : "Ready";
        var status = new TextBlock
        {
            Text = statusText,
            FontSize = 11
        };
        status.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        var titleCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleCol.Children.Add(title);
        titleCol.Children.Add(status);

        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(logoBox);
        left.Children.Add(titleCol);

        var gear = PopupParts.Glyph("\uE713", 14);
        gear.SetResourceReference(TextBlock.ForegroundProperty, installed ? "Brush.Text" : "Brush.SecondaryText");

        var settingsBtn = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(7),
            Background = Brushes.Transparent,
            Cursor = installed ? Cursors.Hand : Cursors.Arrow,
            ToolTip = "Open SnowAir Settings",
            IsEnabled = installed,
            Opacity = installed ? 1.0 : 0.4,
            Child = gear
        };
        settingsBtn.MouseEnter += (_, _) =>
        {
            if (settingsBtn.IsEnabled)
                settingsBtn.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
        };
        settingsBtn.MouseLeave += (_, _) => settingsBtn.Background = Brushes.Transparent;
        settingsBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!installed) return;
            CloseMenu();
            _ = SnowAirBridge.OpenSnowAirSettingsAsync(SettingsStore.Current.SnowAirExecutablePath);
        };

        var header = PopupParts.Line(left, settingsBtn);
        header.Margin = new Thickness(2, 0, 2, 10);
        return header;
    }

    private UIElement BuildInstallCard()
    {
        var panel = new StackPanel { Margin = new Thickness(2, 2, 2, 6) };

        var msg = new TextBlock
        {
            Text = "SnowAir Lite is not installed yet. Download the latest release or locate SnowAir.exe.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        msg.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
        panel.Children.Add(msg);

        var statusText = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 8)
        };
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
        panel.Children.Add(statusText);

        var downloadBtn = new Button
        {
            Content = "Download SnowAir Lite",
            Style = (Style)FindResource("FlatButton"),
            Padding = new Thickness(10, 5, 10, 6),
            FontSize = 12,
            Margin = new Thickness(0, 0, 8, 0)
        };

        var locateBtn = new Button
        {
            Content = "Locate…",
            Style = (Style)FindResource("FlatButton"),
            Padding = new Thickness(10, 5, 10, 6),
            FontSize = 12
        };

        downloadBtn.Click += async (_, _) =>
        {
            downloadBtn.IsEnabled = false;
            locateBtn.IsEnabled = false;
            statusText.Visibility = Visibility.Visible;
            statusText.Text = "Starting download…";
            UpdatePopupHeight();

            var progress = new Progress<string>(text =>
            {
                statusText.Text = text;
            });

            var result = await SnowAirBridge.DownloadLatestLiteAsync(progress);
            if (result.Ok)
            {
                statusText.Text = "Starting SnowAir…";
                SettingsStore.Current.SnowAirExecutablePath = result.ExePath;
                SettingsStore.Save(raiseEvent: false);
                await SnowAirBridge.EnsureRunningAsync(result.ExePath);
                SnowAirBridge.NotifyChanged();
                if (IsLoaded) Build();
            }
            else
            {
                statusText.Text = result.Message;
                downloadBtn.IsEnabled = true;
                locateBtn.IsEnabled = true;
                UpdatePopupHeight();
            }
        };

        locateBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Locate SnowAir Executable",
                Filter = "SnowAir (*.exe)|*.exe"
            };
            if (dlg.ShowDialog() != true) return;

            SettingsStore.Current.SnowAirExecutablePath = dlg.FileName;
            SettingsStore.Save(raiseEvent: false);
            SnowAirBridge.NotifyChanged();
            if (IsLoaded) Build();
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(downloadBtn);
        buttons.Children.Add(locateBtn);
        panel.Children.Add(buttons);

        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 4),
            Child = panel
        };
        card.SetResourceReference(Border.BackgroundProperty, "Brush.Field");
        return card;
    }

    private UIElement BuildToolList()
    {
        var list = new StackPanel();
        string currentCategory = null;

        foreach (var tool in SnowAirBridge.Tools)
        {
            if (!string.Equals(currentCategory, tool.Category, StringComparison.Ordinal))
            {
                currentCategory = tool.Category;
                var section = new TextBlock
                {
                    Text = currentCategory.ToUpperInvariant(),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Opacity = 0.55,
                    Margin = new Thickness(4, list.Children.Count == 0 ? 2 : 8, 4, 3)
                };
                section.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
                list.Children.Add(section);
            }

            list.Children.Add(BuildToolRow(tool));
        }

        return new ScrollViewer
        {
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = list
        };
    }

    private UIElement BuildToolRow(SnowAirTool tool)
    {
        var leftGrid = new Grid();
        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = PopupParts.Glyph(tool.Glyph, 14);
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        leftGrid.Children.Add(icon);

        var nameText = new TextBlock
        {
            Text = tool.Name,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        Grid.SetColumn(nameText, 1);
        leftGrid.Children.Add(nameText);

        string shortcut = SnowAirBridge.GetConfiguredShortcut(tool);
        if (!string.IsNullOrWhiteSpace(shortcut))
        {
            var shortcutText = new TextBlock
            {
                Text = shortcut,
                FontSize = 11,
                Opacity = 0.45,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            shortcutText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");
            Grid.SetColumn(shortcutText, 2);
            leftGrid.Children.Add(shortcutText);
        }

        var clickableRow = PopupParts.Row(leftGrid, () =>
        {
            CloseMenu();
            _ = SnowAirBridge.LaunchToolAsync(tool.Id, SettingsStore.Current.SnowAirExecutablePath, 90);
        }, tool.Description);

        var pinGlyph = PopupParts.Glyph("\uE718", 12);
        var pinBtn = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(7),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Child = pinGlyph
        };

        void SyncPinVisual()
        {
            bool pinned = SnowAirBridge.IsToolPinned(tool.Id);
            pinGlyph.Text = pinned ? "\uE840" : "\uE718";
            pinGlyph.SetResourceReference(TextBlock.ForegroundProperty, pinned ? "Brush.Accent" : "Brush.SecondaryText");
            pinBtn.ToolTip = pinned ? "Unpin from menu bar" : "Pin to menu bar";
        }

        SyncPinVisual();

        pinBtn.MouseEnter += (_, _) => pinBtn.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
        pinBtn.MouseLeave += (_, _) => pinBtn.Background = Brushes.Transparent;
        pinBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SnowAirBridge.ToggleToolPinned(tool.Id);
            SyncPinVisual();
        };

        var outer = new Grid();
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outer.Children.Add(clickableRow);
        Grid.SetColumn(pinBtn, 1);
        outer.Children.Add(pinBtn);
        return outer;
    }

    private UIElement BuildFooter()
    {
        var footer = new StackPanel();

        var sep = new Border { Height = 1, Margin = new Thickness(4, 6, 4, 4) };
        sep.SetResourceReference(Border.BackgroundProperty, "Brush.Separator");
        footer.Children.Add(sep);

        footer.Children.Add(PopupParts.Row(
            new TextBlock { Text = "Open Screenshots Folder", FontSize = 12.5 },
            () =>
            {
                CloseMenu();
                SnowAirBridge.OpenScreenshotsFolder(SettingsStore.Current.SnowAirExecutablePath);
            }));

        footer.Children.Add(PopupParts.Row(
            new TextBlock { Text = "Nimbus Menu Bar Settings…", FontSize = 12.5 },
            () =>
            {
                CloseMenu();
                App.Instance.ShowSettings("MenuBar");
            }));

        return footer;
    }

    private void UpdatePopupHeight()
    {
        if (!IsLoaded) return;
        _root.Measure(new Size(Width, double.PositiveInfinity));
        double desired = Math.Ceiling(_root.DesiredSize.Height);
        if (desired > 0) Height = desired;
    }
}
