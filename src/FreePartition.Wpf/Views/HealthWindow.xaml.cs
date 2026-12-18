using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FreePartition.Core.Disks;
using FreePartition.Core.Localization;

namespace FreePartition.Wpf;

/// <summary>Shows the S.M.A.R.T. / health report of each physical disk (read-only).</summary>
public partial class HealthWindow : Window
{
    private IReadOnlyList<DiskHealth> _disks = [];

    public HealthWindow()
    {
        InitializeComponent();
        WindowFit.Apply(this);
        Loaded += async (_, _) => await LoadAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private async Task LoadAsync()
    {
        int previous = (CmbDisks.SelectedItem as DiskItem)?.Health.DiskIndex ?? -1;
        try
        {
            BtnReload.IsEnabled = false;
            TxtLevel.Text = Loc.T("Reading disk health...");
            TxtSummary.Text = "";

            _disks = await Task.Run(() => DiskHealthService.ReadAll());

            var items = _disks.Select(d => new DiskItem(d)).ToList();
            CmbDisks.ItemsSource = items;
            CmbDisks.SelectedItem = items.FirstOrDefault(i => i.Health.DiskIndex == previous) ?? items.FirstOrDefault();
            if (items.Count == 0) TxtLevel.Text = Loc.T("No disks found.");
        }
        catch (Exception ex)
        {
            TxtLevel.Text = Loc.T("Failed to read the disk health.");
            TxtSummary.Text = ex.Message;
        }
        finally
        {
            BtnReload.IsEnabled = true;
        }
    }

    private void CmbDisks_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbDisks.SelectedItem is not DiskItem { Health: var health }) return;

        (string text, string background, string border) = health.Level switch
        {
            HealthLevel.Good => (Loc.T("Good"), "#E8F6EC", "#8BCB9E"),
            HealthLevel.Warning => (Loc.T("Warning"), "#FFF6E5", "#E8C77A"),
            HealthLevel.Critical => (Loc.T("Critical"), "#FDECEA", "#E59A93"),
            _ => (Loc.T("Unknown"), "#F3F3F3", "#CCCCCC"),
        };
        TxtLevel.Text = text;
        TxtSummary.Text = health.Summary;
        StatusBox.Background = Brush(background);
        StatusBox.BorderBrush = Brush(border);

        TxtHealth.Text = health.HealthStatusText ?? "—";
        TxtTemperature.Text = health.TemperatureCelsius is { } t ? $"{t} °C" : "—";
        TxtPowerOn.Text = health.PowerOnHours is { } h ? Loc.T("{0:N0} h (~{1:N0} days)", h, h / 24) : "—";
        TxtWear.Text = health.WearPercent is { } w ? $"{w}%" : "—";
        AttributesGrid.ItemsSource = health.Attributes;
        DetailsGrid.ItemsSource = health.Details;
        bool nvme = health.Details.Count > 0;
        bool unavailable = health.SmartUnavailable is not null;
        UnavailableBox.Visibility = unavailable ? Visibility.Visible : Visibility.Collapsed;
        TxtUnavailable.Text = health.SmartUnavailable;
        DetailsGrid.Visibility = nvme && !unavailable ? Visibility.Visible : Visibility.Collapsed;
        AttributesGrid.Visibility = !nvme && !unavailable ? Visibility.Visible : Visibility.Collapsed;
    }

    private static SolidColorBrush Brush(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    private sealed record DiskItem(DiskHealth Health)
    {
        public override string ToString() => Loc.T("Disk {0} — {1}", Health.DiskIndex, Health.Model);
    }
}
