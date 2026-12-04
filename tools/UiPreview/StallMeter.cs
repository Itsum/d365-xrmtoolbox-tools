using System;
using System.Diagnostics;
using System.Windows.Forms;

namespace Itsum.UiPreview
{
    /// <summary>
    /// Measures how long the UI thread was blocked: a 10 ms timer notes the longest gap between two ticks
    /// (XrmToolBox shows “Not responding” after a few seconds without messages).
    /// </summary>
    internal sealed class StallMeter : IDisposable
    {
        private readonly Timer _timer = new Timer { Interval = 10 };
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _last;

        public StallMeter()
        {
            _timer.Tick += (s, e) =>
            {
                var now = _clock.ElapsedMilliseconds;
                Longest = Math.Max(Longest, now - _last);
                _last = now;
            };
            _timer.Start();
        }

        /// <summary>Longest time without a tick since the last <see cref="Reset"/> (ms).</summary>
        public long Longest { get; private set; }

        public void Reset()
        {
            Application.DoEvents();
            _last = _clock.ElapsedMilliseconds;
            Longest = 0;
        }

        /// <summary>Longest stall including the time since the last tick (call right after the measured action).</summary>
        public long Stop()
        {
            Longest = Math.Max(Longest, _clock.ElapsedMilliseconds - _last);
            return Longest;
        }

        public void Dispose() => _timer.Dispose();
    }
}
