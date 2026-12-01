using System.Collections.Generic;
using System.Linq;

namespace KST.ScriptWizard {
    /// <summary>
    /// The key/button choices offered by the wizard.
    /// These are suggestions for the dropdowns, KeyMapper remains the authority on what is valid.
    /// </summary>
    internal static class KeyCatalog {
        public static readonly string[] MouseButtons = { "LMB", "RMB", "MMB" };

        /// <summary>
        /// Highest F-key Windows has. F13-F24 have no physical key on most keyboards, which makes
        /// them a safe target when G-Hub (or another tool) maps a G-key or mouse button to an F-key.
        /// </summary>
        private const int MaxFKey = 24;

        /// <summary>
        /// Highest F-key on a physical keyboard, so the highest F-key that has an LED to color.
        /// </summary>
        private const int MaxPhysicalFKey = 12;

        private const int MaxGKey = 9;

        /// <summary>
        /// Keys that make sense as a trigger. G-keys first, since that is the typical setup,
        /// followed by F-keys for G-Hub users whose G-keys arrive as F-keys.
        /// </summary>
        public static IEnumerable<string> TriggerKeys => GKeys.Concat(FKeys(MaxFKey));

        /// <summary>
        /// Keys that can be lit up. Only keys with an LED, so F13-F24 are not offered.
        /// </summary>
        public static IEnumerable<string> ColorKeys => GKeys.Concat(FKeys(MaxPhysicalFKey));

        private static IEnumerable<string> GKeys => Enumerable.Range(1, MaxGKey).Select(m => $"G{m}");

        private static IEnumerable<string> FKeys(int max) => Enumerable.Range(1, max).Select(m => $"F{m}");

        /// <summary>
        /// Keys that can be sent to the game.
        /// </summary>
        public static IEnumerable<string> TargetKeys {
            get {
                foreach (var key in "ABCDEFGHIJKLMNOPQRSTUVWXYZ") {
                    yield return key.ToString();
                }

                foreach (var key in Enumerable.Range(0, 10)) {
                    yield return key.ToString();
                }

                foreach (var key in FKeys(MaxFKey)) {
                    yield return key;
                }

                yield return "SPACE";
                yield return "RETURN";
                yield return "TAB";
                yield return "SHIFT";
                yield return "CONTROL";
                yield return "MENU";
                yield return "ESCAPE";
            }
        }

        /// <summary>
        /// Keys that typically cancel autorun.
        /// </summary>
        public static readonly string[] MovementKeys = { "W", "A", "S", "D" };
    }
}
