using System.Text;
using HidSharp;
using KST.InputProviders.Hidpp;

namespace KstHidProbe;

/// <summary>
/// The "hidpp" and "hidpp-listen" modes of the probe.
/// </summary>
internal static class HidppProbe {
    public const ushort FeatureGKeys = 0x8010;
    public const ushort FeatureMKeys = 0x8020;
    public const ushort FeatureMr = 0x8030;
    public const ushort FeatureWirelessStatus = 0x1D4B;

    private static readonly Dictionary<ushort, string> FeatureNames = new() {
        { 0x0000, "Root" },
        { 0x0001, "FeatureSet" },
        { 0x0002, "FeatureInfo" },
        { 0x0003, "DeviceFwVersion" },
        { 0x0005, "DeviceName" },
        { 0x0007, "DeviceFriendlyName" },
        { 0x0020, "ConfigChange" },
        { 0x0021, "UniqueIdentifier" },
        { 0x1000, "BatteryStatus" },
        { 0x1001, "BatteryVoltage" },
        { 0x1004, "UnifiedBattery" },
        { 0x1814, "ChangeHost" },
        { 0x1815, "HostsInfo" },
        { 0x18A1, "LedControl" },
        { 0x1B04, "ReprogControlsV4" },
        { 0x1D4B, "WirelessDeviceStatus" },
        { 0x4220, "LockKeyState" },
        { 0x4521, "KeyboardDisableKeys" },
        { 0x4522, "DisableKeysByUsage" },
        { 0x4530, "DualPlatform" },
        { 0x40A3, "FnInversion" },
        { 0x8010, "GKeys" },
        { 0x8020, "MKeys" },
        { 0x8030, "MR" },
        { 0x8040, "BrightnessControl" },
        { 0x8060, "ReportRate" },
        { 0x8061, "ExtendedReportRate" },
        { 0x8070, "ColorLedEffects" },
        { 0x8071, "RgbEffects" },
        { 0x8080, "PerKeyLighting" },
        { 0x8081, "PerKeyLightingV2" },
        { 0x8100, "OnboardProfiles" },
    };

    /// <summary>Discovery also asks the receiver itself (0xFF), to show that it speaks HID++ 1.0.</summary>
    private static byte[] SlotsFor(HidDevice dev) =>
        HidppChannel.IsReceiver(dev)
            ? new byte[] { 0xFF }.Concat(HidppChannel.CandidateSlots(dev)).ToArray()
            : HidppChannel.CandidateSlots(dev);

    private static string SafeName(HidDevice dev) => HidppChannel.ProductName(dev);

    /// <summary>
    /// Read-only: for every HID++ interface and every device slot behind it, print the
    /// protocol version, the device name and the full feature table. Nothing is changed
    /// on any device.
    /// </summary>
    public static void Discover() {
        var transports = HidppChannel.FindTransports();
        if (transports.Count == 0) {
            Console.WriteLine("No Logitech interface with 20-byte HID++ reports found.");
            return;
        }

        foreach (var (longDev, shortDev) in transports) {
            Console.WriteLine($"PID 0x{longDev.ProductID:X4}  \"{SafeName(longDev)}\"");
            Console.WriteLine($"  long : {longDev.DevicePath}");
            Console.WriteLine($"  short: {shortDev?.DevicePath ?? "<none>"}");

            HidppChannel channel;
            try {
                channel = new HidppChannel(longDev, shortDev);
            }
            catch (Exception ex) {
                Console.WriteLine($"  could not open: {ex.Message}\n");
                continue;
            }

            using (channel) {
                foreach (var slot in SlotsFor(longDev))
                    DiscoverSlot(channel, slot);
            }
            Console.WriteLine();
        }
    }

