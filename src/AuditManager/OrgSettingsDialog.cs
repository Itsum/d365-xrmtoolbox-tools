using System;
using System.Linq;
using System.Windows.Forms;
using Itsum.Shared;
using Label = System.Windows.Forms.Label;

namespace Itsum.AuditManager
{
    /// <summary>Organization-wide audit settings of one environment: on/off, user access logging, retention.</summary>
    internal sealed class OrgSettingsDialog : Form
    {
        private static readonly (int days, string text)[] Retention =
        {
            (-1, "Forever"), (30, "30 days"), (90, "90 days"), (180, "180 days"), (365, "1 year"),
            (730, "2 years"), (1095, "3 years"), (1825, "5 years"), (2555, "7 years"), (3650, "10 years")
        };

        private readonly CheckBox _audit, _userAccess;
        private readonly ComboBox _retention;
        private readonly int? _originalRetention;

        public OrgSettingsDialog(string environment, bool auditEnabled, bool userAccess, int? retentionDays)
        {
            _originalRetention = retentionDays;
            Text = $"Organization audit settings – {environment}";
            Width = 560;
            Height = 330;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            Font = UiTheme.Regular;
            ToolIcon.Apply(this);

            _audit =new CheckBox { Text = "Start auditing (organization-wide)", Checked = auditEnabled, Left = 18, Top = 18, Width = 500 };
            var auditHint = UiTheme.Role(new Label { Text = "Table and column auditing only takes effect while this is on.", Left = 36, Top = 42, Width = 490 }, UiRole.Secondary);
            _userAccess = new CheckBox { Text = "Log user access (when users sign in)", Checked = userAccess, Left = 18, Top = 74, Width = 500 };
            var retentionLabel = new Label { Text = "Keep audit logs for:", Left = 18, Top = 116, Width = 140 };
            _retention = new ComboBox { Left = 160, Top = 112, Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
            foreach (var option in Retention) _retention.Items.Add(option.text);
            if (retentionDays.HasValue && Retention.All(r => r.days != retentionDays.Value)) _retention.Items.Add($"{retentionDays.Value} days (current)");
            var index = retentionDays.HasValue ? Array.FindIndex(Retention, r => r.days == retentionDays.Value) : 0;
            _retention.SelectedIndex = index >= 0 ? index : _retention.Items.Count - 1;
            _retention.Enabled = retentionDays.HasValue;
            var retentionHint = UiTheme.Role(new Label
            {
                Text = retentionDays.HasValue
                    ? "Applies to audit records created from now on. Audit data uses log capacity."
                    : "Retention cannot be read in this environment (not available in this version).",
                Left = 36, Top = 146, Width = 490, Height = 36
            }, UiRole.Secondary);

            var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Left = 340, Top = 236, Width = 90, Height = 30, Tag = UiRole.Primary };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 438, Top = 236, Width = 90, Height = 30 };
            Controls.AddRange(new Control[] { _audit, auditHint, _userAccess, retentionLabel, _retention, retentionHint, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
        }

        public bool AuditEnabled => _audit.Checked;
        public bool UserAccess => _userAccess.Checked;

        /// <summary>Selected retention in days (-1 = forever); null when retention is not available.</summary>
        public int? RetentionDays
        {
            get
            {
                if (!_retention.Enabled) return null;
                return _retention.SelectedIndex < Retention.Length ? Retention[_retention.SelectedIndex].days : _originalRetention;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UiTheme.Apply(this);
            BackColor = UiTheme.Surface;
            foreach (var box in Controls.OfType<CheckBox>()) box.ForeColor = UiTheme.TextPrimary;
            _retention.BackColor = UiTheme.Input;
            _retention.ForeColor = UiTheme.TextPrimary;
            foreach (var button in Controls.OfType<Button>().Where(b => Equals(b.Tag, UiRole.Primary)))
            {
                button.BackColor = UiTheme.Accent;
                button.ForeColor = System.Drawing.Color.White;
            }
        }
    }
}
