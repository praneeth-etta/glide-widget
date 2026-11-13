using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GlideWidget.Island;

/// <summary>The island's Bluetooth devices: connect and battery alerts, and the Home section.</summary>
public partial class IslandWindow
{
    // What the device list shows, so it's rebuilt only when that changes.
    private string? _homeDevicesShape;

    private void SetUpBluetooth()
    {
        _bluetooth.Changed += () =>
        {
            if (_view == View.Hub && _hubTab == HubTab.Home)
                Update();
        };
        _bluetooth.ConnectionChanged += device =>
            ShowNotification(new IslandNotification(device.Name, "Bluetooth",
                !device.Connected ? "Disconnected" : device.Battery is int battery ? $"Connected · {battery}%" : "Connected",
                DateTime.Now, Glyph: device.Glyph, Transient: true));
        _bluetooth.BatteryLow += device =>
            ShowNotification(new IslandNotification(device.Name, "Bluetooth", $"Battery low · {device.Battery}%",
                DateTime.Now, Glyph: device.Glyph, Warning: true));
        _bluetooth.Start();
    }

    private void FillHomeDevices()
    {
        var devices = _bluetooth.Connected;
        HomeDevices.Visibility = devices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        // Alone, the to-do takes the whole row.
        Grid.SetColumnSpan(HomeTodoCard, devices.Count == 0 ? 3 : 1);
        var shape = string.Join("\n", devices.Select(d => $"{d.Id}|{d.Name}|{d.Battery}"));
        if (shape == _homeDevicesShape)
            return;
        _homeDevicesShape = shape;
        HomeDeviceList.ItemsSource = devices.Select(d =>
        {
            var low = d.Battery <= BluetoothSource.LowBattery;
            return new DeviceRow
            {
                Name = d.Name,
                Glyph = d.Glyph,
                Detail = $"{d.Kind} · connected",
                Battery = d.Battery is int battery ? $"{battery}%" : "No battery info",
                BatteryBrush = (Brush)FindResource(low ? "Danger" : d.Battery is null ? "TextTertiary" : "PanelForeground"),
                BatteryWeight = d.Battery is null ? FontWeights.Normal : FontWeights.SemiBold,
            };
        }).ToList();
    }

    /// <summary>One row of the device list.</summary>
    private sealed class DeviceRow
    {
        public required string Name { get; init; }
        public required string Glyph { get; init; }
        public required string Detail { get; init; }
        public required string Battery { get; init; }
        public required Brush BatteryBrush { get; init; }
        public required FontWeight BatteryWeight { get; init; }
    }
}
