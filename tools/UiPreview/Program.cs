using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using D365Tools.AuditManager;
using D365Tools.Shared;
using D365Tools.TranslationManager;
using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using XrmToolBox.Extensibility;
using SolutionInfo = D365Tools.Shared.SolutionInfo;

namespace D365Tools.UiPreview
{
    /// <summary>Screenshots with sample data (light + dark) and a no-connection smoke test – no Dataverse needed.</summary>
    internal static class Program
    {
        private static readonly List<string> UiErrors = new List<string>();

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => UiErrors.Add(e.Exception.GetType().Name + ": " + e.Exception.Message);

            var outDir = args.Length > 0 ? args[0] : AppDomain.CurrentDomain.BaseDirectory;
            var mode = args.Length > 1 ? args[1] : "all";
            Directory.CreateDirectory(outDir);

            // Run inside a real message loop (like XrmToolBox) so WinForms cleans up its windows on exit
            var exitCode = 0;
            var start = new Timer { Interval = 1 };
            start.Tick += (s, e) =>
            {
                start.Stop();
                exitCode = Run(outDir, mode);
                Application.ExitThread();
            };
            start.Start();
            Application.Run();
            return exitCode;
        }

        private static int Run(string outDir, string mode)
        {
            var report = new List<string>();
            try
            {
                if (mode != "smoke")
                {
                    foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
                    {
                        var suffix = theme == ThemeMode.Dark ? "dark" : "light";
                        Render(() => BuildAudit(), theme, Path.Combine(outDir, $"audit-manager-{suffix}.png"));
                        Render(() => BuildTranslation(), theme, Path.Combine(outDir, $"translation-manager-{suffix}.png"));
                    }
                }
                if (mode != "render")
                {
                    report.AddRange(Smoke("Audit Manager", () => new AuditManagerControl()));
                    report.AddRange(Smoke("Translation Manager", () => new TranslationManagerControl()));
                    report.AddRange(SaveWhileWorkingAudit());
                    report.AddRange(SaveWhileWorkingTranslation());
                    report.AddRange(ColumnDetails());
                    report.AddRange(TransferAndScope(outDir));
                }
            }
            catch (Exception ex)
            {
                report.Add("FAIL  harness: " + ex);
            }

            // let pending timers/callbacks run so errors after closing are caught too
            for (var i = 0; i < 20; i++)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(25);
            }
            report.AddRange(UiErrors.Select(e => "FAIL  UI thread: " + e));
            File.WriteAllLines(Path.Combine(outDir, "smoke-test.txt"), report);
            return report.Any(l => l.StartsWith("FAIL")) ? 1 : 0;
        }

        #region Helpers

        private static T Field<T>(object o, string name) =>
            (T)o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(o);

        private static void SetField(object o, string name, object value) =>
            o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(o, value);

        private static object Call(object o, string name, params object[] args) =>
            o.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(o, args);

        private static DataverseEnvironment Env(string name, Color color, bool primary, IOrganizationService service = null) =>
            new DataverseEnvironment(new ConnectionDetail(true)
            {
                ConnectionName = name,
                WebApplicationUrl = $"https://contoso-{name.ToLowerInvariant()}.crm4.dynamics.com/",
                EnvironmentColor = color,
                EnvironmentTextColor = Color.White
            }, service, primary)
            {
                Languages = new EnvLanguages { Base = 1033, Provisioned = new[] { 1033, 1031, 1036 } }
            };

        private static Dictionary<int, string> L(string en, string de) => new Dictionary<int, string> { [1033] = en, [1031] = de };

        private static void Render(Func<Control> build, ThemeMode theme, string file)
        {
            var control = build();
            using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
            {
                control.Dock = DockStyle.Fill;
                form.Controls.Add(control);
                form.Show();
                UiTheme.SetMode(theme);
                Application.DoEvents();
                if (control.Tag is Action afterShow) afterShow();
                Application.DoEvents();
                using (var bmp = new Bitmap(form.ClientSize.Width, form.ClientSize.Height))
                {
                    control.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.ClientSize));
                    bmp.Save(file, ImageFormat.Png);
                }
            }
        }

        #endregion

        #region Sample data

        private static Control BuildAudit(IOrganizationService service = null)
        {
            var c = new AuditManagerControl();
            var dev = Env("DEV", Color.FromArgb(16, 124, 16), true, service);
            var test = Env("TEST", Color.FromArgb(202, 80, 16), false, service);
            var prod = Env("PROD", Color.FromArgb(164, 38, 44), false, service);
            Field<List<DataverseEnvironment>>(c, "_envs").AddRange(new[] { dev, test, prod });
            SetField(c, "_languageInfo", dev.Languages);
            SetField(c, "_languages", new List<int> { 1033, 1031 });

            var org = Field<Dictionary<DataverseEnvironment, OrgAuditInfo>>(c, "_orgAudit");
            org[dev] = new OrgAuditInfo { IsAuditEnabled = true, OrganizationId = Guid.NewGuid() };
            org[test] = new OrgAuditInfo { IsAuditEnabled = true, OrganizationId = Guid.NewGuid() };
            org[prod] = new OrgAuditInfo { IsAuditEnabled = false, OrganizationId = Guid.NewGuid() };

            AuditFlag F(bool v) => new AuditFlag { Exists = true, CanChange = true, Original = v, Current = v };
            T Row<T>(T row, Dictionary<int, string> labels) where T : AuditRowBase
            {
                foreach (var p in labels) row.Labels[p.Key] = p.Value;
                return row;
            }

            var entities = Field<Dictionary<string, AuditEntityRow>>(c, "_entities");
            var account = Row(new AuditEntityRow { LogicalName = "account", AttributesLoaded = true }, L("Account", "Firma"));
            account.Flags[dev] = F(true); account.Flags[test] = F(true); account.Flags[prod] = F(false);
            var contact = Row(new AuditEntityRow { LogicalName = "contact", AttributesLoaded = true }, L("Contact", "Kontakt"));
            contact.Flags[dev] = F(true); contact.Flags[test] = F(true); contact.Flags[prod] = F(true);
            var order = Row(new AuditEntityRow { LogicalName = "salesorder", AttributesLoaded = true }, L("Order", "Auftrag"));
            order.Flags[dev] = F(false); order.Flags[test] = F(false); order.Flags[prod] = F(false);
            order.Flags[dev].Current = true;
            var custom = Row(new AuditEntityRow { LogicalName = "contoso_project", IsCustom = true, AttributesLoaded = true }, L("Project", "Projekt"));
            custom.Flags[dev] = F(true); custom.Flags[test] = F(true); custom.Flags[prod] = AuditFlag.Missing();
            foreach (var e in new[] { account, contact, order, custom }) entities[e.LogicalName] = e;

            void Attr(AuditEntityRow e, string name, string en, string de, string type, bool d, bool t, bool p, bool isCustom = false)
            {
                var a = Row(new AuditAttributeRow { Entity = e, LogicalName = name, TypeName = type, IsCustom = isCustom }, L(en, de));
                a.Flags[dev] = F(d); a.Flags[test] = F(t); a.Flags[prod] = F(p);
                e.Attributes[name] = a;
            }
            Attr(account, "accountnumber", "Account Number", "Firmennummer", "Text", true, true, true);
            Attr(account, "creditlimit", "Credit Limit", "Kreditlimit", "Currency", true, true, false);
            Attr(account, "emailaddress1", "Email", "E-Mail", "Text", true, false, false);
            Attr(account, "industrycode", "Industry", "Branche", "Choice", false, false, false);
            Attr(account, "name", "Account Name", "Firmenname", "Text", true, true, true);
            Attr(account, "ownerid", "Owner", "Besitzer", "Owner", true, true, true);
            Attr(account, "parentaccountid", "Parent Account", "Übergeordnete Firma", "Lookup", false, false, false);
            Attr(account, "primarycontactid", "Primary Contact", "Primärer Kontakt", "Lookup", true, true, true);
            Attr(account, "revenue", "Annual Revenue", "Jahresumsatz", "Currency", true, true, true);
            Attr(account, "statecode", "Status", "Status", "Status", true, true, true);
            Attr(account, "contoso_segment", "Segment", "", "Choice", true, true, false, true);
            account.Attributes["emailaddress1"].Flags[prod].Current = true;
            account.Attributes["creditlimit"].Flags[prod].Error = "Principal user is missing prvWriteEntity privilege.";
            account.Attributes["creditlimit"].Flags[prod].Current = true;

            Call(c, "RebuildColumns", Field<DataGridView>(c, "_gridEntities"), false);
            Call(c, "RebuildColumns", Field<DataGridView>(c, "_gridFields"), true);
            Call(c, "RebuildAlignMenu");
            Call(c, "RebuildLanguageMenu");
            c.Tag = new Action(() =>
            {
                Call(c, "ApplyTheme");
                Call(c, "FillEntityGrid");
                Call(c, "UpdatePendingCount");
                var log = Field<LogPanel>(c, "_log");
                log.Info("[DEV] 3 table(s) loaded. Organization auditing: on");
                log.Info("[PROD] 3 table(s) loaded. Organization auditing: OFF");
                log.Warn("Not found in any environment: contoso_foo");
            });
            return c;
        }

        private static Control BuildTranslation(IOrganizationService service = null)
        {
            var c = new TranslationManagerControl();
            var env = Env("TEST", Color.FromArgb(202, 80, 16), true, service);
            if (service != null)
                typeof(PluginControlBase).GetProperty("Service").GetSetMethod(true).Invoke(c, new object[] { service });
            SetField(c, "_env", env);
            SetField(c, "_envLanguages", env.Languages);
            SetField(c, "_languages", new List<int> { 1033, 1031 });

            SetField(c, "_entityList", new List<EntityListItem>
            {
                new EntityListItem { LogicalName = "account", Labels = L("Account", "Firma") },
                new EntityListItem { LogicalName = "contact", Labels = L("Contact", "Kontakt") },
                new EntityListItem { LogicalName = "contoso_project", Labels = new Dictionary<int, string> { [1033] = "Project" }, IsCustom = true },
                new EntityListItem { LogicalName = "salesorder", Labels = L("Order", "Auftrag") }
            });

            var d = new EntityTranslations { LogicalName = "account", Label = "Account" };
            TranslationItem I(ItemKind kind, Dictionary<int, string> labels, string i1, string i2, string i3, Action<TranslationItem> setup = null)
            {
                var item = new TranslationItem { Kind = kind, Entity = "account", EntityLabel = "Account", Info1 = i1, Info2 = i2, Info3 = i3 };
                item.Load(labels);
                setup?.Invoke(item);
                return item;
            }
            d.EntityItems.Add(I(ItemKind.EntityDisplayName, L("Account", "Firma"), "Display name", "DisplayName", "account"));
            d.EntityItems.Add(I(ItemKind.EntityPluralName, L("Accounts", "Firmen"), "Plural name", "DisplayCollectionName", "account"));
            d.EntityItems.Add(I(ItemKind.EntityDescription, L("Business that represents a customer.", "Unternehmen, das einen Kunden darstellt."), "Description", "Description", "account"));

            void AddField(string name, string type, string en, string de, Action<TranslationItem> setup = null) =>
                d.FieldItems.Add(I(ItemKind.AttributeDisplayName, L(en, de), name, type, "Display name", x => { x.Attribute = name; x.AttributeLabel = en; x.AttributeType = type; setup?.Invoke(x); }));
            AddField("accountnumber", "Text", "Account Number", "Firmennummer");
            AddField("creditlimit", "Currency", "Credit Limit", "Kreditlimit");
            AddField("contoso_segment", "Choice", "Segment", "");
            AddField("emailaddress1", "Text", "Email", "E-Mail");
            AddField("industrycode", "Choice", "Industry", "Branche");
            AddField("name", "Text", "Account Name", "Firmenname", x => x.Set(1033, "Company Name"));
            AddField("ownerid", "Owner", "Owner", "Besitzer", x => { x.CanEdit = false; x.ReadOnlyReason = "This column must not be renamed (managed property IsRenameable = false)."; });
            AddField("primarycontactid", "Lookup", "Primary Contact", "Primärer Kontakt");
            AddField("revenue", "Currency", "Annual Revenue", "Jahresumsatz");

            d.OptionItems.Add(I(ItemKind.OptionLabel, L("Accounting", "Buchhaltung"), "industrycode", "1", "Choice", x => { x.Attribute = "industrycode"; x.OptionValue = 1; x.UsedByAttributes.Add("industrycode"); }));
            d.OptionItems.Add(I(ItemKind.OptionLabel, new Dictionary<int, string> { [1033] = "Large" }, "contoso_size  (global – contoso_size)", "2", "Global", x => { x.Attribute = "contoso_size"; x.OptionValue = 2; x.GlobalOptionSet = "contoso_size"; x.UsedByAttributes.Add("contoso_size"); }));

            var formId = Guid.NewGuid();
            d.FormItems.Add(I(ItemKind.FormTab, L("Summary", "Zusammenfassung"), "Account (Main)", "Tab", "SUMMARY_TAB", x => { x.FormId = formId; x.FormName = "Account"; x.FormType = "Main"; x.ElementKind = "Tab"; x.ElementName = "SUMMARY_TAB"; }));
            d.FormItems.Add(I(ItemKind.FormCell, L("Account Name", "Firmenname"), "Account (Main)", "Field", "name", x => { x.FormId = formId; x.FormName = "Account"; x.FormType = "Main"; x.ElementKind = "Field"; x.ElementName = "name"; x.Attribute = "name"; }));

            var quickCreate = Guid.NewGuid();
            d.FormItems.Add(I(ItemKind.FormCell, L("Name", "Name"), "Account (Quick create)", "Field", "name", x => { x.FormId = quickCreate; x.FormName = "Account Quick Create"; x.FormType = "Quick create"; x.ElementKind = "Field"; x.ElementName = "name"; x.Attribute = "name"; }));
            d.RelationshipItems.Add(I(ItemKind.RelationshipLabel, new Dictionary<int, string> { [1033] = "Primary contact for" }, "account_primary_contact", "“Related” menu on contact", "uses this label",
                x => { x.Attribute = "primarycontactid"; x.AttributeLabel = "Primary Contact"; x.RelationshipName = "account_primary_contact"; x.ReferencedEntity = "contact"; x.MenuBehavior = "uses this label"; }));
            var nameColumn = d.FieldItems.First(i => i.Attribute == "name");
            foreach (var (view, type) in new[] { ("Active Accounts", "Public view"), ("Account Lookup View", "Lookup view") })
                d.ViewItems.Add(new TranslationItem { Kind = ItemKind.ViewUsage, Entity = "account", Attribute = "name", AttributeLabel = "Account Name", ViewName = view, ViewType = type, LinkedItem = nameColumn, CanEdit = false, ReadOnlyReason = "Views have no own column label – the header shows the column's display name (edit it in the column row).", Info1 = view, Info2 = type });

            Field<Dictionary<string, EntityTranslations>>(c, "_details")["account"] = d;
            Field<HashSet<string>>(c, "_expanded").Add("account.name");

            c.Tag = new Action(() =>
            {
                Call(c, "RebuildLanguageColumns");
                Call(c, "RebuildLanguageMenu");
                Call(c, "ApplyTheme");
                Call(c, "FillEntityGrid");
                Field<PivotBar>(c, "_pivot").Select(1);
                Call(c, "FillDetailGrids");
                var fields = Field<Dictionary<ItemArea, DataGridView>>(c, "_grids")[ItemArea.Fields];
                var nameRow = fields.Rows.Cast<DataGridViewRow>().First(r => ((TranslationItem)r.Tag).Attribute == "name");
                fields.CurrentCell = nameRow.Cells["lang_1033"];
                Call(c, "UpdatePendingCount");
                Call(c, "UpdateExplain");
                Field<LogPanel>(c, "_log").Info("account: 9 columns, 2 choice values, 1 forms with 2 labels (1.2 s).");
            });
            return c;
        }

        #endregion

        #region Save while working (slow fake Dataverse)

        private static bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(20);
            }
            return condition();
        }

        private static string Check(bool ok, string name, string what) => $"{(ok ? "PASS" : "FAIL")}  {name}: {what}";

        private static IEnumerable<string> SaveWhileWorkingAudit()
        {
            const string name = "Audit Manager (save)";
            var results = new List<string>();
            var fake = new FakeOrganizationService(150);
            var c = (AuditManagerControl)BuildAudit(fake);
            Dialogs.ConfirmOverride = _ => true;
            try
            {
                using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    c.Dock = DockStyle.Fill;
                    form.Controls.Add(c);
                    form.Show();
                    Application.DoEvents();
                    ((Action)c.Tag)();

                    var envs = Field<List<DataverseEnvironment>>(c, "_envs");
                    var dev = envs[0];
                    var entities = Field<Dictionary<string, AuditEntityRow>>(c, "_entities");

                    // unmanaged solution selected → changes in the main environment (DEV) are added to it
                    var scope = new SolutionScope { Solution = new SolutionInfo { Id = Guid.NewGuid(), UniqueName = "contoso_core", FriendlyName = "Contoso Core" } };
                    foreach (var table in entities.Keys) scope.Entities[table] = true;
                    SetField(c, "_scope", scope);
                    entities["salesorder"].Flag(dev).MetadataId = Guid.NewGuid();
                    var staged = ((System.Collections.IList)Call(c, "CollectChanges")).Count;

                    Call(c, "SaveChanges");
                    results.Add(Check(Field<bool>(c, "_saving"), name, $"save of {staged} change(s) runs in the background"));
                    results.Add(Check(entities["salesorder"].Flag(dev).IsSaving, name, "cells being saved are marked as “saving”"));

                    var grid = Field<DataGridView>(c, "_gridFields");
                    var row = grid.Rows.Cast<DataGridViewRow>().First(r => ((AuditRowBase)r.Tag).LogicalName == "industrycode");
                    var cell = row.Cells[grid.Columns["env_0"].Index];
                    grid.CurrentCell = cell;
                    var began = grid.BeginEdit(false);
                    grid.CancelEdit();
                    results.Add(Check(began && Field<bool>(c, "_saving"), name, "a checkbox can be edited while saving"));
                    cell.Value = true;
                    var industry = entities["account"].Attributes["industrycode"].Flag(dev);
                    results.Add(Check(industry.Current && industry.IsDirty, name, "the edit made during the save is staged"));

                    var finished = WaitUntil(() => !Field<bool>(c, "_saving"), 30000);
                    results.Add(Check(finished, name, "save finishes"));
                    var account = entities["account"];
                    var prod = envs[2];
                    results.Add(Check(entities["salesorder"].Flag(dev).Original && !entities["salesorder"].Flag(dev).IsDirty, name, "saved table flag is now the saved value"));
                    results.Add(Check(account.Attributes["emailaddress1"].Flag(prod).Original && account.Attributes["creditlimit"].Flag(prod).Error == null, name, "saved column flags updated, old error cleared"));
                    results.Add(Check(industry.IsDirty && industry.SavingValue == null, name, "change made during the save is still staged for the next save"));
                    results.Add(Check(fake.Calls.Contains("PublishXml"), name, "affected tables were published"));
                    var status = Field<ToolStripStatusLabel>(c, "_lblStatus").Text;
                    results.Add(Check(status.Contains("newer change"), name, $"status tells about the newer change: “{status}”"));
                    results.Add(Check(Field<ToolStripButton>(c, "_btnSave").Enabled, name, "Save is enabled again"));
                    results.Add(Check(fake.Calls.Contains("AddSolutionComponent"), name, "changed table was added to the selected unmanaged solution"));
                    var log = Field<ChangeLog>(c, "_changeLog");
                    results.Add(Check(log.Entries.Count == staged && log.Entries.All(e => e.Result == "Saved"), name, $"change log has {log.Entries.Count} entries (old → new)"));
                }
            }
            catch (Exception ex)
            {
                results.Add($"FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Dialogs.ConfirmOverride = null;
            }
            return results;
        }

        private static IEnumerable<string> SaveWhileWorkingTranslation()
        {
            const string name = "Translation Manager (save)";
            var results = new List<string>();
            var fake = new FakeOrganizationService(200);
            var c = (TranslationManagerControl)BuildTranslation(fake);
            Dialogs.ConfirmOverride = _ => true;
            try
            {
                using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    c.Dock = DockStyle.Fill;
                    form.Controls.Add(c);
                    form.Show();
                    Application.DoEvents();
                    ((Action)c.Tag)();

                    var details = Field<Dictionary<string, EntityTranslations>>(c, "_details")["account"];
                    var nameItem = details.FieldItems.First(i => i.Attribute == "name");
                    var numberItem = details.FieldItems.First(i => i.Attribute == "accountnumber");

                    var scope = new SolutionScope { Solution = new SolutionInfo { Id = Guid.NewGuid(), UniqueName = "contoso_core", FriendlyName = "Contoso Core" } };
                    scope.Entities["account"] = true;
                    SetField(c, "_scope", scope);
                    nameItem.EntityId = Guid.NewGuid();
                    nameItem.ComponentType = ComponentType.Attribute;
                    nameItem.ComponentId = Guid.NewGuid();

                    Call(c, "SaveChanges");
                    results.Add(Check(Field<bool>(c, "_saving"), name, "save runs in the background"));
                    results.Add(Check(nameItem.IsSaving(1033), name, "cell being saved is marked as “saving”"));

                    var grid = Field<Dictionary<ItemArea, DataGridView>>(c, "_grids")[ItemArea.Fields];
                    var row = grid.Rows.Cast<DataGridViewRow>().First(r => ((TranslationItem)r.Tag).Attribute == "accountnumber");
                    var cell = row.Cells["lang_1031"];
                    grid.CurrentCell = cell;
                    var began = grid.BeginEdit(false);
                    grid.CancelEdit();
                    results.Add(Check(began && Field<bool>(c, "_saving"), name, "a text cell can be edited while saving"));
                    cell.Value = "Kontonummer";
                    results.Add(Check(numberItem.Get(1031) == "Kontonummer" && numberItem.IsDirty(1031), name, "the edit made during the save is staged"));

                    var finished = WaitUntil(() => !Field<bool>(c, "_saving"), 30000);
                    results.Add(Check(finished, name, "save finishes"));
                    results.Add(Check(nameItem.GetOriginal(1033) == "Company Name" && !nameItem.Dirty && nameItem.Snapshot == null, name, "saved label is now the saved value"));
                    results.Add(Check(numberItem.IsDirty(1031) && numberItem.GetOriginal(1031) == "Firmennummer", name, "change made during the save is still staged for the next save"));
                    results.Add(Check(fake.Calls.Contains("UpdateAttribute") && fake.Calls.Contains("PublishXml"), name, "column updated and published"));
                    var status = Field<ToolStripStatusLabel>(c, "_lblStatus").Text;
                    results.Add(Check(status.Contains("newer change"), name, $"status tells about the newer change: “{status}”"));
                    results.Add(Check(Field<ToolStripButton>(c, "_btnSave").Enabled, name, "Save is enabled again"));
                    results.Add(Check(fake.Calls.Count(x => x == "AddSolutionComponent") == 2, name, "table + column were added to the selected unmanaged solution"));
                    var log = Field<ChangeLog>(c, "_changeLog").Entries;
                    results.Add(Check(log.Count == 1 && log[0].OldValue == "Account Name" && log[0].NewValue == "Company Name", name, "change log: “Account Name” → “Company Name”"));
                }
            }
            catch (Exception ex)
            {
                results.Add($"FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Dialogs.ConfirmOverride = null;
            }
            return results;
        }

        #endregion

        /// <summary>Export → edit (Excel/AI) → import, environment compare, solution filter, dialogs.</summary>
        private static IEnumerable<string> TransferAndScope(string outDir)
        {
            const string name = "Translation Manager (transfer)";
            var results = new List<string>();
            var c = (TranslationManagerControl)BuildTranslation();
            try
            {
                using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    c.Dock = DockStyle.Fill;
                    form.Controls.Add(c);
                    form.Show();
                    Application.DoEvents();
                    ((Action)c.Tag)();

                    var details = Field<Dictionary<string, EntityTranslations>>(c, "_details")["account"];
                    var languages = new List<int> { 1033, 1031 };
                    var items = details.Translatable.ToList();
                    var byKey = items.GroupBy(TranslationTransfer.KeyOf).ToDictionary(g => g.Key, g => g.First());
                    var number = details.FieldItems.First(i => i.Attribute == "accountnumber");
                    var segment = details.FieldItems.First(i => i.Attribute == "contoso_segment");

                    // CSV round trip as Excel would save it
                    var csv = Path.Combine(outDir, "export-test.csv");
                    TranslationTransfer.ExportCsv(csv, items, languages);
                    var table = Csv.Read(csv);
                    var germanColumn = table[0].FindIndex(h => h.Contains("(1031)"));
                    var numberRow = table.First(r => r[0] == TranslationTransfer.KeyOf(number));
                    numberRow[germanColumn] = "Kontonummer; neu";
                    Csv.Write(csv, table[0], table.Skip(1));
                    var csvChanges = TranslationTransfer.Diff(TranslationTransfer.Read(csv), byKey, languages, out var unknownCsv, out _);
                    results.Add(Check(csvChanges.Count == 1 && csvChanges[0].Item == number && csvChanges[0].NewValue == "Kontonummer; neu" && unknownCsv == 0,
                        name, $"CSV export → edit → import finds exactly the edited text ({csvChanges.Count} change)"));

                    // JSON round trip as an AI tool would return it
                    var json = Path.Combine(outDir, "export-test.json");
                    TranslationTransfer.ExportJson(json, items, languages, "TEST");
                    var root = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(json));
                    var entry = root["items"].First(i => (string)i["key"] == TranslationTransfer.KeyOf(segment));
                    entry["labels"]["1031"] = "Segment (DE)";
                    File.WriteAllText(json, root.ToString());
                    var jsonChanges = TranslationTransfer.Diff(TranslationTransfer.Read(json), byKey, languages, out _, out var locked);
                    results.Add(Check(jsonChanges.Count == 1 && jsonChanges[0].Item == segment && jsonChanges[0].OldValue == "" && jsonChanges[0].NewValue == "Segment (DE)",
                        name, "JSON export → AI fills a missing translation → import finds it"));

                    // compare with another environment
                    var target = new EntityTranslations { LogicalName = "account", Label = "Account" };
                    var other = new TranslationItem { Kind = ItemKind.AttributeDisplayName, Entity = "account", Attribute = "accountnumber" };
                    other.Load(L("Account Number", "Kontonummer alt"));
                    target.FieldItems.Add(other);
                    var diff = TranslationTransfer.Compare(details, target, languages);
                    results.Add(Check(diff.Count == 1 && diff[0].Item == other && diff[0].Lcid == 1031 && diff[0].NewValue == "Firmennummer",
                        name, "compare DEV → TEST finds the different German text"));

                    // solution filter: only account.name is in the solution
                    var scope = new SolutionScope { Solution = new SolutionInfo { Id = Guid.NewGuid(), UniqueName = "contoso_core", FriendlyName = "Contoso Core" } };
                    scope.Entities["account"] = false;
                    scope.Attributes.Add("account.name");
                    SetField(c, "_scope", scope);
                    Call(c, "FillDetailGrids");
                    var columns = Field<Dictionary<ItemArea, DataGridView>>(c, "_grids")[ItemArea.Fields].Rows.Cast<DataGridViewRow>()
                        .Select(r => (TranslationItem)r.Tag).Where(i => i.Kind == ItemKind.AttributeDisplayName).Select(i => i.Attribute).ToList();
                    results.Add(Check(columns.SequenceEqual(new[] { "name" }), name, $"solution filter shows only the columns in the solution ({string.Join(", ", columns)})"));
                    SetField(c, "_scope", null);

                    // dialogs render
                    using (var dialog = new GridDialog("Preview", "Info", new[] { "Table", "*Old", "*New" }, true))
                    {
                        dialog.AddRow(1, true, "account", "a", "b");
                        dialog.AddButton("Apply", true, null, true);
                        dialog.AddSelectionButtons();
                        dialog.Show();
                        Application.DoEvents();
                        results.Add(Check(dialog.CheckedTags.Count() == 1, name, "preview dialog shows rows with check boxes"));
                        dialog.Close();
                    }
                    using (var dialog = new OrgSettingsDialog("DEV", true, false, 365))
                    {
                        dialog.Show();
                        Application.DoEvents();
                        results.Add(Check(dialog.RetentionDays == 365 && dialog.AuditEnabled && !dialog.UserAccess, name, "organization settings dialog shows the current values"));
                        dialog.Close();
                    }
                }
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                results.Add($"FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
            }
            return results;
        }

        private static IEnumerable<string> ColumnDetails()
        {
            const string name = "Translation Manager (column details)";
            var results = new List<string>();
            var c = (TranslationManagerControl)BuildTranslation();
            try
            {
                using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    c.Dock = DockStyle.Fill;
                    form.Controls.Add(c);
                    form.Show();
                    Application.DoEvents();
                    ((Action)c.Tag)();

                    var grids = Field<Dictionary<ItemArea, DataGridView>>(c, "_grids");
                    var columns = grids[ItemArea.Fields];
                    var details = Field<Dictionary<string, EntityTranslations>>(c, "_details")["account"];
                    var settings = Field<ToolSettings>(c, "_settings");
                    IEnumerable<TranslationItem> Shown() => columns.Rows.Cast<DataGridViewRow>().Select(r => (TranslationItem)r.Tag);

                    var children = Shown().Where(i => i.Attribute == "name" && i.Kind != ItemKind.AttributeDisplayName).ToList();
                    results.Add(Check(children.Count(i => i.Kind == ItemKind.FormCell) == 2 && children.Count(i => i.Kind == ItemKind.ViewUsage) == 2,
                        name, $"expanded column shows its form labels and views ({children.Count} rows)"));

                    var nameRow = columns.Rows.Cast<DataGridViewRow>().First(r => ((TranslationItem)r.Tag).Kind == ItemKind.AttributeDisplayName && ((TranslationItem)r.Tag).Attribute == "name");
                    results.Add(Check(((string)nameRow.Cells["exp"].Value ?? "").StartsWith("▾"), name, $"expander shows “{nameRow.Cells["exp"].Value}”"));

                    // translate a form label directly under the column
                    var formRow = columns.Rows.Cast<DataGridViewRow>().First(r => ((TranslationItem)r.Tag).Kind == ItemKind.FormCell && ((TranslationItem)r.Tag).FormType == "Quick create");
                    var formItem = (TranslationItem)formRow.Tag;
                    columns.CurrentCell = formRow.Cells["lang_1031"];
                    var began = columns.BeginEdit(false);
                    columns.CancelEdit();
                    formRow.Cells["lang_1031"].Value = "Firmenname";
                    results.Add(Check(began && formItem.Get(1031) == "Firmenname" && formItem.IsDirty(1031), name, "form label can be translated under the column"));
                    var formsTabRow = grids[ItemArea.Forms].Rows.Cast<DataGridViewRow>().First(r => r.Tag == formItem);
                    results.Add(Check((string)formsTabRow.Cells["lang_1031"].Value == "Firmenname", name, "Forms tab shows the same new value"));

                    // views are info only
                    var viewRow = columns.Rows.Cast<DataGridViewRow>().First(r => ((TranslationItem)r.Tag).Kind == ItemKind.ViewUsage);
                    columns.CurrentCell = viewRow.Cells["lang_1033"];
                    var viewEditable = columns.BeginEdit(false);
                    columns.CancelEdit();
                    results.Add(Check(!viewEditable && (string)viewRow.Cells["lang_1033"].Value == "Company Name", name, "view rows are read-only and show the current display name"));

                    // hide a kind (without touching the user's saved settings)
                    settings.HiddenOccurrences = new[] { "Views" };
                    Call(c, "FillGrid", ItemArea.Fields);
                    results.Add(Check(!Shown().Any(i => i.Kind == ItemKind.ViewUsage) && Shown().Any(i => i.Kind == ItemKind.FormCell), name, "hiding “Views” removes only the view rows"));
                    settings.HiddenOccurrences = new string[0];

                    // expand the lookup → relationship label
                    var lookupRow = columns.Rows.Cast<DataGridViewRow>().First(r => ((TranslationItem)r.Tag).Attribute == "primarycontactid");
                    Call(c, "ToggleExpand", lookupRow, true);
                    results.Add(Check(Shown().Any(i => i.Kind == ItemKind.RelationshipLabel), name, "lookup column shows its “Related” menu label"));

                    // collapse all
                    Call(c, "SetAllExpanded", false);
                    results.Add(Check(Shown().All(i => i.Kind == ItemKind.AttributeDisplayName), name, "collapse all"));
                    Call(c, "SetAllExpanded", true);
                    results.Add(Check(Shown().Any(i => i.Kind == ItemKind.FormCell) && Shown().Any(i => i.Kind == ItemKind.OptionLabel), name, "expand all"));
                }
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                results.Add($"FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
            }
            return results;
        }

        #region Smoke test (Tool Library checklist items that need no Dataverse)

        private static IEnumerable<string> Smoke(string name, Func<PluginControlBase> factory)
        {
            var results = new List<string>();
            PluginControlBase control = null;
            var requests = 0;

            void Step(string what, Action action, bool expectConnectionRequest = false)
            {
                var before = requests;
                var errorsBefore = UiErrors.Count;
                try
                {
                    action();
                    Application.DoEvents();
                    if (UiErrors.Count > errorsBefore)
                        results.Add($"FAIL  {name}: {what} – {string.Join("; ", UiErrors.Skip(errorsBefore))}");
                    else if (expectConnectionRequest && requests == before)
                        results.Add($"FAIL  {name}: {what} – no connection dialog was requested");
                    else
                        results.Add($"PASS  {name}: {what}{(expectConnectionRequest ? " → asks for a connection" : "")}");
                }
                catch (Exception ex)
                {
                    var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                    results.Add($"FAIL  {name}: {what} – {inner.GetType().Name}: {inner.Message}");
                }
            }

            using (var form = new Form { Width = 1300, Height = 800, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
            {
                Step("opens without an organization connected", () =>
                {
                    control = factory();
                    control.OnRequestConnection += (s, e) => requests++;
                    control.Dock = DockStyle.Fill;
                    form.Controls.Add(control);
                    form.Show();
                });
                if (control == null) return results;

                var toolbarItems = new[] { "_toolbar", "_viewbar" }.Select(n => Field<ToolStrip>(control, n)).SelectMany(t => t.Items.Cast<ToolStripItem>()).ToList();
                foreach (var item in toolbarItems)
                {
                    switch (item)
                    {
                        case ToolStripDropDownButton dd:
                            Step($"menu “{dd.Text}” opens", () => { dd.ShowDropDown(); Application.DoEvents(); dd.HideDropDown(); });
                            break;
                        case ToolStripButton button when button.CheckOnClick:
                            Step($"toggle “{button.Text}”", () => { button.PerformClick(); button.PerformClick(); });
                            break;
                        case ToolStripButton button:
                            var needsConnection = button.Text.StartsWith("Load");
                            Step($"button “{button.Text}”{(button.Enabled ? "" : " (disabled)")}", () => button.PerformClick(), needsConnection);
                            break;
                        case ToolStripTextBox box:
                            Step("type in the table filter", () => box.Text = "account, contact");
                            break;
                    }
                }

                if (control is AuditManagerControl)
                {
                    var add = Field<FlowLayoutPanel>(control, "_envBar").Controls.OfType<Button>().First();
                    Step("button “+ Add environment”", () => add.PerformClick(), true);
                    foreach (var grid in new[] { "_gridEntities", "_gridFields" })
                        Step($"search box above {grid}", () => Field<TextBox>(control, grid == "_gridEntities" ? "_txtEntitySearch" : "_txtFieldSearch").Text = "acc");
                }
                else
                {
                    var pivot = Field<PivotBar>(control, "_pivot");
                    Step("switch tabs (Table/Columns/Choices/Forms)", () => { for (var i = 3; i >= 0; i--) pivot.Select(i); });
                    Step("search box", () => Field<TextBox>(control, "_txtDetailSearch").Text = "name");
                }

                Step("F5 (load)", () => Call(control, "ProcessCmdKey", new Message(), Keys.F5), true);
                Step("Ctrl+S with nothing to save", () => Call(control, "ProcessCmdKey", new Message(), Keys.Control | Keys.S));
                Step("resize XrmToolBox small", () => form.Size = new Size(640, 420));
                Step("resize XrmToolBox large", () => form.Size = new Size(1700, 1000));
                Step("switch to dark theme", () => UiTheme.SetMode(ThemeMode.Dark));
                Step("switch to light theme", () => UiTheme.SetMode(ThemeMode.Light));
                Step("XrmToolBox re-invokes “LoadEntities” after connecting (method must be public)",
                    () => control.UpdateConnection(null, new ConnectionDetail(true) { ConnectionName = "Smoke" }, "LoadEntities", null));
                if (control is AuditManagerControl)
                    Step("XrmToolBox re-invokes “AddEnvironment” after connecting (method must be public)",
                        () => control.UpdateConnection(null, new ConnectionDetail(true) { ConnectionName = "Smoke" }, "AddEnvironment", null), true);

                // Silent = XrmToolBox closes without its own "Are you sure…" prompt
                var close = new PluginCloseInfo { Silent = true };
                Step("close tool without changes", () => control.ClosingPlugin(close));
                if (close.Cancel) results.Add($"FAIL  {name}: closing was cancelled without unsaved changes");
            }
            return results;
        }

        #endregion
    }
}
