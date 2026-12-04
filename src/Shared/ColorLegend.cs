using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace Itsum.Shared
{
    /// <summary>What the cell colours mean – small coloured chips in the toolbar.</summary>
    internal sealed class ColorLegend : FlowLayoutPanel
    {
        private readonly List<(Label label, Func<Color> back, Func<Color> fore)> _chips = new List<(Label, Func<Color>, Func<Color>)>();
        private readonly Label _caption;
        private readonly ToolTip _toolTip = new ToolTip();

        private ColorLegend()
        {
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            WrapContents = false;
            Margin = Padding.Empty;
            Padding = Padding.Empty;
            _caption = new Label { Text = "Colours:", AutoSize = true, Font = UiTheme.Regular, Margin = new Padding(0, 5, 2, 0) };
            Controls.Add(_caption);
        }

        /// <summary>Toolbar item with one chip per (text, background, tooltip).</summary>
        public static ToolStripControlHost Create(params (string text, Func<Color> back, Func<Color> fore, string tooltip)[] chips)
        {
            var legend = new ColorLegend();
            foreach (var (text, back, fore, tooltip) in chips)
            {
                var label = new Label
                {
                    Text = text,
                    AutoSize = true,
                    Font = UiTheme.Regular,
                    Padding = new Padding(6, 2, 6, 2),
                    Margin = new Padding(4, 2, 0, 0)
                };
                legend._toolTip.SetToolTip(label, tooltip);
                legend._chips.Add((label, back, fore ?? (() => UiTheme.TextPrimary)));
                legend.Controls.Add(label);
            }
            legend.ApplyColors();
            // never in the overflow menu (a hosted panel there re-layouts endlessly) – on narrow windows it is simply hidden
            return new ToolStripControlHost(legend) { Alignment = ToolStripItemAlignment.Right, AutoSize = true, Margin = new Padding(8, 1, 0, 1), Overflow = ToolStripItemOverflow.Never };
        }

        public void ApplyColors()
        {
            BackColor = UiTheme.Surface;
            _caption.BackColor = UiTheme.Surface;
            _caption.ForeColor = UiTheme.TextSecondary;
            foreach (var (label, back, fore) in _chips)
            {
                label.BackColor = back();
                label.ForeColor = fore();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _toolTip.Dispose();
            base.Dispose(disposing);
        }
    }
}
