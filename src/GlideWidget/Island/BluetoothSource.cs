using System.Windows.Threading;
using Windows.Devices.Enumeration;

namespace GlideWidget.Island;

/// <summary>A paired Bluetooth device.</summary>
/// <param name="Glyph">Segoe Fluent Icons glyph for its kind.</param>
/// <param name="Battery">Percent, when Windows reports it (many headphones do, many mice don't).</param>
internal sealed record BluetoothDeviceInfo(string Id, string Name, string Kind, string Glyph, bool Connected, int? Battery);

/// <summary>
/// Paired Bluetooth devices and their connection state, from Windows' device watcher (no
/// permission needed). Battery levels are read when a device connects and every few
/// minutes while one is connected. Watcher events arrive on background threads; the
/// state lives on the UI thread.
/// </summary>
internal sealed class BluetoothSource
{
    public const int LowBattery = 15;

    private const string ConnectedKey = "System.Devices.Aep.IsConnected";
    private const string ContainerKey = "System.Devices.Aep.ContainerId";
    private const string MajorKey = "System.Devices.Aep.Bluetooth.Cod.Major";
    private const string MinorKey = "System.Devices.Aep.Bluetooth.Cod.Minor";

    // DEVPKEY_Bluetooth_Battery: set on the device's nodes by Windows' Bluetooth drivers.
    private const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";

    // Classic Bluetooth and Bluetooth LE, paired only.
    private const string Selector =
        "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\" OR " +
        "System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\") AND " +
        "System.Devices.Aep.IsPaired:=System.StructuredQueryType.Boolean#True";

    // A connection that flips back within this time (a reconnect) isn't announced.
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan BatteryInterval = TimeSpan.FromMinutes(5);

    private readonly Dispatcher _ui;
    private readonly Dictionary<string, Device> _devices = [];
    private readonly DispatcherTimer _batteryTimer;
    private DeviceWatcher? _watcher;
    private bool _enumerated;

    public BluetoothSource(Dispatcher ui)
    {
        _ui = ui;
        _batteryTimer = new DispatcherTimer(BatteryInterval, DispatcherPriority.Background, (_, _) => ReadBatteries(), ui);
        _batteryTimer.Stop();
    }

    /// <summary>A device connected, disconnected, or its battery changed.</summary>
    public event Action? Changed;

    /// <summary>A device connected or disconnected (after start; not the ones already connected).</summary>
    public event Action<BluetoothDeviceInfo>? ConnectionChanged;

    /// <summary>A connected device's battery fell to <see cref="LowBattery"/>% or below (once per connection).</summary>
    public event Action<BluetoothDeviceInfo>? BatteryLow;

    public IReadOnlyList<BluetoothDeviceInfo> Connected =>
        _devices.Values.Where(d => d.Connected).Select(d => d.Info).OrderBy(d => d.Name).ToList();

    public void Start()
    {
        try
        {
            _watcher = DeviceInformation.CreateWatcher(Selector, [ConnectedKey, ContainerKey, MajorKey, MinorKey],
                DeviceInformationKind.AssociationEndpoint);
            _watcher.Added += (_, info) => _ui.BeginInvoke(() => OnAdded(info));
            _watcher.Updated += (_, update) => _ui.BeginInvoke(() => OnUpdated(update));
            _watcher.Removed += (_, update) => _ui.BeginInvoke(() =>
            {
                if (_devices.Remove(update.Id))
                    Changed?.Invoke();
            });
            _watcher.EnumerationCompleted += (_, _) => _ui.BeginInvoke(() =>
            {
                _enumerated = true;
                Log.Info($"bluetooth: {_devices.Count} paired, {_devices.Values.Count(d => d.Connected)} connected");
                ReadBatteries();
            });
            _watcher.Start();
        }
        catch (Exception ex)
        {
            Log.Warn($"bluetooth unavailable: {ex.Message}");
        }
    }

