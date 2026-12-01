#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using HidSharp;

// Shared with Tools/KstHidProbe (linked into that project), so keep this file free of
// KST-only dependencies such as log4net.
namespace KST.InputProviders.Hidpp {
    /// <summary>
    /// A HID++ error answer from a device or receiver, or a request that got no answer.
    /// </summary>
    internal sealed class HidppException : Exception {
        public byte Code { get; }
        public bool IsV1 { get; }
        public bool IsTimeout { get; }

        public HidppException(string message, byte code = 0, bool isV1 = false, bool isTimeout = false) : base(message) {
            Code = code;
            IsV1 = isV1;
            IsTimeout = isTimeout;
        }
    }

    /// <summary>
    /// One HID++ transport: the 20-byte "long" collection of a Logitech interface, plus the
    /// 7-byte "short" collection beside it when there is one. Receivers send HID++ 1.0 errors
    /// and connection notices on the short collection, so both are read into one queue.
    ///
    /// Report layout (both directions):
    ///   10 &lt;dev&gt; &lt;sub&gt; ...             short, 7 bytes
    ///   11 &lt;dev&gt; &lt;feat&gt; &lt;fn|sw&gt; ...   long, 20 bytes
    /// dev is 0xFF for a wired or Bluetooth device, 0x01..0x06 for a slot on a receiver.
    /// feat is a per-device feature INDEX (look it up with root getFeature), fn is the function
    /// in the high nibble and sw is the software id in the low nibble. Notifications have sw 0.
    /// OpenRGB talks to the same collection with sw id 7, so use a different one.
    /// </summary>
    internal sealed class HidppChannel : IDisposable {
        public const byte Short = 0x10;
        public const byte Long = 0x11;
        public const byte SwId = 0x0A;

        private static readonly byte[] WiredOnly = { 0xFF };
        private static readonly byte[] ReceiverSlots = { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 };

        private readonly List<HidStream> _streams = new List<HidStream>();
        private readonly HidStream _longStream;
        private readonly int _longOutLen;
        private readonly HidStream? _shortStream;
        private readonly int _shortOutLen;
        private readonly BlockingCollection<byte[]> _incoming = new BlockingCollection<byte[]>();
        private volatile bool _isAlive = true;

        public HidDevice LongDevice { get; }
        public HidDevice? ShortDevice { get; }

        /// <summary>How long a request waits for its answer. A sleeping wireless device needs longer.</summary>
        public int TimeoutMs { get; set; } = 400;

        /// <summary>False once the long collection stopped reading (device unplugged or disposed).</summary>
        public bool IsAlive => _isAlive;

        public HidppChannel(HidDevice longDev, HidDevice? shortDev) {
            LongDevice = longDev;
            ShortDevice = shortDev;

            _longStream = longDev.Open();
            _longOutLen = longDev.GetMaxOutputReportLength();
            _streams.Add(_longStream);
            StartReader(_longStream, longDev.GetMaxInputReportLength(), isLong: true);

            if (shortDev != null) {
                try {
                    var s = shortDev.Open();
                    _streams.Add(s);
                    _shortStream = s;
                    _shortOutLen = shortDev.GetMaxOutputReportLength();
                    StartReader(s, shortDev.GetMaxInputReportLength(), isLong: false);
                }
                catch {
                    // The short collection is only needed for receiver errors and notices.
                }
            }
        }

        /// <summary>
        /// All Logitech interfaces that can carry HID++ long reports (20-byte in and out),
        /// each paired with its 7-byte short collection when one exists.
        /// </summary>
        public static List<(HidDevice Long, HidDevice? Short)> FindTransports() {
            var all = DeviceList.Local.GetHidDevices(0x046D).ToList();
            var result = new List<(HidDevice, HidDevice?)>();

            foreach (var dev in all) {
                if (InLen(dev) != 20 || OutLen(dev) < 20)
                    continue;

                var key = InterfaceKey(dev.DevicePath);
                var shortDev = all.FirstOrDefault(o => !ReferenceEquals(o, dev)
                                                       && InterfaceKey(o.DevicePath) == key
                                                       && InLen(o) == 7 && OutLen(o) >= 7);
                result.Add((dev, shortDev));
            }

            return result;
        }

