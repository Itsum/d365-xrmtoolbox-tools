using System;
using System.Windows.Forms;

namespace D365Tools.Shared
{
    internal static class Dialogs
    {
        /// <summary>Test hook (UI smoke test): answers confirmations without showing a dialog. Null in XrmToolBox.</summary>
        internal static Func<string, bool> ConfirmOverride { get; set; }

        /// <summary>Yes/No confirmation before writing to Dataverse.</summary>
        public static bool Confirm(IWin32Window owner, string text, string caption, bool warning)
        {
            if (ConfirmOverride != null) return ConfirmOverride(text);
            return MessageBox.Show(owner, text, caption, MessageBoxButtons.YesNo,
                warning ? MessageBoxIcon.Warning : MessageBoxIcon.Question) == DialogResult.Yes;
        }
    }
}
