using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Nimbus.Core;

namespace Nimbus.Widgets;

/// <summary>
/// Battery charge as a number with a level bar, plus whether it is charging. Medium adds the time left on battery.
/// Reading order: the percentage, then the state. PCs without a battery say so instead of showing an empty gauge.
/// </summary>
internal sealed class BatteryWidget : WidgetContent
{
    private readonly TextBlock _glyph, _title, _percent, _state, _left;
    private readonly LevelBar _bar = new();
    private string _shown;

    public override string Kind => "Battery";

    public BatteryWidget(string size) : base(size)
    {
        _glyph = Label(18, FontWeights.Normal);
        _glyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _glyph.TextTrimming = TextTrimming.None;
        _glyph.VerticalAlignment = VerticalAlignment.Center;
        _title = Label(13, FontWeights.SemiBold, "Brush.SecondaryText");
        _title.Margin = new Thickness(8, 0, 0, 0);
        _title.VerticalAlignment = VerticalAlignment.Center;
        _title.Text = Loc.T("Battery");
        var head = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        head.Children.Add(_glyph);
        head.Children.Add(_title);

        _percent = Label(IsMedium ? 52 : 44, FontWeights.SemiBold, display: true);
        _percent.TextTrimming = TextTrimming.None;
        _state = Label(12, FontWeights.Normal, "Brush.SecondaryText");
        _state.Margin = new Thickness(0, 2, 0, 8);
        _left = Label(13, FontWeights.SemiBold);

        var gauge = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        gauge.Children.Add(Fit(_percent));
        gauge.Children.Add(_state);
        gauge.Children.Add(_bar.Element);

        var root = new Grid { Margin = new Thickness(Pad) };
        if (IsMedium)
        {
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _left.Margin = new Thickness(20, 0, 0, 14);
            _left.VerticalAlignment = VerticalAlignment.Bottom;
            _left.TextWrapping = TextWrapping.Wrap;
            Grid.SetColumn(_left, 1);
            root.Children.Add(_left);
        }
        root.Children.Add(head);
        root.Children.Add(gauge);
        Root = root;
    }

    /// <summary>Charge changes slowly: once a minute is plenty, and it is one cheap system call.</summary>
    public override void Update(DateTime now)
    {
        var b = SystemStatus.GetBattery();
        string key = b.HasBattery + "|" + b.Percent + "|" + b.Charging + "|" + b.PluggedIn + "|" + (b.SecondsLeft / 60);
        if (key == _shown) return;
        _shown = key;

        var c = CultureInfo.CurrentCulture;
        if (!b.HasBattery)
        {
            _glyph.Text = "";
            _title.Margin = new Thickness(0);
            _percent.Text = "";
            _state.Text = Loc.T("No battery");
            _bar.Element.Visibility = Visibility.Collapsed;
            _left.Text = "";
            AccessibleName = Loc.T("Battery widget, no battery");
            return;
        }

        int idx = Math.Clamp(b.Percent / 10, 0, 10);
        _title.Margin = new Thickness(8, 0, 0, 0);
        _glyph.Text = ((char)((b.Charging || b.PluggedIn ? 0xEBAB : 0xEBA0) + idx)).ToString(); // same glyphs as the menu bar
        _percent.Text = b.Percent.ToString(c) + "%";
        _bar.Element.Visibility = Visibility.Visible;
        _bar.Set(b.Percent / 100.0);

        string state = b.Charging ? Loc.T("Charging")
                     : b.PluggedIn ? Loc.T("Plugged in")
                     : b.Percent <= 20 ? Loc.T("Low battery")
                     : Loc.T("On battery");
        _state.Text = state;

        string left = "";
        if (!b.PluggedIn && !b.Charging && b.SecondsLeft > 0)
        {
            int minutes = b.SecondsLeft / 60;
            left = Loc.F("{0} h {1} min left", minutes / 60, minutes % 60);
        }
        _left.Text = left;

        AccessibleName = Loc.F("Battery widget, {0} percent, {1}", b.Percent, left.Length > 0 ? state + ", " + left : state);
    }
}
