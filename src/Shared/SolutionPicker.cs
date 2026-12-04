using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Label = System.Windows.Forms.Label;

namespace Itsum.Shared
{
    /// <summary>
    /// Pick a solution with a search box – environments have hundreds of (mostly managed) solutions,
    /// far too many for a menu. Unmanaged solutions are listed first; managed ones only when wanted.
    /// </summary>
    internal sealed class SolutionPicker : Form
    {
        private readonly IList<SolutionInfo> _all;
        private readonly TextBox _search;
        private readonly CheckBox _managed;
        private readonly DataGridView _grid;
        private readonly Label _count;
        private readonly Button _ok;

        public SolutionInfo Chosen { get; private set; }

        public SolutionPicker(IList<SolutionInfo> solutions, SolutionInfo current)
        {
            _all = solutions ?? new List<SolutionInfo>();
            Text = "Choose a solution";
            Width = 860;
            Height = 600;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            Font = UiTheme.Regular;
            ToolIcon.Apply(this);

            var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 44, ColumnCount = 3, Padding = new Padding(10, 8, 10, 4) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _search = new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
            UiHelpers.SetPlaceholder(_search, "Search by name or unique name …");
            _managed = new CheckBox
            {
                Text = "Show managed solutions",
                AutoSize = true,
                Margin = new Padding(12, 6, 0, 0),
                Checked = current != null && current.IsManaged
            };
            _count = new Label { AutoSize = true, Margin = new Padding(12, 7, 0, 0) };
            top.Controls.Add(_search, 0, 0);
            top.Controls.Add(_managed, 1, 0);
            top.Controls.Add(_count, 2, 0);

            _grid = new DataGridView { Dock = DockStyle.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, ReadOnly = true };
            UiTheme.StyleGrid(_grid);
            _grid.Columns.Add(UiTheme.TextColumn("name", "Solution", 260, fill: true));
            _grid.Columns.Add(UiTheme.TextColumn("unique", "Unique name", 200));
            _grid.Columns.Add(UiTheme.TextColumn("version", "Version", 110));
            _grid.Columns.Add(UiTheme.TextColumn("type", "Type", 100));
            _grid.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) Accept(); };

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8, 8, 8, 6) };
            var cancel = new Button { Text = "Cancel", AutoSize = true, Height = 30, DialogResult = DialogResult.Cancel, Margin = new Padding(6, 0, 0, 0) };
            _ok = new Button { Text = "Use as filter", AutoSize = true, Height = 30, Tag = UiRole.Primary, Margin = new Padding(6, 0, 0, 0), Padding = new Padding(8, 0, 8, 0) };
            _ok.Click += (s, e) => Accept();
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(_ok);
            CancelButton = cancel;

            Controls.Add(_grid);
            Controls.Add(top);
            Controls.Add(buttons);
            _grid.BringToFront();

            _search.TextChanged += (s, e) => Fill(null);
            _managed.CheckedChanged += (s, e) => Fill(null);
            Fill(current);
        }

        /// <summary>Enter chooses (also from the search box or the grid), arrow keys move through the list while typing.</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Enter && !(ActiveControl is Button))
            {
                Accept();
                return true;
            }
            if ((keyData == Keys.Down || keyData == Keys.Up) && _search.Focused && _grid.RowCount > 0)
            {
                var index = Math.Max(0, Math.Min(_grid.RowCount - 1, (_grid.CurrentRow?.Index ?? -1) + (keyData == Keys.Down ? 1 : -1)));
                _grid.CurrentCell = _grid.Rows[index].Cells[0];
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>The solutions shown for a search text (unmanaged first, then by name).</summary>
        public static List<SolutionInfo> Filter(IEnumerable<SolutionInfo> solutions, string search, bool showManaged)
        {
            var text = (search ?? string.Empty).Trim();
            return solutions
                .Where(s => showManaged || !s.IsManaged)
                .Where(s => text.Length == 0
                            || (s.FriendlyName ?? string.Empty).IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0
                            || (s.UniqueName ?? string.Empty).IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(s => s.IsManaged)
                .ThenBy(s => s.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        /// <summary>Number of rows shown – for tests.</summary>
        internal int RowCount => _grid.RowCount;

        /// <summary>Search text – for tests.</summary>
        internal string SearchText
        {
            get => _search.Text;
            set => _search.Text = value;
        }

        private void Fill(SolutionInfo select)
        {
            var keep = select ?? _grid.CurrentRow?.Tag as SolutionInfo;
            var list = Filter(_all, _search.Text, _managed.Checked);
            var rows = list.Select(s =>
            {
                var row = new DataGridViewRow { Tag = s };
                row.CreateCells(_grid, s.FriendlyName, s.UniqueName, s.Version, s.IsManaged ? "Managed" : "Unmanaged");
                return row;
            }).ToArray();
            _grid.Rows.Clear();
            _grid.Rows.AddRange(rows); // one layout pass, also for hundreds of solutions
            var managedCount = _all.Count(s => s.IsManaged);
            _count.Text = $"{rows.Length} of {_all.Count}" + (!_managed.Checked && managedCount > 0 ? $"  ({managedCount} managed hidden)" : "");
            var match = rows.FirstOrDefault(r => keep != null && ((SolutionInfo)r.Tag).Id == keep.Id) ?? rows.FirstOrDefault();
            if (match != null) _grid.CurrentCell = match.Cells[0];
            _ok.Enabled = rows.Length > 0;
        }

        private void Accept()
        {
            if (!(_grid.CurrentRow?.Tag is SolutionInfo solution)) return;
            Chosen = solution;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UiTheme.Apply(this);
            BackColor = UiTheme.Surface;
            _ok.BackColor = UiTheme.Accent;
            _ok.ForeColor = Color.White;
            _search.Focus();
        }

        /// <summary>Shows the picker; null = cancelled.</summary>
        public static SolutionInfo Pick(IWin32Window owner, IList<SolutionInfo> solutions, SolutionInfo current)
        {
            using (var picker = new SolutionPicker(solutions, current))
                return picker.ShowDialog(owner) == DialogResult.OK ? picker.Chosen : null;
        }
    }
}