    public void Stop()
    {
        _batteryTimer.Stop();
        try
        {
            if (_watcher?.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                _watcher.Stop();
        }
        catch (Exception ex)
        {
            Log.Warn($"bluetooth watcher couldn't stop: {ex.Message}");
        }
    }

    private void OnAdded(DeviceInformation info)
    {
        var (kind, glyph) = KindOf(info);
        _devices[info.Id] = new Device(info.Id, string.IsNullOrWhiteSpace(info.Name) ? "Bluetooth device" : info.Name, kind, glyph)
        {
            Connected = Bool(info.Properties, ConnectedKey),
            Announced = Bool(info.Properties, ConnectedKey),
            Container = info.Properties.TryGetValue(ContainerKey, out var c) && c is Guid g ? g : null,
        };
        if (_enumerated)
            Changed?.Invoke();
    }

    private void OnUpdated(DeviceInformationUpdate update)
    {
        if (!_devices.TryGetValue(update.Id, out var device) || !update.Properties.TryGetValue(ConnectedKey, out var value) || value is not bool connected)
            return;
        if (device.Connected == connected)
            return;
        device.Connected = connected;
        if (!connected)
        {
            device.Battery = null;
            device.LowAlerted = false;
        }
        Changed?.Invoke();
        // Wait for the state to settle before announcing it; a quick reconnect says nothing.
        var timer = new DispatcherTimer(Settle, DispatcherPriority.Normal, (sender, _) =>
        {
            ((DispatcherTimer)sender!).Stop();
            if (device.Connected == device.Announced || !_devices.ContainsValue(device))
                return;
            device.Announced = device.Connected;
            Log.Info($"bluetooth {(device.Connected ? "connected" : "disconnected")}: {device.Kind}");
            if (device.Connected)
                ReadBattery(device, announce: true);
            else
                ConnectionChanged?.Invoke(device.Info);
        }, _ui);
        timer.Start();
    }

    private void ReadBatteries()
    {
        var connected = _devices.Values.Where(d => d.Connected).ToList();
        foreach (var device in connected)
            ReadBattery(device, announce: false);
        if (connected.Count > 0)
            _batteryTimer.Start();
        else
            _batteryTimer.Stop();
    }

    /// <summary>Reads the battery from the device's nodes (same container); then announces the connection if asked.</summary>
    private async void ReadBattery(Device device, bool announce)
    {
        if (device.Container is Guid container)
        {
            try
            {
                var nodes = await DeviceInformation.FindAllAsync($"System.Devices.ContainerId:=\"{{{container}}}\"", [BatteryKey],
                    DeviceInformationKind.Device);
                var battery = nodes.Select(n => n.Properties.TryGetValue(BatteryKey, out var v) ? v : null)
                    .Where(v => v is byte or int or uint).Select(v => (int?)Convert.ToInt32(v)).FirstOrDefault();
                if (battery != device.Battery)
                {
                    device.Battery = battery;
                    Changed?.Invoke();
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"bluetooth battery couldn't be read: {ex.Message}");
            }
        }
        if (announce)
            ConnectionChanged?.Invoke(device.Info);
        if (device.Connected && device.Battery <= LowBattery && !device.LowAlerted)
        {
            device.LowAlerted = true;
            Log.Info($"bluetooth battery low: {device.Kind} {device.Battery}%");
            BatteryLow?.Invoke(device.Info);
        }
        if (announce)
            _batteryTimer.Start();
    }

    private static bool Bool(IReadOnlyDictionary<string, object> properties, string key) =>
        properties.TryGetValue(key, out var value) && value is true;

    /// <summary>The device's kind from its Bluetooth class (classic) or, failing that, its name.</summary>
    private static (string Kind, string Glyph) KindOf(DeviceInformation info)
    {
        var major = info.Properties.TryGetValue(MajorKey, out var ma) && ma is byte or uint ? Convert.ToInt32(ma) : -1;
        var minor = info.Properties.TryGetValue(MinorKey, out var mi) && mi is byte or uint ? Convert.ToInt32(mi) : -1;
        var name = info.Name?.ToLowerInvariant() ?? "";
        return major switch
        {
            2 => ("Phone", ""),
            4 when minor is 5 => ("Speaker", ""),
            4 => ("Headphones", ""),
            5 when (minor & 0x20) != 0 => ("Mouse", ""),
            5 when (minor & 0x10) != 0 => ("Keyboard", ""),
            _ when name.Contains("mouse") || name.StartsWith("mx ") => ("Mouse", ""),
            _ when name.Contains("keyboard") || name.StartsWith("keys") => ("Keyboard", ""),
            _ when name.Contains("buds") || name.Contains("headphone") || name.Contains("headset") || name.Contains("airpods") => ("Headphones", ""),
            _ when name.Contains("controller") => ("Controller", ""),
            _ => ("Device", ""),
        };
    }

    private sealed class Device(string id, string name, string kind, string glyph)
    {
        public bool Connected { get; set; }

        /// <summary>The state last announced (or found at start), so flips back and forth stay quiet.</summary>
        public bool Announced { get; set; }

        public Guid? Container { get; init; }
        public int? Battery { get; set; }
        public bool LowAlerted { get; set; }

        public BluetoothDeviceInfo Info => new(id, name, kind, glyph, Connected, Battery);
        public string Kind => kind;
    }
}
