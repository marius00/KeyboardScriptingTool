using System;
using System.Threading;

namespace KST.Misc {
    /// <summary>
    /// Throttles the main polling loop when no scripted process has focus, so KST doesn't burn CPU
    /// spinning while the user is doing something else. The longer it's been since a script was
    /// active, the longer we sleep between polls.
    /// </summary>
    internal class IdleSleeper {
        /// <summary>
        /// Minimum throttle applied while idle. Keeps re-focus latency imperceptible without letting
        /// the loop free-run at the poll interval, which is what actually costs CPU.
        /// </summary>
        private const int MinimumIdleSleepMs = 50;

        private DateTimeOffset _lastActiveTime = DateTimeOffset.UtcNow.AddMinutes(-2);

        public void SetStatus(bool isActive) {
            if (isActive) {
                _lastActiveTime = DateTimeOffset.UtcNow;
                return;
            }

            // TotalMinutes, not Minutes: the latter is the minute *component* of the span and wraps
            // to 0 every hour, which would drop the throttle entirely once an hour.
            var minSinceLastActive = (DateTimeOffset.UtcNow - _lastActiveTime).TotalMinutes;

            if (minSinceLastActive > 15) {
                Thread.Sleep(3000);
            }
            else if (minSinceLastActive > 5) {
                Thread.Sleep(1500);
            }
            else if (minSinceLastActive >= 1) {
                Thread.Sleep(500);
            }
            else {
                Thread.Sleep(MinimumIdleSleepMs);
            }
        }
    }
}
