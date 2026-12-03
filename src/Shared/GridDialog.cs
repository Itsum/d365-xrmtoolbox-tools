using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Label = System.Windows.Forms.Label;

namespace D365Tools.Shared
{
    /// <summary>
    /// Themed dialog with an info text and a grid – used for change previews (with check boxes),
    /// audit log size and record history (read-only, exportable).
    /// </summary>
    internal sealed class GridDialog : Form
    {
        private const string CheckColumn = "chk";
        private readonly bool _checkable;
        private readonly FlowLayoutPanel _buttons;

        public DataGridView Grid { get; }

        /// <summary>Text of the button the user clicked (null = closed/cancelled).</summary>
        public string ChosenAction { get; private set; }

        public GridDialog(string title, string info, string[] columns, bool checkable)
        {
            _checkable = checkable;
            Text = title;
            Width = 1100;
            Height = 650;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            Font = UiTheme.Regular;

            var infoLabel = UiTheme.Role(new Label { Text = info, Dock = DockStyle.Top, Height = 54, Padding = new Padding(12, 8, 12, 4), AutoEllipsis = true }, UiRole.Explain);

            Grid = new DataGridView { Dock = DockStyle.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = true };
            UiTheme.StyleGrid(Grid);
            if (checkable)
            {
                var check = UiTheme.CheckColumn(CheckColumn, "", 34);
                Grid.Columns.Add(check);
                Grid.CurrentCellDirtyStateChanged += (s, e) =>
                {
                    if (Grid.IsCurrentCellDirty) Grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
                };
                Grid.KeyDown += (s, e) =>
                {
                    if (e.KeyCode != Keys.Space || Grid.SelectedRows.Count < 2) return;
                    e.Handled = true;
                    var value = !Grid.SelectedRows.Cast<DataGridViewRow>().All(r => Equals(r.Cells[CheckColumn].Value, true));
                    foreach (DataGridViewRow r in Grid.SelectedRows) r.Cells[CheckColumn].Value = value;
                };
            }
            foreach (var name in columns)
            {
                var col = UiTheme.TextColumn("c" + Grid.Columns.Count, name, 140, fill: name.StartsWith("*"));
                col.HeaderText = name.TrimStart('*');
                Grid.Columns.Add(col);
            }

            _buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8, 8, 8, 6) };

            Controls.Add(Grid);
            Controls.Add(infoLabel);
            Controls.Add(_buttons);
            Grid.BringToFront();
        }

        /// <summary>"Select all/none" – call after the action buttons (buttons are laid out right to left).</summary>
        public void AddSelectionButtons()
        {
            AddButton("Select none", false, () => SetAll(false));
            AddButton("Select all", false, () => SetAll(true));
        }

        public void AddRow(object tag, bool check, params string[] values)
        {
            var row = new DataGridViewRow { Tag = tag };
            row.CreateCells(Grid);
            var offset = 0;
            if (_checkable)
            {
                row.Cells[0].Value = check;
                offset = 1;
            }
            for (var i = 0; i < values.Length && i + offset < row.Cells.Count; i++) row.Cells[i + offset].Value = values[i];
            Grid.Rows.Add(row);
        }

        /// <summary>Adds a button; buttons are laid out right to left in the order they are added.</summary>
        public Button AddButton(string text, bool closes, Action onClick = null, bool primary = false)
        {
            var button = new Button { Text = text, AutoSize = true, Height = 30, Margin = new Padding(6, 0, 0, 0), Padding = new Padding(8, 0, 8, 0) };
            button.Click += (s, e) =>
            {
                onClick?.Invoke();
                if (!closes) return;
                ChosenAction = text;
                DialogResult = DialogResult.OK;
                Close();
            };
            if (primary) button.Tag = UiRole.Primary;
            _buttons.Controls.Add(button);
            return button;
        }

        /// <summary>"Export CSV…" button for read-only lists.</summary>
        public void AddExportButton(string fileName)
        {
            AddButton("Export CSV…", false, () =>
            {
                using (var dialog = new SaveFileDialog { Filter = "CSV (Excel)|*.csv", FileName = fileName })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    var columns = Grid.Columns.Cast<DataGridViewColumn>().Where(c => c.Name != CheckColumn).ToList();
                    Csv.Write(dialog.FileName, columns.Select(c => c.HeaderText),
                        Grid.Rows.Cast<DataGridViewRow>().Select(r => columns.Select(c => Convert.ToString(r.Cells[c.Index].Value))));
                }
            });
        }

        public IEnumerable<object> CheckedTags =>
            Grid.Rows.Cast<DataGridViewRow>().Where(r => Equals(r.Cells[CheckColumn].Value, true)).Select(r => r.Tag);

        private void SetAll(bool value)
        {
            foreach (DataGridViewRow r in Grid.Rows) r.Cells[CheckColumn].Value = value;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UiTheme.Apply(this);
            BackColor = UiTheme.Surface;
            foreach (var button in _buttons.Controls.OfType<Button>().Where(b => Equals(b.Tag, UiRole.Primary)))
            {
                button.BackColor = UiTheme.Accent;
                button.ForeColor = Color.White;
            }
        }
    }

    internal static class InputDialog
    {
        /// <summary>Simple themed text prompt; returns null when cancelled.</summary>
        public static string Prompt(IWin32Window owner, string title, string text, string value = "")
        {
            using (var form = new Form
            {
                Text = title,
                Width = 560,
                Height = 190,
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                Font = UiTheme.Regular
            })
            {
                var label = new Label { Text = text, Left = 14, Top = 12, Width = 520, Height = 40 };
                var box = new TextBox { Text = value, Left = 14, Top = 56, Width = 515 };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 368, Top = 96, Width = 76, Height = 28 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 452, Top = 96, Width = 76, Height = 28 };
                form.Controls.AddRange(new Control[] { label, box, ok, cancel });
                form.AcceptButton = ok;
                form.CancelButton = cancel;
                UiTheme.Apply(form);
                form.BackColor = UiTheme.Surface;
                return form.ShowDialog(owner) == DialogResult.OK ? box.Text.Trim() : null;
            }
        }
    }
}
