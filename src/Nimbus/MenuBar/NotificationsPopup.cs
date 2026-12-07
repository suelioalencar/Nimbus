using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Shell;

namespace Nimbus.MenuBar;

/// <summary>
/// The notifications Windows received, in the look of WacOS's notification center: a column of frosted cards straight over the desktop,
/// the ones from the same app stacked (click to open the group), an x on the card under the pointer, and Do Not Disturb. The window is as
/// tall as what is in it, up to the work area, then the list scrolls; it measures again whenever the list changes.
/// </summary>
public sealed class NotificationsPopup : BarPopup
{
    private const int MaxGroups = 6;   // groups shown before "N notifications more"
    private const double Side = 14;    // space around the column (the x of a card sticks out of it)

    private readonly Grid _root = new();
    private readonly StackPanel _list = new() { Margin = new Thickness(Side, 8, Side, 6) };
    private readonly ScrollViewer _scroll;
    private readonly Border _headerHost = new();
    private readonly Border _dndHost = new();
    private readonly UIElement _clearAll;
    private readonly HashSet<string> _expandedGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action _changed;
    private string _animateGroup;
    private bool _showAll;

    public NotificationsPopup() : base(NotificationCards.CardWidth + Side * 2, SurfaceKind.Transparent)
    {
        ConstrainHeight = true;
        _scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _list,
        };

        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // The title sits straight on the desktop and, at its right, the round x that clears everything.
        var title = NotificationCards.FloatingText(Loc.T("Notifications"), 17, FontWeights.Bold);
        _clearAll = NotificationCards.MakeCircleX(() => NotificationService.Instance.Clear(), Loc.T("Clear All"));
        var head = new Grid { Margin = new Thickness(Side + 2, 12, Side, 8), Height = 26 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(title);
        Grid.SetColumn(_clearAll, 1);
        head.Children.Add(_clearAll);
        _headerHost.Child = head;
        Grid.SetRow(_headerHost, 0);
        _root.Children.Add(_headerHost);

        Grid.SetRow(_dndHost, 1);
        _root.Children.Add(_dndHost);
        Grid.SetRow(_scroll, 2);
        _root.Children.Add(_scroll);
        Content = _root;

        BuildDnd();
        Fill();

        _changed = () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, Fill);
        NotificationService.Instance.Changed += _changed;
        Closed += (_, _) => NotificationService.Instance.Changed -= _changed;
    }

    private void BuildDnd()
    {
        bool dnd = SystemStatus.GetDoNotDisturb();
        var label = new TextBlock
        {
            Text = Loc.T("Do Not Disturb"),
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(NotificationCards.TextColor),
        };
        var row = PopupParts.Line(label, PopupParts.Switch(dnd));
        row.Margin = new Thickness(NotificationCards.IconLeft + 2, 0, NotificationCards.IconLeft + 2, 0);
        var card = new FrostCard(NotificationCards.CardRadius) { Height = 42, Cursor = Cursors.Hand, ToolTip = Loc.T("Silence banners from apps"), Child = row };
        card.MouseEnter += (_, _) => card.Hot = true;
        card.MouseLeave += (_, _) => card.Hot = false;
        card.MouseLeftButtonUp += (_, _) => { SystemStatus.SetDoNotDisturb(!dnd); BuildDnd(); };
        var host = new Border { Margin = new Thickness(Side, 0, Side, 6), Child = card };
        _dndHost.Child = host;
    }

    private void Fill()
    {
        _list.Children.Clear();
        var items = NotificationService.Instance.Items;
        _clearAll.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (items.Count == 0)
        {
            _expandedGroups.Clear();
            _showAll = false;
            _list.Children.Add(EmptyCard());
            Resize();
            return;
        }

        var groups = items
            .GroupBy(n => (string.IsNullOrEmpty(n.Aumid) ? n.AppName : n.Aumid) ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Key = g.Key,
                Notes = g.OrderByDescending(n => n.Arrived).ThenByDescending(n => n.Id).ToList(),
            })
            .OrderByDescending(g => g.Notes[0].Arrived)
            .ThenByDescending(g => g.Notes[0].Id)
            .ToList();

        // A group that has shrunk to one notification is an ordinary card again.
        var multiKeys = new HashSet<string>(groups.Where(g => g.Notes.Count >= 2).Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
        _expandedGroups.RemoveWhere(k => !multiKeys.Contains(k));

        int shown = 0, hiddenNotes = 0;
        foreach (var g in groups)
        {
            if (!_showAll && shown >= MaxGroups) { hiddenNotes += g.Notes.Count; continue; }
            shown++;

            string key = g.Key;
            var notes = g.Notes;
            string appName = string.IsNullOrWhiteSpace(notes[0].AppName) ? key : notes[0].AppName;
            bool expanded = _expandedGroups.Contains(key);
            bool animate = expanded && string.Equals(_animateGroup, key, StringComparison.OrdinalIgnoreCase);

            _list.Children.Add(NotificationCards.BuildStack(
                key,
                appName,
                notes,
                expanded,
                onExpand: () => { _expandedGroups.Add(key); _animateGroup = key; Fill(); },
                onCollapse: () => { _expandedGroups.Remove(key); Fill(); },
                onClearGroup: () =>
                {
                    _expandedGroups.Remove(key);
                    foreach (var n in notes.ToList())
                        NotificationService.Instance.Dismiss(n.Id);
                },
                onDismissOne: item => NotificationService.Instance.Dismiss(item.Id),
                onOpen: item => { NotificationCards.OpenApp(item); NotificationService.Instance.Dismiss(item.Id); CloseMenu(); },
                animateIn: animate));
        }
        _animateGroup = null;

        if (hiddenNotes > 0)
        {
            string text = hiddenNotes == 1 ? Loc.T("1 notification more") : Loc.F("{0} notifications more", hiddenNotes);
            var pill = NotificationCards.MakePill(text, () => { _showAll = true; Fill(); });
            pill.HorizontalAlignment = HorizontalAlignment.Center;
            pill.Margin = new Thickness(0, 0, 0, 4);
            _list.Children.Add(pill);
        }

        Resize();
    }

    /// <summary>"No notifications": a small glass card with a bell, or the hint to turn them on in Settings.</summary>
    private static UIElement EmptyCard()
    {
        bool on = SettingsStore.Current.CustomNotifications;
        var col = new StackPanel { Margin = new Thickness(16, 14, 16, 14), HorizontalAlignment = HorizontalAlignment.Center };
        col.Children.Add(new TextBlock
        {
            Text = "",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 20,
            Foreground = new SolidColorBrush(NotificationCards.TextColor2),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        col.Children.Add(new TextBlock
        {
            Text = Loc.T("No notifications"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(NotificationCards.TextColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
        });
        if (!on)
            col.Children.Add(new TextBlock
            {
                Text = Loc.T("Turn on \"Show notifications in Nimbus\" in Settings → Menu Bar to see them here."),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Foreground = new SolidColorBrush(NotificationCards.TextColor2),
                Margin = new Thickness(0, 4, 0, 0),
            });
        return new FrostCard(NotificationCards.CardRadius) { Child = col, Margin = new Thickness(0, 0, 0, 6) };
    }
}
