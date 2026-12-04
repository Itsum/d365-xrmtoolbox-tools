using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Itsum.Shared
{
    /// <summary>One saved (or failed) change – for change management / documentation.</summary>
    internal sealed class ChangeLogEntry
    {
        public DateTime Time { get; set; } = DateTime.Now;
        /// <summary>Name of the XrmToolBox connection (only local – the URL identifies the environment).</summary>
        public string Environment { get; set; }
        public string EnvironmentUrl { get; set; }
        public string Table { get; set; }
        public string Component { get; set; }
        public string Where { get; set; }
        public string Language { get; set; }
        public string OldValue { get; set; }
        public string NewValue { get; set; }
        public string Result { get; set; }
        public string Solution { get; set; }
    }

    /// <summary>Everything saved in this session; exported as CSV on request.</summary>
    internal sealed class ChangeLog
    {
        public readonly List<ChangeLogEntry> Entries = new List<ChangeLogEntry>();

        public event EventHandler Changed;

        public void Add(ChangeLogEntry entry)
        {
            Entries.Add(entry);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Export(IWin32Window owner, string toolName)
        {
            if (Entries.Count == 0)
            {
                MessageBox.Show(owner, "Nothing has been saved in this session yet.", "Change log", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var dialog = new SaveFileDialog
            {
                Filter = "CSV (Excel)|*.csv",
                FileName = $"{toolName.Replace(" ", "")}-changes-{DateTime.Now:yyyyMMdd-HHmm}.csv"
            })
            {
                if (dialog.ShowDialog(owner) != DialogResult.OK) return;
                Csv.Write(dialog.FileName,
                    // the URL identifies the environment for everyone; the connection name is only meaningful on this PC
                    new[] { "Time", "Environment URL", "Table", "Component", "Where", "Language", "Old value", "New value", "Result", "Solution", "Connection name" },
                    Entries.Select(e => new[]
                    {
                        e.Time.ToString("yyyy-MM-dd HH:mm:ss"), string.IsNullOrEmpty(e.EnvironmentUrl) ? e.Environment : e.EnvironmentUrl,
                        e.Table, e.Component, e.Where, e.Language, e.OldValue, e.NewValue, e.Result, e.Solution, e.Environment
                    }));
            }
        }
    }

    /// <summary>CSV that opens correctly in Excel (UTF-8 BOM, list separator of the current culture).</summary>
    internal static class Csv
    {
        public static string Separator => CultureInfo.CurrentCulture.TextInfo.ListSeparator;

        public static void Write(string path, IEnumerable<string> header, IEnumerable<IEnumerable<string>> rows)
        {
            var sep = Separator;
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(sep, header.Select(v => Escape(v, sep))));
            foreach (var row in rows) sb.AppendLine(string.Join(sep, row.Select(v => Escape(v, sep))));
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }

        private static string Escape(string value, string sep)
        {
            value = value ?? string.Empty;
            return value.Contains(sep) || value.Contains("\"") || value.Contains("\n") || value.Contains("\r")
                ? "\"" + value.Replace("\"", "\"\"") + "\""
                : value;
        }

        /// <summary>Reads a CSV file; the separator (; , or tab) is detected from the header line.</summary>
        public static List<List<string>> Read(string path)
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            var firstLine = text.Split('\n')[0];
            var sep = new[] { ';', ',', '\t' }.OrderByDescending(c => firstLine.Count(ch => ch == c)).First();

            var rows = new List<List<string>>();
            var row = new List<string>();
            var field = new StringBuilder();
            var quoted = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else field.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == sep) { row.Add(field.ToString()); field.Clear(); }
                else if (c == '\r') { }
                else if (c == '\n')
                {
                    row.Add(field.ToString());
                    field.Clear();
                    if (row.Any(v => v.Length > 0)) rows.Add(row);
                    row = new List<string>();
                }
                else field.Append(c);
            }
            row.Add(field.ToString());
            if (row.Any(v => v.Length > 0)) rows.Add(row);
            return rows;
        }
    }
}
