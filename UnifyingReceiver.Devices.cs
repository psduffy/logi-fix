using System.Text;

namespace UnifyTool;

/// <summary>
/// Commands relayed through the receiver to a paired device (device index = slot 1-6). The receiver
/// forwards these over the radio and relays the answer; it does not interpret them.
/// </summary>
internal sealed partial class UnifyingReceiver
{
    // ---- HID++ 2.0 -----------------------------------------------------------------------------------
    // A HID++ 2.0 device publishes a table of "features", each a 16-bit ID with a fixed meaning
    // (0x1000 = battery status, 0x4301 = solar dashboard, ...). The table is per device: Root (0x0000)
    // is always at index 0, and Root.GetFeature(id) tells you where any other feature sits on *this*
    // device. Requests then address [feature index, function number].
    private const byte RootIndex = 0x00;
    private const byte Hidpp20Error = 0xFF; // b2 = 0xFF marks an error; b3/b4 echo the failed request

    // Low nibble of b3 in every request; replies echo it back. Any value 1-15 works. Zero is reserved for
    // events the device sends on its own, which is how notifications are told apart from replies, and
    // how two programs talking to the same device can tell their replies apart (HID++ 1.0 can't).
    private const byte SoftwareId = 0x0B;

    private const ushort FeatureSetId = 0x0001;
    private const ushort BatteryStatusId = 0x1000;
    private const ushort UnifiedBatteryId = 0x1004;
    private const ushort SolarDashboardId = 0x4301;

    // ---- Commands ------------------------------------------------------------------------------------

    public void Features(byte slot)
    {
        CheckSlot(slot);
        var version = GetProtocolVersion(slot);
        if (version is not var (major, minor))
        {
            Console.WriteLine(Unreachable(slot));
            return;
        }

        Console.WriteLine($"slot {slot}: HID++ {major}.{minor}");
        if (major < 2)
        {
            Console.WriteLine("  HID++ 1.0 device: it has no feature table and is driven through numbered\n" +
                              "  registers instead, the same way this tool drives the receiver.");
            return;
        }

        if (GetFeatureIndex(slot, FeatureSetId) is not byte featureSet)
        {
            Console.WriteLine("  The device does not expose FeatureSet (0x0001), so its table can't be listed.");
            return;
        }

        int count = FeatureRequest(slot, featureSet, 0x0)[4]; // FeatureSet.GetCount; Root is not counted
        Console.WriteLine("  index  feature  ver  flags      name");
        Console.WriteLine("  0x00   0x0000        -          Root");
        for (int i = 1; i <= count; i++)
        {
            byte[] r = FeatureRequest(slot, featureSet, 0x1, (byte)i); // FeatureSet.GetFeatureID(index)
            ushort id = (ushort)((r[4] << 8) | r[5]);
            Console.WriteLine($"  0x{i:X2}   0x{id:X4}   {r[7],3}  {FeatureFlags(r[6]),-9}  {FeatureName(id)}");
        }
    }

    public void Battery()
    {
        List<PairedDevice> devices = ReadPairingTable();
        if (devices.Count == 0)
        {
            Console.WriteLine("(no paired devices)");
            return;
        }

        foreach (PairedDevice d in devices)
        {
            Console.WriteLine($"slot {d.Slot}: {KindName(d.Kind)} \"{d.Name}\" (wpid {d.Wpid:X4})");
            try
            {
                var version = GetProtocolVersion(d.Slot);
                if (version is not var (major, minor))
                {
                    Console.WriteLine("  " + Unreachable(d.Slot));
                    continue;
                }

                Console.WriteLine($"  HID++ {major}.{minor}");
                if (major < 2) Hidpp10Battery(d.Slot);
                else Hidpp20Battery(d.Slot);
            }
            catch (Exception ex) when (ex is HidppException or TimeoutException)
            {
                Console.WriteLine($"  {ex.Message}");
            }
        }
    }

