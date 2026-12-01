using System;
using System.Runtime.InteropServices;
using System.Threading;
using InputSimulatorStandard.Native;
using KST.InputProviders.Args;
using KST.InputProviders.Hidpp;
using log4net;

namespace KST.InputProviders {
    /// <summary>
    /// Native-HID input provider for Logitech G-keys. Talks HID++ 2.0 to the keyboard
    /// directly and does NOT require G-Hub / LGS or the Logitech SDK DLL.
    ///
    /// Out of the box the G-keys are in "onboard" mode (they do nothing or act as F-keys).
    /// Turning on software control of the G-key feature (0x8010) makes G/M/MR presses arrive
    /// as HID++ notifications instead. Unlike the SDK path this yields BOTH key-down and
    /// key-up, so real hold behaviour works.
    ///
    /// Supported:
    ///   G910 over USB:                device index 0xFF
    ///   G915 over a Lightspeed receiver: device index 0x01..0x06 (the receiver slot)
    /// The keyboard is found by asking every HID++ device for the G-key feature, so other
    /// HID++ keyboards with G-keys should work too. Feature indexes differ per keyboard
    /// (G-keys are 0x08 on the G910, 0x11 on the G915) and are looked up at runtime.
    ///
    /// Notifications (software id 0):
    ///   11 &lt;dev&gt; &lt;gkeys&gt; 00 &lt;lo&gt; &lt;hi&gt;   bit0 = G1 .. bit8 = G9, all-zero = release
    ///   11 &lt;dev&gt; &lt;mkeys&gt; 00 &lt;m&gt;         0x01 = M1, 0x02 = M2, 0x04 = M3 (mode select)
    ///   11 &lt;dev&gt; &lt;status&gt; 00 ..          wireless device status: the keyboard reconnected
    ///
    /// A wireless keyboard drops software control when it is switched off or reconnects,
    /// so the activation is sent again on every "reconnected" notification.
    /// See KST/Led/OpenRGB-notes.md for the probe results this is based on.
    /// </summary>
    internal class LogitechHidInputProvider : IGKeyInputProvider {
        private static readonly ILog Logger = LogManager.GetLogger(typeof(LogitechHidInputProvider));

        private const ushort FeatureGKeys = 0x8010;
        private const ushort FeatureMKeys = 0x8020;
        private const ushort FeatureWirelessStatus = 0x1D4B;

        // The G910 answered the old hardcoded activation fine; if it does not answer root
        // getFeature for some reason, fall back to the indexes that are known to work.
        private const int G910Pid = 0xC335;
        private const byte G910GKeysIndex = 0x08;
        private const byte G910MKeysIndex = 0x09;

        private const int DiscoveryTimeoutMs = 1000;
        private const int RetryDelayMs = 2000;
        private const int KeyMaskBits = 16;

        private volatile bool _isRunning = true;
        private volatile HidppChannel _channel;

        // Currently-held G-key bitmask (bit0 = G1 ..) and current M mode.
        private int _lastGMask;
        private InputModifierState _currentMState = InputModifierState.M1;

        public event InputEventHandler OnInput;

        /// <summary>
        /// True once this provider was started. G-keys then send key-up events, so scripts
        /// (and the wizard) can use "while held" on a G-key.
        /// </summary>
        public static bool IsActive { get; private set; }

        /// <summary>A keyboard with G-keys and the feature indexes needed to talk to it.</summary>
        private sealed class Keyboard {
            public HidppChannel Channel;
            public byte Device;
            public byte GKeys;
            public byte MKeys;
            public byte WirelessStatus;
            public string Name;
        }

        /// <summary>
        /// True when a keyboard with HID++ G-keys is connected, or is paired to a receiver but
        /// asleep, so the caller can prefer this provider over the SDK-based one.
        /// </summary>
        public static bool IsSupportedDevicePresent() {
            try {
                var keyboard = FindKeyboard();
                if (keyboard != null) {
                    keyboard.Channel.Dispose();
                    return true;
                }

                return IsGKeyboardPairedToReceiver();
            }
            catch (Exception ex) {
                Logger.Warn("Failed to probe for HID G-key devices", ex);
                return false;
            }
        }

