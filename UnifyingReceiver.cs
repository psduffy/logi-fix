using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace UnifyTool;

/// <summary>One occupied slot in the receiver's pairing table.</summary>
internal sealed record PairedDevice(byte Slot, int Kind, int Wpid, string Serial, string Name, int ReportIntervalMs);

/// <summary>
/// Transport, plus the HID++ 1.0 commands addressed to the receiver itself (device index 0xFF).
/// Commands relayed through the receiver to paired devices are in UnifyingReceiver.Devices.cs.
/// </summary>
internal sealed partial class UnifyingReceiver : IDisposable
{
    // ---- HID++ framing (shared by 1.0 and 2.0) ---------------------------------------------------------
    // Short report: [0x10, deviceIndex, b2, b3, p0, p1, p2]          7 bytes incl. report ID
    // Long report:  [0x11, deviceIndex, b2, b3, p0 ... p15]          20 bytes incl. report ID
    //   HID++ 1.0: b2 = sub-ID,        b3 = register address
    //   HID++ 2.0: b2 = feature index, b3 = (function << 4) | software ID
    private const byte ShortReportId = 0x10;
    private const byte LongReportId = 0x11;
    private const byte ReceiverIndex = 0xFF; // 0xFF addresses the receiver itself; 0x01-0x06 are paired slots

    // HID++ 1.0 sub-IDs below 0x80 are notifications; 0x80 and up are register access.
    private const byte SetRegister = 0x80;
    private const byte GetRegister = 0x81;
    private const byte GetLongRegister = 0x83;
    private const byte Hidpp10Error = 0x8F; // [0x10, idx, 0x8F, b2, b3, errorCode, 0x00]

    private const byte NotifDeviceDisconnect = 0x40;
    private const byte NotifDeviceConnect = 0x41;
    private const byte NotifPairingLock = 0x4A;

    // Receiver registers
    private const byte RegNotificationFlags = 0x00; // 24-bit big-endian flag word
    private const byte RegConnectionState = 0x02;   // read: p1 = paired-device count; write 0x02: replay 0x41s
    private const byte RegPairing = 0xB2;           // p0: 0x01 open lock, 0x02 close lock, 0x03 unpair slot p1
    private const byte RegPairingInfo = 0xB5;       // long register; p0 selects the record (see ReadPairingTable)

    private readonly SafeFileHandle _shortWrite;
    private readonly SafeFileHandle _shortRead;
    private readonly SafeFileHandle _longRead;
    private readonly bool _trace;

    // Filled by the two reader threads. Deliberately never disposed: a reader thread may still be
    // returning from ReadFile during shutdown, and Add() on a disposed collection would throw on that thread.
    private readonly BlockingCollection<byte[]> _inbox = new();

    // Reports that arrived while Transact() was waiting for a specific reply (main thread only).
    private readonly Queue<byte[]> _deferred = new();

    private byte[]? _savedNotificationFlags;

    public string Description { get; }

    private UnifyingReceiver(HidCollection shortCol, HidCollection longCol, bool trace)
    {
        _trace = trace;

        // Two handles to the short collection: one parked in a blocking ReadFile, one for writing.
        // A handle opened without FILE_FLAG_OVERLAPPED is a synchronous file object, and the I/O manager
        // serializes all requests on a synchronous file object. A WriteFile on the reading handle would
        // queue behind the pending ReadFile until the receiver happened to send something.
        _shortWrite = Native.OpenHid(shortCol.Path, Native.GENERIC_WRITE);
        _shortRead = Native.OpenHid(shortCol.Path, Native.GENERIC_READ);
        _longRead = Native.OpenHid(longCol.Path, Native.GENERIC_READ);

        StartReader(_shortRead, shortCol.InputLength, "hidpp-short-reader");
        StartReader(_longRead, longCol.InputLength, "hidpp-long-reader");

        Description = $"046D:{shortCol.ProductId:X4}";
        if (trace)
        {
            Console.WriteLine($"short collection (report 0x10): {shortCol.Path}");
            Console.WriteLine($"long  collection (report 0x11): {longCol.Path}");
        }
    }