    private static void DiscoverSlot(HidppChannel channel, byte dev) {
        var label = dev == 0xFF ? "device 0xFF (direct)" : $"slot 0x{dev:X2}";

        if (dev != 0xFF)
            Console.WriteLine($"  {label}: receiver says: {PairingInfo(channel, dev)}");

        (int Major, int Minor) version;
        try {
            try {
                version = channel.Ping(dev);
            }
            catch (HidppException ex) when (ex.IsTimeout) {
                // A sleeping Lightspeed device can take a while to answer the first request.
                channel.TimeoutMs = 3000;
                try { version = channel.Ping(dev); }
                finally { channel.TimeoutMs = 400; }
            }
        }
        catch (HidppException ex) {
            var hint = ex.IsV1 && ex.Code == 0x01 && dev == 0xFF ? " (the receiver itself, HID++ 1.0)"
                     : ex.IsV1 && ex.Code == 0x08 ? " (nothing paired here)"
                     : ex.IsV1 && ex.Code == 0x09 ? " (not reachable: nothing paired, asleep or off)"
                     : ex.IsTimeout ? " (paired device did not answer: press a key to wake it and retry)"
                     : "";
            Console.WriteLine($"  {label}: {ex.Message}{hint}");
            return;
        }
        catch (Exception ex) {
            Console.WriteLine($"  {label}: write failed: {ex.Message}");
            return;
        }

        Console.WriteLine($"  {label}: HID++ {version.Major}.{version.Minor}");

        try {
            Console.WriteLine($"    name: {channel.GetName(dev) ?? "<no 0x0005 feature>"}");
        }
        catch (Exception ex) {
            Console.WriteLine($"    name: <{ex.Message}>");
        }

        List<(byte Index, ushort Id, byte Flags)> features;
        try {
            features = channel.GetFeatures(dev);
        }
        catch (Exception ex) {
            Console.WriteLine($"    features: <{ex.Message}>");
            return;
        }

        Console.WriteLine($"    features ({features.Count}):");
        foreach (var (index, id, flags) in features) {
            var name = FeatureNames.TryGetValue(id, out var n) ? n : "";
            var extra = "";
            if (id is FeatureGKeys or FeatureMKeys) {
                try { extra = $"  count={channel.Request(dev, index, 0)[0]}"; }
                catch (Exception ex) { extra = $"  count=<{ex.Message}>"; }
            }
            var marker = id is FeatureGKeys or FeatureMKeys or FeatureMr ? "   <-- macro keys" : "";
            var hidden = (flags & 0x40) != 0 ? " hidden" : "";
            var obsolete = (flags & 0x80) != 0 ? " obsolete" : "";
            Console.WriteLine($"      [0x{index:X2}] 0x{id:X4} {name}{hidden}{obsolete}{extra}{marker}");
        }
    }

    /// <summary>
    /// Finds the first device with the G-key feature (or the one named by pid/slot), turns on
    /// G-key software control, and prints every report until Ctrl+C or the time limit.
    /// Software control is turned off again on exit, so the G-keys go back to onboard mode.
    ///
    /// Arguments: [pid hex] [slot hex] [--for seconds]
    /// </summary>
    public static void Listen(string[] args) {
        int? pid = null;
        byte? slot = null;
        int? seconds = null;
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++) {
            if (args[i] == "--for" && i + 1 < args.Length)
                seconds = int.Parse(args[++i]);
            else
                positional.Add(args[i]);
        }
        if (positional.Count > 0)
            pid = Convert.ToInt32(positional[0].Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);
        if (positional.Count > 1)
            slot = Convert.ToByte(positional[1].Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);

        HidppChannel? channel = null;
        byte dev = 0;
        byte fiG = 0;
        foreach (var (longDev, shortDev) in HidppChannel.FindTransports()) {
            if (pid != null && longDev.ProductID != pid)
                continue;

            HidppChannel c;
            try { c = new HidppChannel(longDev, shortDev); }
            catch { continue; }

            foreach (var s in slot != null ? new[] { slot.Value } : SlotsFor(longDev)) {
                try {
                    var fi = c.GetFeatureIndex(s, FeatureGKeys);
                    if (fi != 0) {
                        channel = c;
                        dev = s;
                        fiG = fi;
                        break;
                    }
                }
                catch {
                    // No device in this slot, or not HID++ 2.0.
                }
            }

            if (channel != null)
                break;
            c.Dispose();
        }

        if (channel == null) {
            Console.WriteLine("No device with the G-key feature (0x8010) answered. Run `KstHidProbe hidpp` to see what is there.");
            return;
        }