        /// <summary>
        /// Asks every HID++ device for the G-key feature. Returns the first match with its
        /// channel left open, or null.
        /// </summary>
        private static Keyboard FindKeyboard() {
            foreach (var (longDev, shortDev) in HidppChannel.FindTransports()) {
                HidppChannel channel;
                try {
                    channel = new HidppChannel(longDev, shortDev) { TimeoutMs = DiscoveryTimeoutMs };
                }
                catch (Exception ex) {
                    Logger.Debug($"Could not open HID++ interface {longDev.DevicePath}", ex);
                    continue;
                }

                foreach (var dev in HidppChannel.CandidateSlots(longDev)) {
                    var keyboard = TryDevice(channel, dev);
                    if (keyboard != null)
                        return keyboard;
                }

                channel.Dispose();
            }

            return null;
        }

        private static Keyboard TryDevice(HidppChannel channel, byte dev) {
            bool isG910 = channel.LongDevice.ProductID == G910Pid && dev == 0xFF;

            byte gkeys;
            try {
                gkeys = channel.GetFeatureIndex(dev, FeatureGKeys);
            }
            catch (Exception ex) {
                if (!isG910) {
                    // Empty slot, a sleeping device, or not a HID++ 2.0 device.
                    Logger.Debug($"No HID++ answer from device 0x{dev:X2} on {channel.LongDevice.DevicePath}: {ex.Message}");
                    return null;
                }

                Logger.Info($"G910 did not answer the feature lookup ({ex.Message}); using its known feature indexes");
                return new Keyboard {
                    Channel = channel, Device = dev, GKeys = G910GKeysIndex, MKeys = G910MKeysIndex, Name = "G910"
                };
            }

            if (gkeys == 0)
                return null;

            // A keyboard that is still waking up can answer with an empty name.
            string name = null;
            try {
                name = channel.GetName(dev);
            }
            catch {
                // Name is only for the log.
            }
            if (string.IsNullOrWhiteSpace(name))
                name = $"{HidppChannel.ProductName(channel.LongDevice)} device 0x{dev:X2}";

            return new Keyboard {
                Channel = channel,
                Device = dev,
                GKeys = gkeys,
                MKeys = TryFeatureIndex(channel, dev, FeatureMKeys),
                WirelessStatus = TryFeatureIndex(channel, dev, FeatureWirelessStatus),
                Name = name,
            };
        }

        private static byte TryFeatureIndex(HidppChannel channel, byte dev, ushort featureId) {
            try {
                return channel.GetFeatureIndex(dev, featureId);
            }
            catch {
                return 0;
            }
        }

        /// <summary>
        /// A sleeping wireless keyboard does not answer, but its receiver still knows it.
        /// Looks for a paired keyboard whose name starts like a Logitech G model ("G915 KEYBOARD").
        /// </summary>
        private static bool IsGKeyboardPairedToReceiver() {
            foreach (var (longDev, shortDev) in HidppChannel.FindTransports()) {
                if (shortDev == null || !HidppChannel.IsReceiver(longDev))
                    continue;

                try {
                    using (var channel = new HidppChannel(longDev, shortDev)) {
                        foreach (var slot in HidppChannel.CandidateSlots(longDev)) {
                            try {
                                var (name, _, kind) = channel.GetPairingInfo(slot);
                                const int kindKeyboard = 1;
                                if (kind == kindKeyboard && name.Length >= 2 && name[0] == 'G' && char.IsDigit(name[1])) {
                                    Logger.Info($"Found \"{name}\" paired to a receiver (asleep or switched off)");
                                    return true;
                                }
                            }
                            catch {
                                // Empty slot.
                            }
                        }
                    }
                }
                catch (Exception ex) {
                    Logger.Debug($"Could not read receiver pairing info on {longDev.DevicePath}", ex);
                }
            }

            return false;
        }

        public void Start() {
            IsActive = true;
            new Thread(() => {
                while (_isRunning) {
                    RunOnce();
                    if (_isRunning) {
                        // Keyboard missing, asleep or dropped; back off before retrying so a
                        // permanently-absent keyboard doesn't spin the CPU.
                        Thread.Sleep(RetryDelayMs);
                    }
                }
            }) { IsBackground = true, Name = "LogitechHidInputProvider" }.Start();
        }