    public static UnifyingReceiver? Open(List<HidCollection> collections, bool trace)
    {
        // The receiver's HID++ interface has a report descriptor with three top-level collections in
        // vendor usage page 0xFF00: usage 1 (report 0x10), usage 2 (report 0x11), usage 4 (DJ reports).
        // hidclass.sys turns each top-level collection into its own PDO with its own interface path
        // (...&col01, &col02, &col03), so short and long reports travel through different handles.
        var unifying = collections
            .Where(c => c.VendorId == 0x046D && c.ProductId is 0xC52B or 0xC532 && c.UsagePage == 0xFF00)
            .ToList();

        var shortCols = unifying.Where(c => c.Usage == 0x0001 && c.OutputLength == 7).ToList();
        var longCols = unifying.Where(c => c.Usage == 0x0002 && c.InputLength == 20).ToList();
        if (shortCols.Count == 0 || longCols.Count == 0) return null;

        if (shortCols.Count > 1)
            Console.WriteLine("Note: more than one Unifying receiver is plugged in; using the first one found.");

        return new UnifyingReceiver(shortCols[0], longCols[0], trace);
    }

    // ---- Receiver commands ---------------------------------------------------------------------------

    public void List()
    {
        byte[] connection = ReadShortRegister(ReceiverIndex, RegConnectionState);
        Console.WriteLine($"Receiver {Description}: {connection[1]} paired device(s)");

        List<PairedDevice> devices = ReadPairingTable();
        if (devices.Count == 0)
        {
            Console.WriteLine("  (no paired devices)");
            return;
        }

        // Ask the receiver to replay a 0x41 "device connection" notification for every paired slot.
        // This reports the receiver's current view of each radio link.
        EnableWirelessNotifications();
        WriteShortRegister(ReceiverIndex, RegConnectionState, 0x02, 0x00, 0x00);

        var link = new Dictionary<byte, string>();
        long deadline = Environment.TickCount64 + 1500;
        while (Environment.TickCount64 < deadline)
        {
            byte[]? r = NextReport(100);
            if (r is not null && r[2] == NotifDeviceConnect)
                link[r[1]] = DescribeConnectFlags(r[4]);
        }

        foreach (PairedDevice d in devices)
            Console.WriteLine($"  {Format(d)}\n           link: {link.GetValueOrDefault(d.Slot, "no 0x41 received")}");

        Console.WriteLine("\n'link not established' can simply mean the device is asleep. Press a key or move the\n" +
                          "mouse, then run 'list' again, or use 'listen' and watch the link come up live.");
    }

    public void Pair(byte timeoutSeconds)
    {
        EnableWirelessNotifications();
        Console.WriteLine($"Opening pairing lock for {timeoutSeconds} s. Switch the device OFF, then ON.");
        WriteShortRegister(ReceiverIndex, RegPairing, 0x01, 0x00, timeoutSeconds);

        bool sawNewConnection = false;
        long deadline = Environment.TickCount64 + (timeoutSeconds + 5) * 1000L;
        try
        {
            while (Environment.TickCount64 < deadline)
            {
                byte[]? r = NextReport(250);
                if (r is null) continue;

                if (r[1] == ReceiverIndex && r[2] == NotifPairingLock)
                {
                    // 0x4A: address byte carries the lock state, p0 carries the pairing error code.
                    bool lockOpen = (r[3] & 0x01) != 0;
                    if (lockOpen)
                    {
                        Console.WriteLine("  0x4A lock OPEN: receiver is listening for pairing requests");
                        continue;
                    }

                    Console.WriteLine($"  0x4A lock CLOSED: {PairingErrorText(r[4])}");
                    if (r[4] == 0x00 && !sawNewConnection)
                        Console.WriteLine("  (closed with no error and no new device; another program may have closed it)");
                    return;
                }

                if (r[2] == NotifDeviceConnect)
                {
                    Console.WriteLine($"  0x41 slot {r[1]}: {DescribeConnect(r)}");
                    sawNewConnection = true;
                }
                else if (r[2] == NotifDeviceDisconnect)
                {
                    Console.WriteLine($"  0x40 slot {r[1]}: disconnected / unpaired");
                }
                else
                {
                    Console.WriteLine($"  other report: {Hex(r)}");
                }
            }

            Console.WriteLine("  No lock-closed notification before the deadline.");
        }
        finally
        {
            // Close the lock explicitly; if it already closed, the receiver may answer with an error. Ignore it.
            try { WriteShortRegister(ReceiverIndex, RegPairing, 0x02, 0x00, 0x00); } catch (HidppException) { }
        }
    }