        /// <summary>True when the interface belongs to a receiver (Unifying, Lightspeed, ...).</summary>
        public static bool IsReceiver(HidDevice dev) =>
            ProductName(dev).IndexOf("Receiver", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>The device indexes worth asking on this interface.</summary>
        public static byte[] CandidateSlots(HidDevice dev) => IsReceiver(dev) ? ReceiverSlots : WiredOnly;

        public static string ProductName(HidDevice dev) {
            try { return dev.GetProductName() ?? ""; } catch { return ""; }
        }

        /// <summary>The device path without the "&amp;colNN" part, so collections of one interface match.</summary>
        private static string InterfaceKey(string path) {
            var p = path.ToLowerInvariant();
            int i = p.IndexOf("&col", StringComparison.Ordinal);
            return i < 0 ? p : p.Substring(0, i);
        }

        private static int InLen(HidDevice d) {
            try { return d.GetMaxInputReportLength(); } catch { return -1; }
        }

        private static int OutLen(HidDevice d) {
            try { return d.GetMaxOutputReportLength(); } catch { return -1; }
        }

        private void StartReader(HidStream stream, int len, bool isLong) {
            new Thread(() => {
                var buf = new byte[len];
                stream.ReadTimeout = Timeout.Infinite;
                try {
                    while (true) {
                        int n = stream.Read(buf, 0, buf.Length);
                        if (n > 0) {
                            var copy = new byte[n];
                            Array.Copy(buf, copy, n);
                            _incoming.Add(copy);
                        }
                    }
                }
                catch {
                    // Stream closed by Dispose, or the device went away.
                }
                finally {
                    if (isLong) {
                        _isAlive = false;
                        try { _incoming.CompleteAdding(); } catch { /* already disposed */ }
                    }
                }
            }) { IsBackground = true, Name = "HidppReader" }.Start();
        }

        /// <summary>Waits for the next report from either collection. False on timeout or when the channel died.</summary>
        public bool TryRead(out byte[] report, int timeoutMs) {
            try {
                return _incoming.TryTake(out report!, timeoutMs);
            }
            catch (ObjectDisposedException) {
                report = Array.Empty<byte>();
                return false;
            }
        }

        /// <summary>
        /// Sends a HID++ 2.0 request and returns the 16 parameter bytes of the answer.
        /// Reports that arrive while waiting are dropped, so call this only from the thread
        /// that also reads notifications.
        /// Throws <see cref="HidppException"/> on an error answer or a timeout.
        /// </summary>
        public byte[] Request(byte dev, byte featureIndex, int function, params byte[] args) {
            var fnSw = (byte)((function << 4) | SwId);
            var buf = new byte[_longOutLen];
            buf[0] = Long;
            buf[1] = dev;
            buf[2] = featureIndex;
            buf[3] = fnSw;
            Array.Copy(args, 0, buf, 4, Math.Min(args.Length, buf.Length - 4));

            while (_incoming.TryTake(out _)) { /* drop stale reports */ }
            _longStream.Write(buf);

            var deadline = DateTime.UtcNow.AddMilliseconds(TimeoutMs);
            while (true) {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !_incoming.TryTake(out var r, left))
                    throw new HidppException("no answer", isTimeout: true);

                if (r.Length < 6 || r[1] != dev)
                    continue;

                if (r[0] == Long && r[2] == featureIndex && r[3] == fnSw)
                    return Params(r);

                if (r[0] == Long && r[2] == 0xFF && r[3] == featureIndex && r[4] == fnSw)
                    throw new HidppException($"HID++ 2.0 error 0x{r[5]:X2} {Err20(r[5])}", r[5]);

                if (r[0] == Short && r[2] == 0x8F && r[3] == featureIndex && r[4] == fnSw)
                    throw new HidppException($"HID++ 1.0 error 0x{r[5]:X2} {Err10(r[5])}", r[5], isV1: true);
            }
        }

        /// <summary>
        /// HID++ 1.0 "read long register" on the receiver itself (device 0xFF). The receiver
        /// answers from its own memory, so this works while the paired device sleeps.
        /// Returns the 16 data bytes; byte 0 echoes <paramref name="param"/>.
        /// </summary>
        public byte[] ReadReceiverRegister(byte register, byte param) {
            if (_shortStream == null)
                throw new HidppException("no short collection");

            var buf = new byte[_shortOutLen];
            buf[0] = Short;
            buf[1] = 0xFF;
            buf[2] = 0x83;
            buf[3] = register;
            buf[4] = param;

            while (_incoming.TryTake(out _)) { /* drop stale reports */ }
            _shortStream.Write(buf);

            var deadline = DateTime.UtcNow.AddMilliseconds(TimeoutMs);
            while (true) {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !_incoming.TryTake(out var r, left))
                    throw new HidppException("no answer", isTimeout: true);

                if (r.Length < 6 || r[1] != 0xFF)
                    continue;
                if (r[0] == Long && r[2] == 0x83 && r[3] == register && r[4] == param)
                    return Params(r);
                if (r[0] == Short && r[2] == 0x8F && r[3] == 0x83 && r[4] == register)
                    throw new HidppException($"HID++ 1.0 error 0x{r[5]:X2} {Err10(r[5])}", r[5], isV1: true);
            }
        }

