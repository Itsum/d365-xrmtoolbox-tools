using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Itsum.Shared;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Itsum.TranslationManager
{
    /// <summary>One text that changes (import, copy to another environment).</summary>
    internal sealed class LabelChange
    {
        public TranslationItem Item;
        public int Lcid;
        public string OldValue;
        public string NewValue;

        /// <summary>
        /// The texts only differ by leading/trailing spaces (Excel and AI tools often drop them).
        /// Not a real change – offered unticked as an optional clean-up (NewValue = the trimmed current text).
        /// </summary>
        public bool WhitespaceOnly;
    }

    internal sealed class ImportRow
    {
        public string Key;
        public string Table;
        public readonly Dictionary<int, string> Values = new Dictionary<int, string>();
    }

    /// <summary>Export/import of labels (CSV for Excel, JSON for AI tools) and comparison between environments.</summary>
    internal static class TranslationTransfer
    {
        /// <summary>Stable key of a text – the same in every environment the solution was deployed to.</summary>
        public static string KeyOf(TranslationItem i)
        {
            var isOption = i.Kind == ItemKind.OptionLabel || i.Kind == ItemKind.StateLabel || i.Kind == ItemKind.BooleanLabel;
            return string.Join("|", i.Entity, i.Kind, i.Attribute ?? "", isOption ? i.OptionValue.ToString() : "", i.GlobalOptionSet ?? "",
                i.FormId == Guid.Empty ? "" : i.FormId.ToString("D"), i.ElementId ?? "", i.RelationshipName ?? "");
        }

        public static string TypeText(TranslationItem i)
        {
            switch (i.Kind)
            {
                case ItemKind.EntityDisplayName: return "Table display name";
                case ItemKind.EntityPluralName: return "Table plural name";
                case ItemKind.EntityDescription: return "Table description";
                case ItemKind.AttributeDisplayName: return "Column display name";
                case ItemKind.AttributeDescription: return "Column description";
                case ItemKind.OptionLabel: return i.GlobalOptionSet != null ? "Global choice value" : "Choice value";
                case ItemKind.StateLabel: return "Status value";
                case ItemKind.BooleanLabel: return "Yes/No label";
                case ItemKind.FormTab: return "Form tab";
                case ItemKind.FormSection: return "Form section";
                case ItemKind.FormCell: return "Form field label";
                case ItemKind.RelationshipLabel: return "“Related” menu label";
                default: return i.Kind.ToString();
            }
        }

        public static string WhereText(TranslationItem i)
        {
            switch (i.Kind)
            {
                case ItemKind.EntityDisplayName:
                case ItemKind.EntityPluralName:
                case ItemKind.EntityDescription:
                    return i.Entity;
                case ItemKind.OptionLabel:
                case ItemKind.StateLabel:
                case ItemKind.BooleanLabel:
                    return (i.GlobalOptionSet ?? i.Entity + "." + i.Attribute) + " = " + i.OptionValue;
                case ItemKind.FormTab:
                case ItemKind.FormSection:
                case ItemKind.FormCell:
                    return $"Form “{i.FormName}” ({i.FormType}) › {i.ElementName}";
                case ItemKind.RelationshipLabel:
                    return i.RelationshipName;
                default:
                    return i.Entity + "." + i.Attribute;
            }
        }

        private static string LanguageHeader(int lcid) => $"{Languages.Name(lcid)} ({lcid})";

        #region Export

        public static void ExportCsv(string path, IEnumerable<TranslationItem> items, IList<int> languages)
        {
            Csv.Write(path,
                new[] { "Key", "Table", "Type", "Where" }.Concat(languages.Select(LanguageHeader)),
                items.Select(i => new[] { KeyOf(i), i.Entity, TypeText(i), WhereText(i) }.Concat(languages.Select(i.Get))));
        }

        public static void ExportJson(string path, IEnumerable<TranslationItem> items, IList<int> languages, string environment)
        {
            var root = new JObject
            {
                ["tool"] = "Itsum Translation Manager",
                ["environment"] = environment,
                ["exported"] = DateTime.Now.ToString("s"),
                ["languages"] = new JObject(languages.Select(l => new JProperty(l.ToString(), Languages.Name(l)))),
                ["instructions"] = "Fill in or correct the texts in 'labels' (key = language code). Do not change 'key'. " +
                                   "Keep the meaning short like UI labels. Then import this file in the Itsum Translation Manager.",
                ["items"] = new JArray(items.Select(i => new JObject
                {
                    ["key"] = KeyOf(i),
                    ["table"] = i.Entity,
                    ["type"] = TypeText(i),
                    ["where"] = WhereText(i),
                    ["labels"] = new JObject(languages.Select(l => new JProperty(l.ToString(), i.Get(l))))
                }))
            };
            File.WriteAllText(path, root.ToString(Formatting.Indented), new UTF8Encoding(false));
        }

        #endregion

        #region Import

        /// <summary>Reads a file written by the export (CSV or JSON), possibly edited in Excel or by an AI.</summary>
        public static List<ImportRow> Read(string path)
        {
            return Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) ? ReadJson(path) : ReadCsv(path);
        }

        private static List<ImportRow> ReadCsv(string path)
        {
            var rows = Csv.Read(path);
            if (rows.Count < 2) return new List<ImportRow>();
            var header = rows[0];
            var keyIndex = header.FindIndex(h => h.Trim().Equals("Key", StringComparison.OrdinalIgnoreCase));
            var tableIndex = header.FindIndex(h => h.Trim().Equals("Table", StringComparison.OrdinalIgnoreCase));
            if (keyIndex < 0) throw new InvalidDataException("The CSV has no “Key” column – please use a file exported by this tool.");

            var languageColumns = new Dictionary<int, int>();
            for (var c = 0; c < header.Count; c++)
            {
                var match = Regex.Match(header[c], @"\((\d{4,5})\)\s*$");
                if (match.Success) languageColumns[c] = int.Parse(match.Groups[1].Value);
            }

            var result = new List<ImportRow>();
            foreach (var row in rows.Skip(1))
            {
                if (keyIndex >= row.Count || string.IsNullOrWhiteSpace(row[keyIndex])) continue;
                var item = new ImportRow { Key = row[keyIndex].Trim(), Table = tableIndex >= 0 && tableIndex < row.Count ? row[tableIndex].Trim() : null };
                foreach (var pair in languageColumns)
                    if (pair.Key < row.Count) item.Values[pair.Value] = row[pair.Key];
                result.Add(item);
            }
            return result;
        }

        private static List<ImportRow> ReadJson(string path)
        {
            var token = JToken.Parse(File.ReadAllText(path, Encoding.UTF8));
            var items = token is JArray array ? array : token["items"] as JArray;
            if (items == null) throw new InvalidDataException("The JSON has no “items” list – please use a file exported by this tool.");

            var result = new List<ImportRow>();
            foreach (var entry in items.OfType<JObject>())
            {
                var key = (string)entry["key"];
                if (string.IsNullOrWhiteSpace(key)) continue;
                var row = new ImportRow { Key = key.Trim(), Table = (string)entry["table"] };
                if (entry["labels"] is JObject labels)
                {
                    foreach (var property in labels.Properties())
                        if (int.TryParse(property.Name, out var lcid)) row.Values[lcid] = (string)property.Value ?? string.Empty;
                }
                result.Add(row);
            }
            return result;
        }

        /// <summary>Texts that differ between the file and the loaded labels.</summary>
        public static List<LabelChange> Diff(IEnumerable<ImportRow> rows, IDictionary<string, TranslationItem> itemsByKey, ICollection<int> languages,
            out int unknown, out int locked)
        {
            unknown = 0;
            locked = 0;
            var changes = new List<LabelChange>();
            foreach (var row in rows)
            {
                if (!itemsByKey.TryGetValue(row.Key, out var item))
                {
                    unknown++;
                    continue;
                }
                foreach (var pair in row.Values.Where(p => languages.Contains(p.Key)))
                {
                    var value = (pair.Value ?? string.Empty).Trim();
                    var current = item.Get(pair.Key);
                    if (value == current) continue;
                    if (value.Length == 0 && !item.AllowEmpty) continue; // never clear a name by import
                    if (!item.CanEdit)
                    {
                        locked++;
                        continue;
                    }
                    // " Name" in Dynamics vs. "Name" in the file: same text – only offer to remove the spaces
                    var whitespaceOnly = value == current.Trim();
                    changes.Add(new LabelChange { Item = item, Lcid = pair.Key, OldValue = current, NewValue = value, WhitespaceOnly = whitespaceOnly });
                }
            }
            return changes;
        }

        #endregion

        #region Compare environments

        /// <summary>
        /// Saved texts of <paramref name="source"/> that differ in <paramref name="target"/> (only non-empty source texts).
        /// </summary>
        public static List<LabelChange> Compare(EntityTranslations source, EntityTranslations target, IList<int> languages)
        {
            var targetByKey = new Dictionary<string, TranslationItem>();
            foreach (var item in target.Translatable) targetByKey[KeyOf(item)] = item;

            var changes = new List<LabelChange>();
            foreach (var item in source.Translatable)
            {
                if (!targetByKey.TryGetValue(KeyOf(item), out var other) || !other.CanEdit) continue;
                foreach (var lcid in languages)
                {
                    var value = item.GetOriginal(lcid);
                    if (string.IsNullOrEmpty(value) || value == other.Get(lcid)) continue;
                    changes.Add(new LabelChange { Item = other, Lcid = lcid, OldValue = other.Get(lcid), NewValue = value });
                }
            }
            return changes;
        }

        #endregion
    }
}
