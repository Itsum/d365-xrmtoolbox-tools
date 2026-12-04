using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Itsum.Shared
{
    /// <summary>A running action. <see cref="Update"/> changes the detail line, <see cref="Dispose"/> ends it.</summary>
    internal sealed class Operation : IDisposable
    {
        private Action<string> _update;
        private Action _end;

        public Operation(Action<string> update, Action end)
        {
            _update = update;
            _end = end;
        }

        public void Update(string detail) => _update?.Invoke(detail);

        public void Dispose()
        {
            _end?.Invoke();
            _end = null;
            _update = null;
        }
    }

    /// <summary>A panel that lies over another area (e.g. the table and detail grids) and follows its size.</summary>
    internal abstract class AreaCover : Panel
    {
        protected AreaCover(Control area)
        {
            Area = area;
            Visible = false;
            area.Controls.Add(this);
            area.Resize += (s, e) => { if (Visible) Fit(); };
        }

        protected Control Area { get; }

        /// <summary>The centered content.</summary>
        protected abstract Control Card { get; }

        public abstract void ApplyColors();

        protected void ShowCover()
        {
            ApplyColors();
            Fit();
            Visible = true;
            BringToFront();
        }

        private void Fit()
        {
            Bounds = Area.ClientRectangle;
            var card = Card;
            card.Left = Math.Max(8, (Width - card.Width) / 2);
            card.Top = Math.Max(8, (Height - card.Height) / 3);
        }

        /// <summary>Card border in the accent colour.</summary>
        protected static void PaintBorder(object sender, PaintEventArgs e)
        {
            var card = (Control)sender;
            using (var pen = new Pen(UiTheme.Border)) e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
            using (var accent = new SolidBrush(UiTheme.Accent)) e.Graphics.FillRectangle(accent, 0, 0, card.Width, 3);
        }
    }

    /// <summary>
    /// Covers an area while it is being loaded (e.g. “Loading the table list …”) – so it is obvious that something runs
    /// and nobody works on half-loaded data. Appears after a short delay, so quick steps do not flicker.
    /// Several operations on the same area stack; the newest one is shown.
    /// </summary>
    internal sealed class BusyOverlay : AreaCover
    {
        /// <summary>Delay before the overlay appears (ms). 0 = at once (tests, screenshots).</summary>
        public static int DelayMs = 250;

        private sealed class Entry
        {
            public string Title, Detail;
        }

        private readonly List<Entry> _entries = new List<Entry>();
        private readonly Panel _card;
        private readonly Label _title, _detail;
        private readonly ProgressBar _bar;
        private readonly Timer _timer = new Timer();

        private BusyOverlay(Control area) : base(area)
        {
            Cursor = Cursors.WaitCursor;
            _card = new Panel { Size = new Size(440, 120) };
            _card.Paint += PaintBorder;
            _title = new Label { Location = new Point(20, 18), Size = new Size(400, 24), Font = UiTheme.Title, AutoEllipsis = true };
            _bar = new ProgressBar { Location = new Point(20, 50), Size = new Size(400, 10), Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25 };
            _detail = new Label { Location = new Point(20, 70), Size = new Size(400, 40), Font = UiTheme.Regular };
            _card.Controls.AddRange(new Control[] { _title, _bar, _detail });
            Controls.Add(_card);
            _timer.Tick += (s, e) =>
            {
                _timer.Stop();
                if (_entries.Count > 0) ShowCover();
            };
        }

        protected override Control Card => _card;

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            // the native marquee keeps its timer running while hidden – only animate while shown
            if (_bar != null) _bar.MarqueeAnimationSpeed = Visible ? 25 : 0; // null: set in the base constructor
        }

        /// <summary>True while the overlay is on screen (or about to appear).</summary>
        public bool Active => _entries.Count > 0;

        /// <summary>Covers <paramref name="area"/> until the returned operation is disposed.</summary>
        public static Operation Cover(Control area, string title, string detail)
        {
            var overlay = area.Controls.OfType<BusyOverlay>().FirstOrDefault() ?? new BusyOverlay(area);
            var entry = new Entry { Title = title, Detail = detail };
            overlay._entries.Add(entry);
            overlay.UpdateView(true);
            return new Operation(
                text =>
                {
                    entry.Detail = text;
                    overlay.UpdateView(false);
                },
                () =>
                {
                    overlay._entries.Remove(entry);
                    overlay.UpdateView(false);
                });
        }

        /// <summary>The overlay of an area, if one was ever shown there.</summary>
        public static BusyOverlay Of(Control area) => area.Controls.OfType<BusyOverlay>().FirstOrDefault();

        private void UpdateView(bool started)
        {
            if (IsDisposed) return;
            if (_entries.Count == 0)
            {
                _timer.Stop();
                Visible = false;
                return;
            }
            var current = _entries[_entries.Count - 1];
            _title.Text = current.Title;
            _detail.Text = current.Detail ?? string.Empty;
            if (Visible) return;
            if (DelayMs <= 0)
            {
                ShowCover();
            }
            else if (started && !_timer.Enabled)
            {
                _timer.Interval = DelayMs;
                _timer.Start();
            }
        }

        public override void ApplyColors()
        {
            BackColor = UiTheme.SurfaceAlt;
            _card.BackColor = UiTheme.Surface;
            _title.ForeColor = UiTheme.TextPrimary;
            _title.BackColor = UiTheme.Surface;
            _detail.ForeColor = UiTheme.TextSecondary;
            _detail.BackColor = UiTheme.Surface;
            _card.Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Coloured strip under the toolbar for work that runs in the background while you keep working
    /// (saving, publishing, reading data): what runs, and how far it is.
    /// </summary>
    internal sealed class ActivityBar : Panel
    {
        /// <summary>Delay before a background step is shown (ms) – saves are shown at once.</summary>
        public static int DelayMs = 400;

        private sealed class Entry
        {
            public string Text;
            public int Value = -1, Maximum = -1;
        }

        private readonly List<Entry> _entries = new List<Entry>();
        private readonly Label _text;
        private readonly Panel _barHost;
        private readonly ProgressBar _bar;
        private readonly Timer _timer = new Timer();

        public ActivityBar()
        {
            Dock = DockStyle.Top;
            Height = 30;
            Visible = false;
            Padding = new Padding(12, 0, 12, 0);
            _text = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Font = UiTheme.Bold };
            _barHost = new Panel { Dock = DockStyle.Right, Width = 200, Padding = new Padding(12, 10, 0, 10) };
            _bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25 };
            _barHost.Controls.Add(_bar);
            Controls.Add(_text);
            Controls.Add(_barHost);
            _timer.Tick += (s, e) =>
            {
                _timer.Stop();
                if (_entries.Count > 0) Reveal();
            };
        }

        /// <summary>Current text (empty when nothing runs) – for tests.</summary>
        public string CurrentText => Visible ? _text.Text : string.Empty;

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            // the native marquee keeps its timer running while hidden – only animate while shown
            if (_bar != null) _bar.MarqueeAnimationSpeed = Visible ? 25 : 0; // null: set in the base constructor
        }

        /// <summary>Shows <paramref name="text"/> until the returned operation is disposed. Update: new text.</summary>
        public Operation Begin(string text, bool immediate = false) => Begin(text, immediate, out _);

        /// <summary>Like <see cref="Begin(string,bool)"/>, with a progress bar: report(text, done, total).</summary>
        public Operation Begin(string text, bool immediate, out Action<string, int, int> report)
        {
            var entry = new Entry { Text = text };
            _entries.Add(entry);
            UpdateView(immediate);
            report = (t, value, maximum) =>
            {
                entry.Text = t;
                entry.Value = value;
                entry.Maximum = maximum;
                UpdateView(false);
            };
            return new Operation(
                t =>
                {
                    entry.Text = t;
                    UpdateView(false);
                },
                () =>
                {
                    _entries.Remove(entry);
                    UpdateView(false);
                });
        }

        private void UpdateView(bool immediate)
        {
            if (IsDisposed) return;
            if (_entries.Count == 0)
            {
                _timer.Stop();
                Visible = false;
                return;
            }
            // saves (with progress) win over short background steps
            var current = _entries.LastOrDefault(e => e.Maximum > 0) ?? _entries[_entries.Count - 1];
            _text.Text = current.Text;
            if (current.Maximum > 0)
            {
                _bar.Style = ProgressBarStyle.Blocks;
                _bar.Maximum = current.Maximum;
                _bar.Value = Math.Max(0, Math.Min(current.Value, current.Maximum));
            }
            else
            {
                _bar.Style = ProgressBarStyle.Marquee;
            }
            if (Visible) return;
            if (immediate || DelayMs <= 0)
            {
                Reveal();
            }
            else if (!_timer.Enabled)
            {
                _timer.Interval = DelayMs;
                _timer.Start();
            }
        }

        private void Reveal()
        {
            ApplyColors();
            Visible = true;
        }

        public void ApplyColors()
        {
            BackColor = UiTheme.SavingBack;
            _barHost.BackColor = UiTheme.SavingBack;
            _text.BackColor = UiTheme.SavingBack;
            _text.ForeColor = UiTheme.TextPrimary;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