    public void Solar(byte slot, byte count)
    {
        CheckSlot(slot);
        var version = GetProtocolVersion(slot);
        if (version is not var (major, _))
        {
            Console.WriteLine(Unreachable(slot));
            return;
        }

        if (major < 2 || GetFeatureIndex(slot, SolarDashboardId) is not byte solar)
        {
            Console.WriteLine($"slot {slot} has no solar dashboard feature (0x4301).");
            return;
        }

        Console.WriteLine($"Requesting {count} reports, one every 2 s. Cover the panel with your hand, then put it\n" +
                          "under a lamp, and watch the lux column move.");
        CollectSolarReports(slot, solar, count, periodSeconds: 2,
                            report => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {report}"));
    }

    // ---- HID++ 2.0 plumbing --------------------------------------------------------------------------

    private byte[] FeatureRequest(byte slot, byte featureIndex, byte function,
                                  byte p0 = 0, byte p1 = 0, byte p2 = 0, int timeoutMs = 2000)
    {
        byte functionAndSoftwareId = (byte)((function << 4) | SoftwareId);
        return Transact(slot, featureIndex, functionAndSoftwareId, p0, p1, p2,
                        r => r[2] == featureIndex && r[3] == functionAndSoftwareId, timeoutMs);
    }

    /// <summary>
    /// Root.GetProtocolVersion, which doubles as the HID++ "ping". Returns null if the device didn't answer
    /// (asleep, switched off, or out of range).
    /// </summary>
    private (int Major, int Minor)? GetProtocolVersion(byte slot)
    {
        byte ping = (byte)Random.Shared.Next(1, 256);
        try
        {
            byte[] r = FeatureRequest(slot, RootIndex, 0x1, 0x00, 0x00, ping, timeoutMs: 3000);
            return (r[4], r[5]); // r[6] echoes the ping byte
        }
        // To a HID++ 1.0 device, b2 = 0x00 is just an unknown sub-ID, so it answers with HID++ 1.0's
        // "invalid sub-ID" error. That rejection is itself the version answer.
        catch (HidppException ex) when (ex.Protocol == 1 && ex.Code == 0x01)
        {
            return (1, 0);
        }
        // "Connection failed" / "resource error" come from the receiver: it couldn't reach the device.
        catch (HidppException ex) when (ex.Protocol == 1 && ex.Code is 0x04 or 0x09)
        {
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>Root.GetFeature: where does feature <paramref name="featureId"/> sit on this device?</summary>
    private byte? GetFeatureIndex(byte slot, ushort featureId)
    {
        byte[] r = FeatureRequest(slot, RootIndex, 0x0, (byte)(featureId >> 8), (byte)featureId);
        return r[4] == 0 ? null : r[4]; // index 0 means "not present" (0 is Root's own index)
    }

    // ---- Battery -------------------------------------------------------------------------------------

    private void Hidpp10Battery(byte slot)
    {
        // HID++ 1.0 devices keep battery state in registers, read with the same GET_REGISTER the receiver
        // uses, just addressed to the slot. Which register a device implements varies by model.
        try
        {
            // Register 0x0D, battery charge: p0 = percent, high nibble of p2 = charging state.
            byte[] d = ReadShortRegister(slot, 0x0D);
            string state = (d[2] & 0xF0) switch
            {
                0x30 => "discharging", 0x50 => "recharging", 0x90 => "full", _ => $"state 0x{d[2]:X2}"
            };
            Console.WriteLine($"  battery: {d[0]}% ({state})   [register 0x0D]");
            return;
        }
        catch (HidppException) { }

        try
        {
            // Register 0x07, battery status: a coarse level only.
            byte[] d = ReadShortRegister(slot, 0x07);
            string level = d[0] switch { 7 => "full", 5 => "good", 3 => "low", 1 => "critical", _ => $"level {d[0]}" };
            Console.WriteLine($"  battery: {level}   [register 0x07]");
        }
        catch (HidppException ex)
        {
            Console.WriteLine($"  neither battery register answered ({ex.Message})");
        }
    }

    private void Hidpp20Battery(byte slot)
    {
        bool found = false;

        if (GetFeatureIndex(slot, SolarDashboardId) is byte solar)
        {
            found = true;
            int seen = 0;
            CollectSolarReports(slot, solar, count: 1, periodSeconds: 1, report =>
            {
                Console.WriteLine($"  solar dashboard (0x4301): {report}");
                seen++;
            });
            if (seen == 0) Console.WriteLine("  solar dashboard (0x4301): no report arrived (try --trace)");
        }

        if (GetFeatureIndex(slot, BatteryStatusId) is byte battery)
        {
            found = true;
            // GetBatteryLevelStatus: p0 = level %, p1 = next reportable level %, p2 = status
            byte[] r = FeatureRequest(slot, battery, 0x0);
            string status = r[6] switch
            {
                0 => "discharging", 1 => "recharging", 2 => "almost full", 3 => "full",
                4 => "slow recharge", 5 => "invalid battery", 6 => "thermal error", _ => $"status {r[6]}"
            };
            Console.WriteLine($"  battery status (0x1000): {r[4]}% ({status}), next level {r[5]}%");
        }

        if (GetFeatureIndex(slot, UnifiedBatteryId) is byte unified)
        {
            found = true;
            // GetStatus: p0 = state of charge %, p1 = level flags, p2 = charging status
            byte[] r = FeatureRequest(slot, unified, 0x1);
            string charging = r[6] switch
            {
                0 => "discharging", 1 => "charging", 2 => "slow charging", 3 => "charge complete",
                4 => "charging error", _ => $"status {r[6]}"
            };
            Console.WriteLine($"  unified battery (0x1004): {r[4]}% ({charging})");
        }

        if (!found)
            Console.WriteLine("  no battery feature this tool knows (0x1000, 0x1004, 0x4301); 'features' lists what it has");
    }

    // ---- Solar dashboard (0x4301) --------------------------------------------------------------------

    private readonly record struct SolarReport(int Kind, int ChargePercent, int Lux, int RawAdc, string Marker)
    {
        public override string ToString() => Kind switch
        {
            2 => "light-check button pressed",
            _ => $"charge {ChargePercent,3}%   light {(Kind == 1 ? $"{Lux,5} lux" : "  n/a    ")}   " +
                 $"ADC {RawAdc,5} (raw)" + (Marker == "GOOD" ? "" : $"   marker \"{Marker}\"")
        };
    }

    private void CollectSolarReports(byte slot, byte solarIndex, byte count, byte periodSeconds,
                                     Action<SolarReport> onReport)
    {
        // Function 0 asks the keyboard to emit `count` reports, one every `periodSeconds`. They arrive as
        // events (software ID 0) on the same feature index; the function nibble says which kind:
        //   0x00 battery only, 0x10 battery + light, 0x20 the keyboard's light-check button was pressed.
        // Event payload: p0 = charge %, p1..p2 = lux (big-endian), p3..p4 = raw ADC, p5..p8 = ASCII "GOOD".
        try { FeatureRequest(slot, solarIndex, 0x0, count, periodSeconds); }
        catch (TimeoutException) { /* no acknowledgement; the reports themselves are what matter */ }

        int received = 0;
        long deadline = Environment.TickCount64 + (count * periodSeconds + 5) * 1000L;
        while (received < count && Environment.TickCount64 < deadline)
        {
            byte[]? r = NextReport(250);
            if (r is null || r.Length < 13 || r[1] != slot || r[2] != solarIndex || (r[3] & 0x0F) != 0) continue;

            var report = new SolarReport(
                Kind: r[3] >> 4,
                ChargePercent: r[4],
                Lux: (r[5] << 8) | r[6],
                RawAdc: (r[7] << 8) | r[8],
                Marker: Encoding.ASCII.GetString(r, 9, 4));

            onReport(report);
            if (report.Kind is 0 or 1) received++;
        }
    }

    // ---- Decoding ------------------------------------------------------------------------------------

    private static string Unreachable(byte slot) =>
        $"slot {slot}: no answer. The device is asleep, switched off, or out of range; " +
        "press Shift or move the mouse and try again.";

    private static string FeatureFlags(byte type)
    {
        var flags = new List<string>();
        if ((type & 0x80) != 0) flags.Add("obsolete");
        if ((type & 0x40) != 0) flags.Add("hidden");
        if ((type & 0x20) != 0) flags.Add("eng");
        return flags.Count == 0 ? "-" : string.Join(',', flags);
    }

    // Names follow Solaar's feature table as I remember it; check unfamiliar IDs against its hidpp20 constants.
    private static readonly Dictionary<ushort, string> FeatureNames = new()
    {
        [0x0000] = "Root", [0x0001] = "Feature set", [0x0002] = "Feature info",
        [0x0003] = "Device firmware version", [0x0005] = "Device name and type",
        [0x0007] = "Device friendly name", [0x0020] = "Configuration change",
        [0x00C0] = "DFU control", [0x00D0] = "DFU",
        [0x1000] = "Battery status", [0x1001] = "Battery voltage", [0x1004] = "Unified battery",
        [0x1814] = "Change host", [0x1815] = "Hosts info", [0x1981] = "Backlight",
        [0x1B00] = "Reprogrammable keys", [0x1B04] = "Reprogrammable keys v4",
        [0x1D4B] = "Wireless device status",
        [0x2100] = "Vertical scrolling", [0x2110] = "SmartShift", [0x2120] = "Hi-res scrolling",
        [0x2121] = "Hi-res wheel", [0x2200] = "Mouse pointer", [0x2201] = "Adjustable DPI",
        [0x40A0] = "Fn inversion", [0x40A2] = "New Fn inversion", [0x4100] = "Encryption",
        [0x4301] = "Solar dashboard", [0x4520] = "Keyboard layout", [0x8060] = "Report rate",
    };

    private static string FeatureName(ushort id) => FeatureNames.GetValueOrDefault(id, "(not in this table)");
}