        private static byte[] Params(byte[] r) {
            var p = new byte[16];
            Array.Copy(r, 4, p, 0, Math.Min(16, r.Length - 4));
            return p;
        }

        /// <summary>Root getFeature: the index of a feature on this device, or 0 if it has none.</summary>
        public byte GetFeatureIndex(byte dev, ushort featureId) =>
            Request(dev, 0x00, 0, (byte)(featureId >> 8), (byte)featureId)[0];

        /// <summary>Root ping. Returns the HID++ protocol version.</summary>
        public (int Major, int Minor) Ping(byte dev) {
            var p = Request(dev, 0x00, 1, 0x00, 0x00, 0xAA);
            return (p[0], p[1]);
        }

        /// <summary>Device name through feature 0x0005, or null if the device has no such feature.</summary>
        public string? GetName(byte dev) {
            var fi = GetFeatureIndex(dev, 0x0005);
            if (fi == 0)
                return null;

            int len = Request(dev, fi, 0)[0];
            var sb = new StringBuilder();
            while (sb.Length < len) {
                var chunk = Request(dev, fi, 1, (byte)sb.Length);
                foreach (var c in chunk) {
                    if (c == 0 || sb.Length >= len)
                        break;
                    sb.Append((char)c);
                }
                if (chunk[0] == 0)
                    break;
            }
            return sb.ToString();
        }

        /// <summary>Every feature on the device as (index, id, flags), through feature 0x0001.</summary>
        public List<(byte Index, ushort Id, byte Flags)> GetFeatures(byte dev) {
            var list = new List<(byte, ushort, byte)> { (0x00, 0x0000, 0) };
            var fi = GetFeatureIndex(dev, 0x0001);
            if (fi == 0)
                return list;

            list.Add((fi, 0x0001, 0));
            int count = Request(dev, fi, 0)[0];
            for (int i = 1; i <= count; i++) {
                var p = Request(dev, fi, 1, (byte)i);
                var id = (ushort)((p[0] << 8) | p[1]);
                if (id != 0x0001)
                    list.Add(((byte)i, id, p[2]));
            }

            list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            return list;
        }

        /// <summary>
        /// What a receiver remembers about a slot, without waking the device: register 0xB5,
        /// sub-register 0x20+n-1 holds the wireless product id and kind, 0x40+n-1 the name.
        /// Unifying and Lightspeed receivers use this layout; Bolt receivers do not.
        /// </summary>
        public (string Name, int Wpid, int Kind) GetPairingInfo(byte slot) {
            var info = ReadReceiverRegister(0xB5, (byte)(0x20 + slot - 1));
            var wpid = (info[3] << 8) | info[4];
            var kind = info[7] & 0x0F;

            var n = ReadReceiverRegister(0xB5, (byte)(0x40 + slot - 1));
            int len = Math.Min(n[1], n.Length - 2);
            return (Encoding.ASCII.GetString(n, 2, len), wpid, kind);
        }

        public void Dispose() {
            _isAlive = false;
            foreach (var s in _streams) {
                try { s.Dispose(); } catch { /* ignore */ }
            }
        }

        public static string Err20(byte code) {
            switch (code) {
                case 1: return "Unknown";
                case 2: return "InvalidArgument";
                case 3: return "OutOfRange";
                case 4: return "HardwareError";
                case 5: return "LogitechInternal";
                case 6: return "InvalidFeatureIndex";
                case 7: return "InvalidFunctionId";
                case 8: return "Busy";
                case 9: return "Unsupported";
                default: return "";
            }
        }

        public static string Err10(byte code) {
            switch (code) {
                case 0x01: return "InvalidSubId";
                case 0x02: return "InvalidAddress";
                case 0x03: return "InvalidValue";
                case 0x04: return "ConnectFail";
                case 0x05: return "TooManyDevices";
                case 0x06: return "AlreadyExists";
                case 0x07: return "Busy";
                case 0x08: return "UnknownDevice";
                case 0x09: return "ResourceError";
                case 0x0A: return "RequestUnavailable";
                case 0x0B: return "InvalidParamValue";
                case 0x0C: return "WrongPinCode";
                default: return "";
            }
        }
    }
}
