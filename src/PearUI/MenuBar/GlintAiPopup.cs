using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PearUI.Core;

namespace PearUI.MenuBar;

/// <summary>Shared drawing of the AI usage limits (Claude, Codex): used by the Widget Center tile and the widget's own popup.</summary>
internal static class GlintAiUi
{
    /// <summary>Green below 60 %, amber below 85 %, red from there.</summary>
    public static string StatusHex(double pct) => pct >= 85 ? GlintUi.HexBad : pct >= 60 ? GlintUi.HexWarn : GlintUi.HexGood;

    /// <summary>Changes whenever what <see cref="Fill"/> would draw changes (the minute-level countdown included).</summary>
    public static string Signature()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var st in AiUsageService.States)
        {
            sb.Append(st.Provider).Append(':').Append(st.Status).Append(':').Append(st.Message);
            foreach (var l in st.Limits) sb.Append('|').Append(l.Label).Append(Math.Round(l.Percent)).Append(AiUsageService.FormatRemaining(l.ResetsAt));
            sb.Append(';');
        }
        return sb.ToString();
    }

    public static void Fill(Panel target)
    {
        target.Children.Clear();
        bool first = true;
        foreach (var st in AiUsageService.States)
        {
            var head = new TextBlock { Text = st.Provider, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, first ? 0 : 10, 0, 3) };
            target.Children.Add(head);
            first = false;

            if (st.Limits.Count == 0)
            {
                string msg = st.Status switch
                {
                    AiStatus.Unknown => "Carregando…",
                    _ => string.IsNullOrEmpty(st.Message) ? "Indisponível" : st.Message,
                };
                var t = PopupParts.Small(msg);
                t.FontSize = 11;
                target.Children.Add(t);
                continue;
            }
            foreach (var l in st.Limits) target.Children.Add(Row(l));
        }
    }

    private static UIElement Row(AiLimit l)
    {
        string hex = StatusHex(l.Percent);
        var label = new TextBlock { Text = l.Label, FontSize = 11.5, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center };
        var pct = GlintUi.TabularText($"{Math.Round(l.Percent):0}%", 11.5);
        pct.Foreground = GlintUi.Brush(hex);

        double p = Math.Clamp(l.Percent, 0, 100);
        var bar = new Grid { Height = 4, Margin = new Thickness(0, 3, 0, 2) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(p, 0.0001), GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(100 - p, 0.0001), GridUnitType.Star) });
        var track = new Border { CornerRadius = new CornerRadius(2), Opacity = 0.9 };
        track.SetResourceReference(Border.BackgroundProperty, "Brush.Track");
        Grid.SetColumnSpan(track, 2);
        var fill = new Border { CornerRadius = new CornerRadius(2), Background = GlintUi.Brush(hex), Visibility = p <= 0 ? Visibility.Collapsed : Visibility.Visible };
        bar.Children.Add(track);
        bar.Children.Add(fill);

        var sp = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        sp.Children.Add(PopupParts.Line(label, pct));
        sp.Children.Add(bar);
        if (l.ResetsAt != null)
        {
            var reset = new TextBlock { Text = "renova em " + AiUsageService.FormatRemaining(l.ResetsAt), FontSize = 10.5, Opacity = 0.55 };
            sp.Children.Add(reset);
        }
        return sp;
    }
}

/// <summary>The AI usage limits widget: Claude and Codex windows with their progress and time to reset.</summary>
public sealed class GlintAiPopup : BarPopup
{
    private readonly StackPanel _rows = new();
    private readonly TextBlock _meta = PopupParts.Small("");
    private string _sig;

    public GlintAiPopup() : base(320)
    {
        FallbackCornerRadius = 14;
        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(PopupParts.Title("Limites de IA"));
        root.Children.Add(GlintUi.CardSurface(_rows, new Thickness(12, 10, 12, 10)));
        _meta.FontSize = 10.5;
        _meta.Margin = new Thickness(2, 8, 0, 0);
        root.Children.Add(_meta);
        Content = root;

        AiUsageService.Updated += OnUpdated;
        Closed += (_, _) => AiUsageService.Updated -= OnUpdated;
        Render();
        AiUsageService.RefreshIfStale();
    }

    private void OnUpdated() => Render();

    private void Render()
    {
        var sig = GlintAiUi.Signature();
        if (sig == _sig) return;
        _sig = sig;
        GlintAiUi.Fill(_rows);
        var last = AiUsageService.LastPoll;
        _meta.Text = last == null ? "Atualiza a cada 5 minutos" : $"Atualizado às {last.Value.LocalDateTime:HH:mm} · a cada 5 minutos";
        GlintUi.FitPopupHeight(this);
    }
}
