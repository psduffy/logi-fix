// UnifyTool — a minimal, dependency-free HID++ client for Logitech Unifying receivers and their devices.
//
// Talks to the receiver's vendor-defined HID collections (usage page 0xFF00) through the stock
// Windows HID class driver (hidclass.sys over hidusb.sys). No kernel driver, no Logitech software.
//
// Files, arranged by protocol layer:
//   Program.cs                    command-line entry point
//   UnifyingReceiver.cs           transport (HID collections, reader threads, request/reply matching)
//                                 and HID++ 1.0 commands addressed to the receiver itself
//   UnifyingReceiver.Devices.cs   commands relayed *through* the receiver to paired devices:
//                                 HID++ 1.0 device registers and HID++ 2.0 features
//   Native.cs                     Win32 / hid.dll / cfgmgr32.dll interop and HID enumeration
//
// Usage:
//   UnifyTool list                   pairing table (slots 1-6) plus each device's live link state
//   UnifyTool pair [seconds]         open the pairing lock (default 30 s); then switch the device OFF and ON
//   UnifyTool unpair <slot>          remove the device in slot 1-6 (asks for confirmation)
//   UnifyTool listen                 print every HID++ report the receiver sends, until Ctrl+C
//   UnifyTool features <slot>        protocol version and, for HID++ 2.0 devices, the full feature table
//   UnifyTool battery                battery state of every paired device that answers
//   UnifyTool solar <slot> [count]   stream solar-keyboard reports (charge, lux) every 2 s; default 15
//   add --trace to any command to hex-dump every report sent and received
//
// Wireless devices sleep within seconds and a sleeping device doesn't answer. Press Shift on the
// keyboard or nudge the mouse right before running features / battery / solar.
//
// Protocol knowledge comes from community reverse engineering plus partially published Logitech docs.
// The clearest references to read alongside this code:
//   - ltunify (github.com/Lekensteyn/ltunify): a few hundred lines of C doing the pairing part on Linux
//   - Solaar (github.com/pwr-Solaar/Solaar): lib/logitech_receiver/ (base.py, hidpp10.py, hidpp20.py,
//     notifications.py), including the K750 solar handling
//   - Linux kernel: drivers/hid/hid-logitech-dj.c and hid-logitech-hidpp.c
//
// Quit Logitech Options / Options+ / Unifying Software (and any background agent) before running.
// HID input reports are delivered to every open handle, and HID++ 1.0 has no transaction ID, so two
// programs talking to the receiver at once can see each other's replies.

using System.ComponentModel;

namespace UnifyTool;

internal static class Program
{
    private static int Main(string[] rawArgs)
    {
        bool trace = rawArgs.Contains("--trace", StringComparer.OrdinalIgnoreCase);
        string[] args = rawArgs.Where(a => !a.Equals("--trace", StringComparison.OrdinalIgnoreCase)).ToArray();
        string command = args.Length > 0 ? args[0].ToLowerInvariant() : "list";

        if (command is "help" or "-h" or "--help" or "/?")
        {
            PrintUsage();
            return 0;
        }

        List<HidCollection> collections = HidEnumerator.Enumerate();
        UnifyingReceiver? receiver = UnifyingReceiver.Open(collections, trace);

        if (receiver is null)
        {
            Console.Error.WriteLine("No Unifying receiver found (looked for 046D:C52B or 046D:C532, usage page FF00).");
            var logitech = collections.Where(c => c.VendorId == 0x046D).ToList();
            foreach (var c in logitech)
                Console.Error.WriteLine($"  Logitech HID collection: 046D:{c.ProductId:X4}  usage {c.UsagePage:X4}:{c.Usage:X4}");
            if (logitech.Any(c => c.ProductId == 0xC548))
                Console.Error.WriteLine("  046D:C548 is a Logi Bolt receiver. Bolt and Unifying are different radio protocols; " +
                                        "a K750 or M705 cannot pair to it.");
            return 1;
        }

        using (receiver)
        {
            try
            {
                switch (command)
                {
                    case "list":
                        receiver.List();
                        break;
                    case "pair":
                        receiver.Pair(args.Length > 1 ? byte.Parse(args[1]) : (byte)30);
                        break;
                    case "unpair" when args.Length > 1:
                        receiver.Unpair(byte.Parse(args[1]));
                        break;
                    case "listen":
                        receiver.Listen();
                        break;
                    case "features" when args.Length > 1:
                        receiver.Features(byte.Parse(args[1]));
                        break;
                    case "battery":
                        receiver.Battery();
                        break;
                    case "solar" when args.Length > 1:
                        receiver.Solar(byte.Parse(args[1]), args.Length > 2 ? byte.Parse(args[2]) : (byte)15);
                        break;
                    default:
                        PrintUsage();
                        return 2;
                }
            }
            catch (Exception ex) when (ex is HidppException or TimeoutException or Win32Exception
                                          or ArgumentException or FormatException or OverflowException)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
        }

        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            UnifyTool list                   pairing table and live link state
            UnifyTool pair [seconds]         open the pairing lock (default 30 s)
            UnifyTool unpair <slot>          remove the device in slot 1-6
            UnifyTool listen                 print every HID++ report until Ctrl+C
            UnifyTool features <slot>        protocol version and HID++ 2.0 feature table
            UnifyTool battery                battery state of every paired device that answers
            UnifyTool solar <slot> [count]   stream solar-keyboard reports every 2 s (default 15)
            Add --trace to hex-dump every report sent and received.
            """);
    }
}
