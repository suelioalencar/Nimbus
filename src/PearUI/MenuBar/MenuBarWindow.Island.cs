using System.Windows;
using PearUI.Core;
using PearUI.OpenPixel;

namespace PearUI.MenuBar;

/// <summary>
/// The Dynamic Island is part of the bar: a notch centred in it, as tall as the bar. The bar is
/// closed and rebuilt freely, so the island's state lives in singleton services; each bar just creates a view and drops it again.
/// </summary>
public partial class MenuBarWindow
{
    private const double IslandGap = 10;

    private DynamicIslandView _island;

    /// <summary>With an island in the middle there is no room for the clock there.</summary>
    private bool ClockWantsCenter => SettingsStore.Current.ClockCentered && (_island == null || IslandOnRight);

    /// <summary>The island sits on the right, just before the status items, instead of the middle.</summary>
    private bool IslandOnRight => _island != null && SettingsStore.Current.IslandOnRight;

    /// <summary>Creates or removes the island to match the settings. Called with every status update and when settings are applied.</summary>
    public void RefreshIsland()
    {
        var s = SettingsStore.Current;
        bool want = s.DynamicIslandEnabled && s.OpenPixelHubEnabled && App.Instance != null;
        if (want && _island == null)
        {
            _island = new DynamicIslandView();
            IslandHost.Child = _island;
            _island.SizeChanged += (_, _) => { PlaceIsland(); PlaceClock(SettingsStore.Current); };
            UpdateLayout();
            _ = UpdateMediaAsync();   // the bar's own media button gives way
        }
        else if (!want && _island != null)
        {
            DisposeIsland();
            _ = UpdateMediaAsync();
            PlaceClock(s);
        }
        FitIsland();
    }

    private void DisposeIsland()
    {
        if (_island == null) return;
        var i = _island;
        _island = null;
        IslandHost.Child = null;
        i.Detach();
        PlaceIsland();
    }

    /// <summary>The island may be as wide as the space the status items on the right leave around the middle; short of space it shrinks to its minimum.</summary>
    private void PlaceIsland()
    {
        bool right = IslandOnRight;
        IslandHost.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Center;
        double r = RightPanel.ActualWidth + RightPanel.Margin.Left + RightPanel.Margin.Right;
        var m = right ? new Thickness(0, 0, r + IslandGap, 0) : new Thickness(0);
        if (IslandHost.Margin != m) IslandHost.Margin = m;
    }

    private void FitIsland()
    {
        PlaceIsland();
        if (_island == null || ActualWidth <= 0) return;
        RightPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double right = RightPanel.DesiredSize.Width + RightPanel.Margin.Left + RightPanel.Margin.Right;
        _island.SetAvailableWidth(ActualWidth - 2 * (right + IslandGap));
    }

    /// <summary>How wide the app menus on the left may be so they stop short of the island.</summary>
    private double IslandLeftLimit()
    {
        if (_island == null || IslandHost.ActualWidth <= 0 || ActualWidth <= 0) return double.PositiveInfinity;
        if (IslandOnRight)
            return Math.Max(80, ActualWidth - IslandHost.Margin.Right - IslandHost.ActualWidth - IslandGap - LeftPanel.Margin.Left);
        return Math.Max(80, ActualWidth / 2 - IslandHost.ActualWidth / 2 - IslandGap - LeftPanel.Margin.Left);
    }
}