        /// <summary>
        /// Finds the keyboard, activates software mode, and handles notifications until the
        /// device disappears or we're disposed.
        /// </summary>
        private void RunOnce() {
            var keyboard = FindKeyboard();
            if (keyboard == null)
                return;

            var channel = keyboard.Channel;
            _channel = channel;
            try {
                Logger.Info($"Logitech HID G-key provider using \"{keyboard.Name}\" " +
                            $"(PID 0x{channel.LongDevice.ProductID:X4}, device 0x{keyboard.Device:X2}, " +
                            $"G-keys 0x{keyboard.GKeys:X2}, M-keys 0x{keyboard.MKeys:X2}, " +
                            $"wireless status 0x{keyboard.WirelessStatus:X2})");

                _lastGMask = 0;
                Activate(keyboard);

                while (_isRunning && channel.IsAlive) {
                    if (channel.TryRead(out var report, 1000))
                        HandleReport(keyboard, report);
                }
            }
            catch (Exception ex) {
                if (_isRunning)
                    Logger.Warn("Logitech HID read loop stopped (device disconnected?)", ex);
            }
            finally {
                ReleaseHeldKeys();
                channel.Dispose();
                _channel = null;
            }
        }

        /// <summary>Switches the G-keys from onboard mode to software control.</summary>
        private static void Activate(Keyboard keyboard) {
            try {
                keyboard.Channel.Request(keyboard.Device, keyboard.GKeys, 2, 0x01);
                Logger.Info("Logitech HID G-key software control enabled");
            }
            catch (HidppException ex) when (ex.IsTimeout) {
                // The request was sent; some keyboards may simply not acknowledge it.
                Logger.Warn("Keyboard did not acknowledge G-key software control; G-keys may stay in onboard mode");
            }
        }

        private void HandleReport(Keyboard keyboard, byte[] b) {
            // Only notifications (software id 0, function 0) from our keyboard. This skips the
            // answers OpenRGB gets on the same interface, and other features' notifications.
            if (b.Length < 6 || b[0] != HidppChannel.Long || b[1] != keyboard.Device || b[3] != 0x00)
                return;

            if (b[2] == keyboard.GKeys) {
                EmitGKeyChanges(b[4] | (b[5] << 8));
            }
            else if (keyboard.MKeys != 0 && b[2] == keyboard.MKeys) {
                // M-keys act as a sticky mode selector; the release (0x00) changes nothing.
                if (b[4] == 0x01) _currentMState = InputModifierState.M1;
                else if (b[4] == 0x02) _currentMState = InputModifierState.M2;
                else if (b[4] == 0x04) _currentMState = InputModifierState.M3;
            }
            else if (keyboard.WirelessStatus != 0 && b[2] == keyboard.WirelessStatus) {
                // Switching off sends nothing, so a held key never got its release.
                Logger.Info("Keyboard reconnected; enabling G-key software control again");
                ReleaseHeldKeys();
                Activate(keyboard);
            }
            // MR intentionally ignored — no script event today.
        }

        private void ReleaseHeldKeys() {
            if (_lastGMask != 0)
                EmitGKeyChanges(0);
        }

        private void EmitGKeyChanges(int mask) {
            int changed = mask ^ _lastGMask;
            if (changed == 0)
                return;

            ushort modifiers = CurrentModifiers();
            for (int bit = 0; bit < KeyMaskBits; bit++) {
                int flag = 1 << bit;
                if ((changed & flag) == 0)
                    continue;

                bool down = (mask & flag) != 0;
                OnInput?.Invoke(this, new InputEventArg(
                    $"G{bit + 1}",
                    modifiers,
                    down ? InputEventType.Down : InputEventType.Up));
            }

            _lastGMask = mask;
        }

        private ushort CurrentModifiers() {
            ushort modifiers = (ushort)_currentMState;
            if ((GetAsyncKeyState((ushort)VirtualKeyCode.LSHIFT) & 0x8000) != 0)
                modifiers += (ushort)InputModifierState.Shift;
            if ((GetAsyncKeyState((ushort)VirtualKeyCode.LCONTROL) & 0x8000) != 0)
                modifiers += (ushort)InputModifierState.Ctrl;
            return modifiers;
        }

        public void Dispose() {
            _isRunning = false;
            try { _channel?.Dispose(); } catch { /* ignore */ }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern short GetAsyncKeyState(ushort virtualKeyCode);
    }
}