        using (channel) {
            byte fiM = TryIndex(channel, dev, FeatureMKeys);
            byte fiMr = TryIndex(channel, dev, FeatureMr);
            byte fiWs = TryIndex(channel, dev, FeatureWirelessStatus);
            string name;
            try { name = channel.GetName(dev) ?? "?"; } catch { name = "?"; }

            Console.WriteLine($"Using \"{name}\" on PID 0x{channel.LongDevice.ProductID:X4}, device 0x{dev:X2}");
            Console.WriteLine($"  feature indexes: GKeys=0x{fiG:X2} MKeys=0x{fiM:X2} MR=0x{fiMr:X2} WirelessStatus=0x{fiWs:X2}");

            try {
                Console.WriteLine($"  G-key count: {channel.Request(dev, fiG, 0)[0]}");
            }
            catch (Exception ex) {
                Console.WriteLine($"  G-key count: <{ex.Message}>");
            }

            var enable = channel.Request(dev, fiG, 2, 0x01);
            Console.WriteLine($"  G-key software control ON (answer: {Hex(enable, 4)})");

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            if (seconds != null)
                cts.CancelAfter(TimeSpan.FromSeconds(seconds.Value));

            Console.WriteLine(seconds != null
                ? $"\nPress G-keys, M-keys and MR for {seconds} s. Let the keyboard sleep and wake it too.\n"
                : "\nPress G-keys, M-keys and MR. Let the keyboard sleep and wake it too. Ctrl+C to stop.\n");

            try {
                while (!cts.IsCancellationRequested) {
                    if (!channel.TryRead(out var r, 250))
                        continue;
                    Console.WriteLine($"  [{r.Length,2}]  {Hex(r, r.Length)} {Decode(r, dev, fiG, fiM, fiMr, fiWs)}");
                }
            }
            finally {
                try {
                    channel.Request(dev, fiG, 2, 0x00);
                    Console.WriteLine("\nG-key software control OFF (G-keys are back in onboard mode)");
                }
                catch (Exception ex) {
                    Console.WriteLine($"\nCould not turn software control off ({ex.Message}). Power-cycle the keyboard to reset it.");
                }
            }
        }
    }

    /// <summary>
    /// What the receiver remembers about a slot: register 0xB5, sub-register 0x20+n-1 holds
    /// the wireless product id, 0x40+n-1 holds the name. Unifying and Lightspeed receivers
    /// use this layout; Bolt receivers do not.
    /// </summary>
    private static string PairingInfo(HidppChannel channel, byte slot) {
        try {
            var info = channel.ReadReceiverRegister(0xB5, (byte)(0x20 + slot - 1));
            var wpid = (info[3] << 8) | info[4];
            var kind = (info[7] & 0x0F) switch {
                1 => "keyboard", 2 => "mouse", 3 => "numpad", 4 => "presenter", 8 => "trackball", 9 => "touchpad", _ => "?"
            };

            string name;
            try {
                var n = channel.ReadReceiverRegister(0xB5, (byte)(0x40 + slot - 1));
                int len = Math.Min(n[1], n.Length - 2);
                name = Encoding.ASCII.GetString(n, 2, len);
            }
            catch (Exception ex) {
                name = $"<{ex.Message}>";
            }

            return $"\"{name}\" wpid 0x{wpid:X4} kind {kind}";
        }
        catch (Exception ex) {
            return $"<{ex.Message}>";
        }
    }

    private static byte TryIndex(HidppChannel channel, byte dev, ushort featureId) {
        try { return channel.GetFeatureIndex(dev, featureId); }
        catch { return 0; }
    }

    private static string Decode(byte[] r, byte dev, byte fiG, byte fiM, byte fiMr, byte fiWs) {
        if (r.Length < 5 || r[1] != dev)
            return "";

        // Receiver notice: device connected / disconnected.
        if (r[0] == HidppChannel.Short && r[2] == 0x41) {
            bool linkUp = (r[4] & 0x40) == 0;
            int wpid = r.Length >= 7 ? (r[6] << 8) | r[5] : 0;
            return $" <- receiver: link {(linkUp ? "UP" : "DOWN")} (wpid 0x{wpid:X4})";
        }

        if (r[0] != HidppChannel.Long || (r[3] & 0x0F) != 0)
            return "";

        if (fiG != 0 && r[2] == fiG) {
            int mask = r[4] | (r[5] << 8);
            var keys = Enumerable.Range(0, 16).Where(b => (mask & (1 << b)) != 0).Select(b => $"G{b + 1}").ToList();
            return keys.Count == 0 ? " <- G release" : " <- " + string.Join("+", keys);
        }
        if (fiM != 0 && r[2] == fiM) {
            var keys = Enumerable.Range(0, 8).Where(b => (r[4] & (1 << b)) != 0).Select(b => $"M{b + 1}").ToList();
            return keys.Count == 0 ? " <- M release" : " <- " + string.Join("+", keys);
        }
        if (fiMr != 0 && r[2] == fiMr)
            return r[4] != 0 ? " <- MR" : " <- MR release";
        if (fiWs != 0 && r[2] == fiWs)
            return " <- wireless status (reconnected; software control is probably lost)";

        return "";
    }

    private static string Hex(byte[] b, int n) {
        var sb = new StringBuilder();
        for (int i = 0; i < Math.Min(n, b.Length); i++)
            sb.Append(b[i].ToString("X2")).Append(' ');
        return sb.ToString().TrimEnd();
    }
}