    public void Unpair(byte slot)
    {
        CheckSlot(slot);

        Console.Write($"Unpair slot {slot}? That device stops working until it is paired again. Type 'yes': ");
        if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Cancelled.");
            return;
        }

        EnableWirelessNotifications();
        WriteShortRegister(ReceiverIndex, RegPairing, 0x03, slot, 0x00);

        long deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline)
        {
            byte[]? r = NextReport(100);
            if (r is not null && r[2] == NotifDeviceDisconnect && r[1] == slot)
            {
                Console.WriteLine($"  0x40 slot {slot}: unpaired");
                return;
            }
        }
        Console.WriteLine("  Command accepted; no 0x40 confirmation seen. Run 'list' to check.");
    }

    public void Listen()
    {
        EnableWirelessNotifications();

        using var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };

        WriteShortRegister(ReceiverIndex, RegConnectionState, 0x02, 0x00, 0x00); // replay current state first
        Console.WriteLine("Listening; Ctrl+C to stop. Power-cycle devices, or press a key / move the mouse to wake them.");
        Console.WriteLine("(Keystrokes and mouse motion themselves arrive on the receiver's other USB interfaces, not here.)");

        while (!stop.IsSet)
        {
            byte[]? r = NextReport(200);
            if (r is null) continue;
            Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  {Hex(r),-60}  {Describe(r)}");
        }
    }

    // ---- Receiver registers and pairing table --------------------------------------------------------

    private List<PairedDevice> ReadPairingTable()
    {
        var devices = new List<PairedDevice>();
        for (byte slot = 1; slot <= 6; slot++)
        {
            // Register 0xB5, record 0x20+n-1: pairing info. data[0] echoes the record selector.
            //   data[2] = report interval (ms), data[3..4] = wireless PID (big-endian), data[7] & 0x0F = kind
            byte[] info;
            try { info = ReadLongRegister(ReceiverIndex, RegPairingInfo, (byte)(0x20 + slot - 1)); }
            catch (HidppException) { continue; }

            int wpid = (info[3] << 8) | info[4];
            if (wpid == 0) continue;

            devices.Add(new PairedDevice(slot, info[7] & 0x0F, wpid, ReadSerial(slot), ReadName(slot), info[2]));
        }
        return devices;
    }

    private string ReadSerial(byte slot)
    {
        try
        {
            byte[] d = ReadLongRegister(ReceiverIndex, RegPairingInfo, (byte)(0x30 + slot - 1)); // data[1..4]
            return Convert.ToHexString(d, 1, 4);
        }
        catch (HidppException) { return "?"; }
    }

    private string ReadName(byte slot)
    {
        try
        {
            byte[] d = ReadLongRegister(ReceiverIndex, RegPairingInfo, (byte)(0x40 + slot - 1)); // data[1] = length
            int length = Math.Min((int)d[1], d.Length - 2);
            return Encoding.ASCII.GetString(d, 2, length);
        }
        catch (HidppException) { return "?"; }
    }

    private void EnableWirelessNotifications()
    {
        if (_savedNotificationFlags is not null) return;

        // Read-modify-write, so flags another program set (e.g. "software present") survive,
        // and so Dispose() can put the register back exactly as it was.
        byte[] flags = ReadShortRegister(ReceiverIndex, RegNotificationFlags);
        _savedNotificationFlags = flags;

        if ((flags[1] & 0x01) == 0) // 0x000100 = wireless (device connect/disconnect) notifications
            WriteShortRegister(ReceiverIndex, RegNotificationFlags, flags[0], (byte)(flags[1] | 0x01), flags[2]);
    }

    private void RestoreNotificationFlags()
    {
        if (_savedNotificationFlags is not { } f) return;
        _savedNotificationFlags = null;
        try { WriteShortRegister(ReceiverIndex, RegNotificationFlags, f[0], f[1], f[2]); }
        catch (Exception ex) when (ex is HidppException or TimeoutException or Win32Exception) { }
    }

    // ---- HID++ 1.0 register access (receiver, or a HID++ 1.0 device by slot) ------------------------

    private byte[] RegisterRequest(byte device, byte subId, byte address, byte p0 = 0, byte p1 = 0, byte p2 = 0) =>
        Transact(device, subId, address, p0, p1, p2,
                 r => r[2] == subId && r[3] == address &&
                      (subId != GetLongRegister || (r[0] == LongReportId && r[4] == p0)));

    private byte[] ReadShortRegister(byte device, byte register) =>
        RegisterRequest(device, GetRegister, register)[4..7];

    private void WriteShortRegister(byte device, byte register, byte p0, byte p1, byte p2) =>
        RegisterRequest(device, SetRegister, register, p0, p1, p2);

    private byte[] ReadLongRegister(byte device, byte register, byte selector) =>
        RegisterRequest(device, GetLongRegister, register, selector)[4..20]; // short request, long reply

    // ---- Transport -----------------------------------------------------------------------------------

    private void StartReader(SafeFileHandle handle, int reportLength, string name)
    {
        var thread = new Thread(() =>
        {
            // hidclass.sys keeps a ring buffer of input reports per open handle (32 by default) and
            // completes this ReadFile with exactly one report, report ID in byte 0.
            var buffer = new byte[reportLength];
            while (Native.ReadFile(handle, buffer, buffer.Length, out int read, IntPtr.Zero))
            {
                if (read > 0) _inbox.Add(buffer[..read]);
            }
            // ReadFile fails once the I/O is cancelled at shutdown or the receiver is unplugged.
        })
        { IsBackground = true, Name = name };
        thread.Start();
    }

    private void Send(byte device, byte b2, byte b3, byte p0, byte p1, byte p2)
    {
        byte[] report = [ShortReportId, device, b2, b3, p0, p1, p2];
        if (_trace) Console.WriteLine($"    -> {Hex(report)}");

        if (!Native.WriteFile(_shortWrite, report, report.Length, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "WriteFile to the HID++ short collection failed");
    }

    /// <summary>
    /// Send one short request and wait for the report that <paramref name="isReply"/> accepts, or for an
    /// error report that names this request. Anything else that arrives meanwhile is kept for NextReport.
    /// </summary>
    private byte[] Transact(byte device, byte b2, byte b3, byte p0, byte p1, byte p2,
                            Func<byte[], bool> isReply, int timeoutMs = 2000)
    {
        Send(device, b2, b3, p0, p1, p2);

        var unrelated = new List<byte[]>();
        long deadline = Environment.TickCount64 + timeoutMs;
        try
        {
            while (true)
            {
                int remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
                if (!_inbox.TryTake(out byte[]? r, remaining))
                    throw new TimeoutException($"No reply from device 0x{device:X2} to request {b2:X2} {b3:X2}");
                if (_trace) Console.WriteLine($"    <- {Hex(r)}");

                if (r.Length >= 7 && r[1] == device)
                {
                    if (isReply(r)) return r;

                    // HID++ 1.0 error. The receiver also uses this form to say it couldn't reach a device,
                    // and a HID++ 1.0 device uses it to reject a HID++ 2.0 request it doesn't understand.
                    if (r[2] == Hidpp10Error && r[3] == b2 && r[4] == b3)
                        throw new HidppException(1, r[5], $"device 0x{device:X2}, request {b2:X2} {b3:X2}");

                    // HID++ 2.0 error: [0x11, idx, 0xFF, featureIndex, function|swid, errorCode, ...]
                    if (r[2] == Hidpp20Error && r[3] == b2 && r[4] == b3)
                        throw new HidppException(2, r[5], $"device 0x{device:X2}, request {b2:X2} {b3:X2}");
                }

                unrelated.Add(r); // a notification or someone else's traffic; hand it to NextReport later
            }
        }
        finally
        {
            foreach (byte[] r in unrelated) _deferred.Enqueue(r);
        }
    }

    private byte[]? NextReport(int timeoutMs)
    {
        if (_deferred.Count > 0) return _deferred.Dequeue();
        if (!_inbox.TryTake(out byte[]? r, timeoutMs)) return null;
        if (_trace) Console.WriteLine($"    <- {Hex(r)}");
        return r;
    }

    // ---- Decoding ------------------------------------------------------------------------------------

    private static string Describe(byte[] r) => r[2] switch
    {
        NotifDeviceConnect => $"0x41 slot {r[1]}: {DescribeConnect(r)}",
        NotifDeviceDisconnect => $"0x40 slot {r[1]}: disconnected / unpaired",
        NotifPairingLock => $"0x4A lock {((r[3] & 1) != 0 ? "OPEN" : "CLOSED")}: {PairingErrorText(r[4])}",
        _ => ""
    };

    private static string DescribeConnect(byte[] r)
    {
        // 0x41: address = radio protocol, p0 = kind (low nibble) + link flags, p1..p2 = wpid LITTLE-endian
        // (the 0xB5 pairing record stores the same wpid big-endian; HID++ is not consistent about this)
        int wpid = r[5] | (r[6] << 8);
        string protocol = r[3] == 0x04 ? "Unifying" : $"protocol 0x{r[3]:X2}";
        return $"{protocol} {KindName(r[4] & 0x0F)}, wpid {wpid:X4}, {DescribeConnectFlags(r[4])}";
    }

    private static string DescribeConnectFlags(byte flags) =>
        ((flags & 0x40) == 0 ? "link established" : "link NOT established") +
        ((flags & 0x20) != 0 ? ", encrypted" : ", not encrypted");

    private static string PairingErrorText(byte code) => code switch
    {
        0x00 => "no error",
        0x01 => "timeout: no device was heard while the lock was open",
        0x02 => "device not supported by this receiver",
        0x03 => "too many devices: all 6 slots are in use",
        0x06 => "sequence timeout: a device started pairing but the exchange did not complete",
        _ => $"error 0x{code:X2}"
    };

    private static string KindName(int kind) => kind switch
    {
        1 => "keyboard", 2 => "mouse", 3 => "numpad", 4 => "presenter", 8 => "trackball", 9 => "touchpad",
        _ => $"kind {kind}"
    };

    private static string Format(PairedDevice d) =>
        $"slot {d.Slot}: {KindName(d.Kind),-9} wpid {d.Wpid:X4}  serial {d.Serial}  \"{d.Name}\"  " +
        $"report interval {d.ReportIntervalMs} ms";

    private static void CheckSlot(byte slot)
    {
        if (slot is < 1 or > 6) throw new ArgumentOutOfRangeException(nameof(slot), "slot must be 1-6");
    }

    private static string Hex(byte[] bytes) => string.Join(' ', bytes.Select(b => b.ToString("X2")));

    public void Dispose()
    {
        RestoreNotificationFlags();

        // The reader threads are blocked inside ReadFile. SafeHandle keeps the OS handle alive for the
        // duration of any P/Invoke using it, so Dispose alone would not close it; cancel the reads first.
        Native.CancelIoEx(_shortRead, IntPtr.Zero);
        Native.CancelIoEx(_longRead, IntPtr.Zero);

        _shortWrite.Dispose();
        _shortRead.Dispose();
        _longRead.Dispose();
    }
}

internal sealed class HidppException(int protocol, byte code, string context)
    : Exception($"{context}: {Text(protocol, code)} (HID++ {protocol}.0 error 0x{code:X2})")
{
    public int Protocol { get; } = protocol;
    public byte Code { get; } = code;

    private static string Text(int protocol, byte code) => protocol == 1
        ? code switch
        {
            0x01 => "invalid sub-ID", 0x02 => "invalid address", 0x03 => "invalid value",
            0x04 => "connection failed", 0x05 => "too many devices", 0x06 => "already exists",
            0x07 => "busy", 0x08 => "unknown device", 0x09 => "resource error",
            0x0A => "request unavailable", 0x0B => "invalid parameter value", 0x0C => "wrong PIN code",
            _ => "unknown error"
        }
        : code switch
        {
            0x01 => "unknown", 0x02 => "invalid argument", 0x03 => "out of range", 0x04 => "hardware error",
            0x05 => "Logitech internal", 0x06 => "invalid feature index", 0x07 => "invalid function",
            0x08 => "busy", 0x09 => "unsupported",
            _ => "unknown error"
        };
}
