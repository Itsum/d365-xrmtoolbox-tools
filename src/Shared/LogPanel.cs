using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace Itsum.Shared
{
    /// <summary>Coloured log at the bottom (thread-safe, re-colours itself when the theme changes).</summary>
    internal sealed class LogPanel : RichTextBox
    {
        private enum Level { Info, Success, Warn, Error }

        /// <summary>Lines kept – older ones are dropped, so a long session (or a big save) does not slow the tool down.</summary>
        internal const int MaxEntries = 2000;

        private readonly List<(DateTime time, string message, Level level)> _entries = new List<(DateTime, string, Level)>();
        private string _colorKey;

        public LogPanel()
        {
            ReadOnly = true;
            BorderStyle = BorderStyle.None;
            Font = UiTheme.Mono;
            WordWrap = false;
            DetectUrls = false;
            UiTheme.Role(this, UiRole.Alt);
        }

        /// <summary>Number of lines kept – for tests.</summary>
        internal int EntryCount => _entries.Count;

        public void Info(string message) => Append(message, Level.Info);
        public void Success(string message) => Append(message, Level.Success);
        public void Warn(string message) => Append(message, Level.Warn);
        public void Error(string message) => Append(message, Level.Error);

        private static Color ColorOf(Level level)
        {
            switch (level)
            {
                case Level.Success: return UiTheme.OnText;
                case Level.Warn: return UiTheme.WarnText;
                case Level.Error: return UiTheme.ErrorText;
                default: return UiTheme.TextPrimary;
            }
        }

        private void Append(string message, Level level)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => Append(message, level)));
                return;
            }
            var entry = (DateTime.Now, message, level);
            _entries.Add(entry);
            if (_entries.Count > MaxEntries)
            {
                // drop the oldest quarter at once and rewrite – rare, and one fast RTF assignment
                _entries.RemoveRange(0, _entries.Count - MaxEntries * 3 / 4);
                Rewrite();
                return;
            }
            Write(entry);
            ScrollToCaret();
        }

        private void Write((DateTime time, string message, Level level) entry)
        {
            SelectionStart = TextLength;
            SelectionLength = 0;
            SelectionColor = ColorOf(entry.level);
            // the line break goes BEFORE the line: after an RTF rewrite the box has no trailing line break
            AppendText((TextLength > 0 ? Environment.NewLine : "") + $"{entry.time:HH:mm:ss}  {entry.message}");
        }

        /// <summary>Re-writes all lines with the colours of the current theme (nothing to do if the colours did not change).</summary>
        public void Recolor()
        {
            var key = string.Join("|", UiTheme.SurfaceAlt.ToArgb(), UiTheme.TextPrimary.ToArgb(), UiTheme.OnText.ToArgb(),
                UiTheme.WarnText.ToArgb(), UiTheme.ErrorText.ToArgb());
            if (key == _colorKey && IsHandleCreated) return;
            _colorKey = key;
            BackColor = UiTheme.SurfaceAlt;
            ForeColor = UiTheme.TextPrimary;
            Rewrite();
        }

        /// <summary>All lines in one RTF assignment (line by line with SelectionColor takes seconds for thousands of lines).</summary>
        private void Rewrite()
        {
            var levels = new[] { Level.Info, Level.Success, Level.Warn, Level.Error };
            var rtf = new StringBuilder(_entries.Count * 80 + 200);
            rtf.Append(@"{\rtf1\ansi\deff0{\fonttbl{\f0\fmodern ").Append(Font.Name).Append(@";}}{\colortbl ;");
            foreach (var level in levels)
            {
                var c = ColorOf(level);
                rtf.Append(@"\red").Append(c.R).Append(@"\green").Append(c.G).Append(@"\blue").Append(c.B).Append(';');
            }
            rtf.Append(@"}\f0\fs").Append((int)Math.Round(Font.SizeInPoints * 2)).Append(' ');
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (i > 0) rtf.Append(@"\par").Append('\n'); // between lines – new lines start with a line break (see Write)
                rtf.Append(@"\cf").Append((int)entry.level + 1).Append(' ');
                Escape(rtf, $"{entry.time:HH:mm:ss}  {entry.message}");
            }
            rtf.Append('}');
            Rtf = rtf.ToString();
            SelectionStart = TextLength;
            ScrollToCaret();
        }

        private static void Escape(StringBuilder rtf, string text)
        {
            foreach (var ch in text)
            {
                switch (ch)
                {
                    case '\\': rtf.Append(@"\\"); break;
                    case '{': rtf.Append(@"\{"); break;
                    case '}': rtf.Append(@"\}"); break;
                    case '\r': break;
                    case '\n': rtf.Append(@"\line "); break;
                    default:
                        if (ch < 128) rtf.Append(ch);
                        else rtf.Append(@"\u").Append((int)(short)ch).Append('?');
                        break;
                }
            }
        }
    }
}
