using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Itsum.AuditManager;
using Itsum.Shared;
using Itsum.TranslationManager;
using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using XrmToolBox.Extensibility;
using SolutionInfo = Itsum.Shared.SolutionInfo;

namespace Itsum.UiPreview
{
    /// <summary>Screenshots with sample data (light + dark) and a no-connection smoke test – no Dataverse needed.</summary>
    internal static class Program
    {
        private static readonly List<string> UiErrors = new List<string>();
        private static string _trace;

        /// <summary>Last steps before a hard crash (e.g. stack overflow) – out\trace.txt.</summary>
        private static void Trace(string text) { if (_trace != null) File.AppendAllText(_trace, text + Environment.NewLine); }

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) =>
            {
                UiErrors.Add(e.Exception.GetType().Name + ": " + e.Exception.Message);
                Trace("UI thread exception: " + e.Exception);
            };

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
            _trace = Path.Combine(outDir, "trace.txt");
            File.WriteAllText(_trace, string.Empty);
            // settings stay in memory – the harness must not change the real XrmToolBox settings
            ToolSettings.TestStore = new Dictionary<Type, ToolSettings>();
            try
            {
                if (mode != "smoke" && mode != "large")
                {
                    foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
                    {
                        var suffix = theme == ThemeMode.Dark ? "dark" : "light";
                        Render(() => BuildAudit(), theme, Path.Combine(outDir, $"audit-manager-{suffix}.png"));
                        Render(() => BuildTranslation(), theme, Path.Combine(outDir, $"translation-manager-{suffix}.png"));
                        Render(BuildBusy, theme, Path.Combine(outDir, $"busy-{suffix}.png"));
                    }
                }
                if (mode == "perf")
                {
                    report.AddRange(Performance());
                }
                else if (mode == "large")
                {
                    report.AddRange(LargeEnvironment(outDir)); // only the original-size tests (quick check)
                }
                else if (mode != "render")
                {
                    report.AddRange(Smoke("Audit Manager", () => new AuditManagerControl()));
                    report.AddRange(Smoke("Translation Manager", () => new TranslationManagerControl()));
                    Trace("SaveWhileWorkingAudit()");
                    report.AddRange(SaveWhileWorkingAudit());
                    Trace("SaveWhileWorkingTranslation()");
                    report.AddRange(SaveWhileWorkingTranslation());
                    Trace("ColumnDetails()");
                    report.AddRange(ColumnDetails());
                    Trace("TransferAndScope(outDir)");
                    report.AddRange(TransferAndScope(outDir));
                    Trace("StartAndCache()");
                    report.AddRange(StartAndCache());
                    Trace("Responsiveness()");
                    report.AddRange(Responsiveness());
                    Trace("LargeEnvironment()");
                    report.AddRange(LargeEnvironment(outDir));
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

        /// <summary>Rows of a Translation Manager tab (the grids run in VirtualMode – rows have no Tag).</summary>
        private static List<DetailRow> Rows(object c, ItemArea area) => Field<Dictionary<ItemArea, List<DetailRow>>>(c, "_rows")[area];

        private static int RowIndex(object c, ItemArea area, Func<TranslationItem, bool> match)
        {
            var index = Rows(c, area).FindIndex(r => match(r.Item));
            if (index < 0) throw new InvalidOperationException($"No row in {area} matches.");
            return index;
        }

        private static DataGridViewRow GridRow(object c, ItemArea area, Func<TranslationItem, bool> match) =>
            Field<Dictionary<ItemArea, DataGridView>>(c, "_grids")[area].Rows[RowIndex(c, area, match)];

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

        private static IEnumerable<Control> Descendants(Control root) =>
            root.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));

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
                    // DrawToBitmap paints siblings in the wrong z-order – draw the covers (loading overlay) on top again
                    foreach (var cover in Descendants(control).OfType<AreaCover>().Where(x => x.Visible))
                    {
                        var at = control.PointToClient(cover.Parent.PointToScreen(cover.Location));
                        using (var part = new Bitmap(cover.Width, cover.Height))
                        using (var g = Graphics.FromImage(bmp))
                        {
                            cover.DrawToBitmap(part, new Rectangle(Point.Empty, cover.Size));
                            g.DrawImage(part, at);
                        }
                    }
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
                var nameRow = GridRow(c, ItemArea.Fields, i => i.Attribute == "name");
                fields.CurrentCell = nameRow.Cells["lang_1033"];
                Call(c, "UpdatePendingCount");
                Call(c, "UpdateExplain");
                Field<LogPanel>(c, "_log").Info("account: 9 columns, 2 choice values, 1 forms with 2 labels (1.2 s).");
            });
            return c;
        }

        /// <summary>Loading overlay over the details + coloured strip of a running save.</summary>
        private static Control BuildBusy()
        {
            var c = (TranslationManagerControl)BuildTranslation();
            var fill = (Action)c.Tag;
            c.Tag = new Action(() =>
            {
                fill();
                var delay = BusyOverlay.DelayMs;
                BusyOverlay.DelayMs = 0;
                BusyOverlay.Cover(Field<SplitContainer>(c, "_innerSplit").Panel2, "Loading the labels of contact …",
                    "Columns, choices, forms and views in all languages. You can pick another table on the left meanwhile.");
                BusyOverlay.DelayMs = delay;
                Field<ActivityBar>(c, "_activity").Begin("Saving in TEST: 3 of 8 – UpdateAttribute account.name   (you can keep working)", true, out var report);
                report("Saving in TEST: 3 of 8 – UpdateAttribute account.name   (you can keep working)", 3, 8);
            });
            return c;
        }

        #endregion

        #region Start (nothing loaded) + table cache (fake Dataverse)

        private static void SetPluginProperty(object control, string property, object value) =>
            typeof(PluginControlBase).GetProperty(property).GetSetMethod(true).Invoke(control, new[] { value });

        private static IEnumerable<string> StartAndCache()
        {
            var results = new List<string>();
            var delay = BusyOverlay.DelayMs;
            BusyOverlay.DelayMs = 0; // overlay at once, so the test can see it
            try
            {
                results.AddRange(StartAndCacheTranslation());
                results.AddRange(StartAndCacheAudit());
            }
            finally
            {
                BusyOverlay.DelayMs = delay;
            }

            var columns = new AuditManagerControl.TableColumns();
            columns.ByNumber[45] = "contoso_companyaddon";
            var masked = AuditManagerControl.MaskedColumns(",45,99,", columns);
            results.Add(Check(masked.SequenceEqual(new[] { "contoso_companyaddon", "#99" }), "Audit Manager (history)",
                $"“Attribute Audit Started/Stopped”: attribute mask ,45,99, → {string.Join(", ", masked)}"));
            return results;
        }

        private static IEnumerable<string> StartAndCacheTranslation()
        {
            const string name = "Translation Manager (start/cache)";
            var results = new List<string>();
            var fake = new FakeOrganizationService(40);
            var c = new TranslationManagerControl();
            try
            {
                using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    c.Dock = DockStyle.Fill;
                    form.Controls.Add(c);
                    form.Show();
                    Application.DoEvents();
                    var grid = Field<DataGridView>(c, "_gridEntities");
                    var filter = Field<ToolStripTextBox>(c, "_txtFilter");
                    bool Idle() => !Field<bool>(c, "_busy");

                    SetPluginProperty(c, "Service", fake);
                    Call(c, "OnConnected", new ConnectionDetail(true) { ConnectionName = "TEST", WebApplicationUrl = "https://contoso-test.crm4.dynamics.com/" });
                    WaitUntil(() => Field<List<SolutionInfo>>(c, "_solutions") != null, 10000);
                    var status = Field<ToolStripStatusLabel>(c, "_lblStatus").Text;
                    results.Add(Check(grid.Rows.Count == 0 && Field<List<EntityListItem>>(c, "_entityList").Count == 0 && fake.MetadataQueries.IsEmpty && status.Contains("Load"),
                        name, $"after connecting nothing is loaded, like the Audit Manager (status: “{status}”)"));

                    filter.Text = "account, contact";
                    c.LoadEntities(); // = Load tables / Enter / F5
                    var overlay = BusyOverlay.Of(Field<SplitContainer>(c, "_outerSplit").Panel1);
                    results.Add(Check(overlay != null && overlay.Visible, name, "while loading, the tables area is covered (“Loading 2 table(s) …”)"));
                    WaitUntil(Idle, 10000);
                    Application.DoEvents();
                    results.Add(Check(!overlay.Visible && grid.Rows.Count == 2, name, $"Load with “account, contact”: {grid.Rows.Count} listed, overlay gone"));

                    var core = new SolutionInfo { Id = Guid.NewGuid(), UniqueName = "core", FriendlyName = "Core" };
                    var coreScope = new SolutionScope { Solution = core };
                    coreScope.Entities["account"] = true;
                    coreScope.Entities["salesorder"] = true;
                    var sales = new SolutionInfo { Id = Guid.NewGuid(), UniqueName = "sales", FriendlyName = "Sales" };
                    var salesScope = new SolutionScope { Solution = sales };
                    salesScope.Entities["account"] = true;
                    var cache = Field<Dictionary<Guid, SolutionScope>>(c, "_scopeCache");
                    cache[core.Id] = coreScope;
                    cache[sales.Id] = salesScope;

                    List<string> Queries(Action action)
                    {
                        var before = fake.MetadataQueries.Count;
                        action();
                        WaitUntil(Idle, 10000);
                        Application.DoEvents();
                        return fake.MetadataQueries.Skip(before).ToList();
                    }

                    var q = Queries(() => Call(c, "SelectSolution", core));
                    results.Add(Check(q.SequenceEqual(new[] { "salesorder" }) && grid.Rows.Count == 2, name, $"solution: only the missing table is read ({string.Join(" | ", q)}), {grid.Rows.Count} shown"));
                    q = Queries(() => Call(c, "SelectSolution", sales));
                    results.Add(Check(q.Count == 0 && grid.Rows.Count == 1, name, "other solution with known tables: no request, instant"));
                    q = Queries(() => Call(c, "SelectSolution", (object)null));
                    results.Add(Check(q.SequenceEqual(new[] { "*" }) && grid.Rows.Count == FakeOrganizationService.Tables.Length, name, $"all tables: read once ({grid.Rows.Count})"));
                    q = Queries(() => Call(c, "SelectSolution", core));
                    results.Add(Check(q.Count == 0 && grid.Rows.Count == 2, name, "solution after “all”: no request"));
                    q = Queries(() => c.LoadEntities());
                    results.Add(Check(q.Count == 1, name, $"F5 / Load reads the tables again ({string.Join(" | ", q)})"));
                    // the fake cannot deliver labels → the table fails once and is not retried in a loop
                    var calls = fake.Calls.Count(x => x == "RetrieveEntity");
                    WaitUntil(() => false, 600);
                    var later = fake.Calls.Count(x => x == "RetrieveEntity");
                    results.Add(Check(later == calls, name, $"a table whose labels cannot be read is not retried endlessly ({calls} → {later} requests)"));
                }
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                results.Add($"FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
            }
            return results;
        }

        private static IEnumerable<string> StartAndCacheAudit()
        {
            const string name = "Audit Manager (start/cache)";
            var results = new List<string>();
            var fake = new FakeOrganizationService(40);
            var c = new AuditManagerControl();
            try
            {
                using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    c.Dock = DockStyle.Fill;
                    form.Controls.Add(c);
                    form.Show();
                    Application.DoEvents();
                    var entities = Field<Dictionary<string, AuditEntityRow>>(c, "_entities");
                    var grid = Field<DataGridView>(c, "_gridEntities");
                    bool Idle() => !Field<bool>(c, "_busy") && entities.Values.All(e => e.AttributesLoaded || !e.AttributesLoading);

                    SetPluginProperty(c, "Service", fake);
                    SetPluginProperty(c, "ConnectionDetail", new ConnectionDetail(true) { ConnectionName = "DEV", WebApplicationUrl = "https://contoso-dev.crm4.dynamics.com/" });
                    Call(c, "RebuildEnvironments");
                    WaitUntil(() => Field<List<SolutionInfo>>(c, "_solutions") != null, 10000);
                    var status = Field<ToolStripStatusLabel>(c, "_lblStatus").Text;
                    results.Add(Check(entities.Count == 0 && fake.MetadataQueries.IsEmpty && status.EndsWith("click Load."), name, $"after connecting nothing is loaded (status: “{status}”)"));

                    Field<ToolStripTextBox>(c, "_txtFilter").Text = "account";
                    c.LoadEntities(); // = Load / Enter / F5
                    var overlay = BusyOverlay.Of(Field<SplitContainer>(c, "_outerSplit").Panel1);
                    results.Add(Check(overlay != null && overlay.Visible, name, "while loading, the tables area is covered"));
                    WaitUntil(() => Idle() && entities.ContainsKey("account") && entities["account"].AttributesLoaded, 10000);
                    Application.DoEvents();
                    results.Add(Check(entities.Count == 1 && entities["account"].Attributes.Count == 2, name, "Load with “account”: table loaded with its columns"));

                    var core = new SolutionInfo { Id = Guid.NewGuid(), UniqueName = "core", FriendlyName = "Core" };
                    var scope = new SolutionScope { Solution = core };
                    scope.Entities["account"] = true;
                    scope.Entities["contact"] = true;
                    Field<Dictionary<Guid, SolutionScope>>(c, "_scopeCache")[core.Id] = scope;
                    entities["account"].Attributes["name"].Flags.Values.First().Current = false; // staged change survives the switch

                    var before = fake.MetadataQueries.Count;
                    Call(c, "SelectSolution", core);
                    WaitUntil(() => Idle() && entities.ContainsKey("contact") && entities["contact"].AttributesLoaded, 10000);
                    Application.DoEvents();
                    var q = fake.MetadataQueries.Skip(before).ToList();
                    results.Add(Check(q.Count > 0 && q.All(x => x == "contact") && grid.Rows.Count == 2, name, $"solution: only the missing table is read ({string.Join(" | ", q)}), {grid.Rows.Count} shown"));
                    results.Add(Check(entities["account"].Attributes["name"].Flags.Values.First().IsDirty, name, "a staged change stays when the solution is switched"));
                }
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                results.Add($"FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
            }
            return results;
        }

        #endregion

        #region Responsiveness (XrmToolBox must not hang)

        private static IEnumerable<string> Responsiveness()
        {
            const string name = "Responsiveness";
            var results = new List<string>();
            try
            {
                // log: capped, and re-colouring thousands of lines is one quick RTF assignment
                using (var log = new LogPanel())
                {
                    log.CreateControl();
                    for (var i = 0; i < 2600; i++) log.Info($"line {i} – {{braces}} \\ äöü €");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    UiTheme.SetMode(ThemeMode.Dark);
                    log.Recolor();
                    UiTheme.SetMode(ThemeMode.Light);
                    log.Recolor();
                    var recolor = sw.ElapsedMilliseconds;
                    sw.Restart();
                    log.Recolor(); // same colours → nothing to do
                    var same = sw.ElapsedMilliseconds;
                    var lines = log.Lines.Count(l => l.Length > 0);
                    results.Add(Check(log.EntryCount <= LogPanel.MaxEntries && lines == log.EntryCount && log.Text.Contains("line 2599 – {braces} \\ äöü €"), name,
                        $"log keeps at most {LogPanel.MaxEntries} lines ({log.EntryCount} kept, {lines} shown, special characters intact)"));
                    results.Add(Check(recolor < 1500 && same < 50, name, $"log re-colouring: 2 theme switches {recolor} ms, unchanged theme {same} ms"));
                    log.Info("after the theme switch");
                    var all = log.Lines.Where(l => l.Length > 0).ToList();
                    results.Add(Check(all.Count == log.EntryCount && all[all.Count - 1].EndsWith("  after the theme switch") && all[all.Count - 2].EndsWith("line 2599 – {braces} \\ äöü €"), name,
                        "a line logged after re-colouring starts on its own line"));
                }

                // Solution menu with ~600 solutions (real environments): a short menu (search dialog + recently used)
                using (var strip = new ToolStrip())
                using (var host = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    var menu = new ToolStripDropDownButton("Solution");
                    strip.Items.Add(menu);
                    host.Controls.Add(strip);
                    host.Show();
                    var solutions = Enumerable.Range(0, 600).Select(i => new SolutionInfo
                    {
                        Id = Guid.NewGuid(), UniqueName = "sol" + i, FriendlyName = "Solution number " + i, Version = "1.0." + i, IsManaged = i >= 40
                    }).ToList();
                    var recent = new[] { solutions[7].Id, solutions[500].Id, Guid.NewGuid() /* deleted meanwhile */ };
                    var add = true;
                    SolutionInfo chosen = null;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    Menus.FillSolutionMenu(menu, solutions, null, recent, add, s => chosen = s, v => add = v);
                    menu.DropDown.CreateControl();
                    var build = sw.ElapsedMilliseconds;
                    sw.Restart();
                    Menus.FillSolutionMenu(menu, solutions, solutions[300], recent, add, s => chosen = s, v => add = v);
                    Menus.FillSolutionMenu(menu, solutions, null, recent, add, s => chosen = s, v => add = v);
                    Menus.FillSolutionMenu(menu, solutions, solutions[22], recent, add, s => chosen = s, v => add = v);
                    var switching = sw.ElapsedMilliseconds;
                    var entries = menu.DropDownItems.OfType<ToolStripMenuItem>().ToList();
                    var ticked = entries.Where(i => i.Checked).Select(i => i.Text.Trim()).ToList();
                    var recentShown = entries.Where(i => i.Tag is SolutionInfo).Select(i => ((SolutionInfo)i.Tag).UniqueName).ToList();
                    results.Add(Check(build < 500 && menu.DropDownItems.Count < 15, name, $"solution menu with 600 solutions: {menu.DropDownItems.Count} entries, built in {build} ms"));
                    results.Add(Check(recentShown.SequenceEqual(new[] { "sol22", "sol7", "sol500" }), name,
                        "menu lists the current + recently used solutions of this environment (" + string.Join(", ", recentShown) + ")"));
                    results.Add(Check(switching < 300 && add && ticked.Contains(solutions[22].ToString()) && ticked.Count == 2, name,
                        $"switching the solution 3× takes {switching} ms (“add to solution” stays {(add ? "on" : "OFF")})"));

                    // “Choose a solution…” opens the search dialog (replaced here) and selects the result
                    var pickerArgs = 0;
                    var previous = Menus.PickSolution;
                    Menus.PickSolution = (owner, list, current) => { pickerArgs = list.Count; return list[123]; };
                    try
                    {
                        entries.First(i => i.Text.StartsWith(Menus.ChooseSolutionText)).PerformClick();
                    }
                    finally
                    {
                        Menus.PickSolution = previous;
                    }
                    results.Add(Check(pickerArgs == 600 && chosen == solutions[123], name, "“Choose a solution…” opens the search over all 600 solutions and filters by the chosen one"));

                    // search dialog: unmanaged first, managed hidden until ticked, search by name or unique name
                    var unmanaged = SolutionPicker.Filter(solutions, "", false);
                    var withManaged = SolutionPicker.Filter(solutions, "", true);
                    var search = SolutionPicker.Filter(solutions, "SOL12", true);
                    sw.Restart();
                    using (var picker = new SolutionPicker(solutions, null))
                    {
                        picker.StartPosition = FormStartPosition.Manual;
                        picker.Location = new Point(-3000, -3000);
                        picker.Show();
                        Application.DoEvents();
                        var shownAll = picker.RowCount;
                        picker.SearchText = "number 1";
                        var shownSearch = picker.RowCount;
                        var open = sw.ElapsedMilliseconds;
                        picker.Close();
                        results.Add(Check(unmanaged.Count == 40 && withManaged.Count == 600 && !withManaged.Take(40).Any(s => s.IsManaged)
                                          && search.Count == 11 && shownAll == 40 && shownSearch == 11 && open < 1500, name,
                            $"solution search: {shownAll} unmanaged shown first (managed hidden), “number 1” → {shownSearch}, opened + searched in {open} ms"));
                    }
                }

                // “changed” check without allocations – same result as before
                var item = new TranslationItem { Kind = ItemKind.AttributeDisplayName };
                item.Load(new Dictionary<int, string> { [1033] = "Name", [1031] = "Name" });
                var clean = !item.Dirty;
                item.Set(1031, "Name DE");
                var changed = item.Dirty && item.DirtyLanguages.SequenceEqual(new[] { 1031 });
                item.Set(1031, "Name");
                item.Original[3082] = "Nombre"; // only in the saved values → counts as removed
                var removed = item.Dirty;
                results.Add(Check(clean && changed && removed, name, "changed texts are detected (unchanged / changed / removed language)"));

                // marquee animations stop when hidden; no layout loop in an idle tool (any width)
                foreach (var factory in new Func<UserControl>[] { () => new AuditManagerControl(), () => new TranslationManagerControl() })
                {
                    var control = factory();
                    var tool = control is AuditManagerControl ? "Audit Manager" : "Translation Manager";
                    using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                    {
                        control.Dock = DockStyle.Fill;
                        form.Controls.Add(control);
                        form.Show();
                        Application.DoEvents();
                        var area = Field<SplitContainer>(control, "_outerSplit").Panel1;
                        var delay = BusyOverlay.DelayMs;
                        BusyOverlay.DelayMs = 0;
                        BusyOverlay.Cover(area, "Test", "Test").Dispose();
                        BusyOverlay.DelayMs = delay;
                        var bar = Descendants(BusyOverlay.Of(area)).OfType<ProgressBar>().First();
                        results.Add(Check(bar.MarqueeAnimationSpeed == 0, $"{tool} ({name})", "loading animation stops when the overlay is hidden"));

                        var layouts = 0;
                        var strips = Descendants(control).OfType<ToolStrip>().ToList();
                        foreach (var strip in strips) strip.Layout += (s, e) => layouts++;
                        var busyWidths = new List<int>();
                        for (var width = 500; width <= 1900; width += 100)
                        {
                            form.Width = width;
                            WaitUntil(() => false, 60); // let the resize settle
                            layouts = 0;
                            WaitUntil(() => false, 250); // idle: nothing should lay out again and again
                            if (layouts > 2) busyWidths.Add(width);
                        }
                        results.Add(Check(busyWidths.Count == 0, $"{tool} ({name})",
                            busyWidths.Count == 0 ? "no endless re-layout of the toolbars at any width (500–1900 px)" : "toolbars keep re-laying out at width(s) " + string.Join(", ", busyWidths)));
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

        #endregion

        #region Large environment (original size: ~900 tables, 600 solutions)

        private const int LargeTables = 900, LargeSolutions = 600;

        private static void CollectGarbage()
        {
            for (var i = 0; i < 10; i++) Application.DoEvents();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private static IEnumerable<string> LargeEnvironment(string outDir)
        {
            var results = new List<string>();
            CollectGarbage(); // leftovers of the earlier tests must not show up as stalls here
            results.AddRange(LargeTranslation());
            CollectGarbage();
            results.AddRange(LargeAudit(outDir));
            results.AddRange(LanguageMenuAppliesOnClose());
            results.AddRange(SettingsAfterRename(outDir));
            return results;
        }

        private static IEnumerable<string> LargeTranslation()
        {
            const string name = "Translation Manager (large)";
            const string url = "https://contoso-large.crm4.dynamics.com/";
            var results = new List<string>();
            var fake = new FakeOrganizationService(20, LargeTables, LargeSolutions);
            var total = fake.AllTables.Length;
            var c = new TranslationManagerControl();
            var previous = Menus.PickSolution;
            try
            {
                using (var meter = new StallMeter())
                using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    c.Dock = DockStyle.Fill;
                    form.Controls.Add(c);
                    form.Show();
                    Application.DoEvents();
                    var grid = Field<DataGridView>(c, "_gridEntities");
                    var filter = Field<ToolStripTextBox>(c, "_txtFilter");
                    var menu = Field<ToolStripDropDownButton>(c, "_ddSolution");
                    bool Idle() => !Field<bool>(c, "_busy");

                    meter.Reset();
                    SetPluginProperty(c, "Service", fake);
                    Call(c, "OnConnected", new ConnectionDetail(true) { ConnectionName = "LARGE", WebApplicationUrl = url });
                    WaitUntil(() => Field<List<SolutionInfo>>(c, "_solutions") != null, 10000);
                    WaitUntil(() => false, 100);
                    var stall = meter.Stop();
                    results.Add(Check(Field<List<SolutionInfo>>(c, "_solutions").Count == LargeSolutions && menu.DropDownItems.Count < 15 && stall < 500, name,
                        $"connect with {LargeSolutions} solutions: solution menu has {menu.DropDownItems.Count} entries, UI blocked at most {stall} ms"));

                    filter.Text = "";
                    meter.Reset();
                    c.LoadEntities();
                    WaitUntil(() => Idle() && grid.Rows.Count == total, 20000);
                    WaitUntil(() => false, 400); // the first table's labels are requested after a short pause
                    stall = meter.Stop();
                    results.Add(Check(grid.Rows.Count == total && stall < 1000, name, $"all {total} tables listed, UI blocked at most {stall} ms"));

                    meter.Reset();
                    Call(c, "ChangeLanguages", new List<int> { 1033, 1031 });
                    var withGerman = grid.Rows.Count;
                    var onlyIncomplete = Field<ToolStripButton>(c, "_btnOnlyIncomplete");
                    onlyIncomplete.PerformClick();
                    Application.DoEvents();
                    var missing = grid.Rows.Count;
                    var allMarked = grid.Rows.Cast<DataGridViewRow>().All(r => Equals(r.Cells["state"].Value, "!"));
                    onlyIncomplete.PerformClick();
                    Application.DoEvents();
                    stall = meter.Stop();
                    var expected = FakeOrganizationService.Tables.Length + LargeTables / 2;
                    results.Add(Check(withGerman == total && missing == expected && allMarked && grid.Rows.Count == total && stall < 1000, name,
                        $"“Tables with ! only”: {missing} of {total} tables (German name missing), all marked “!”; off again → {grid.Rows.Count}; UI blocked at most {stall} ms"));

                    // Ctrl+F → table search, again → text search
                    var tableSearch = Field<TextBox>(c, "_txtEntitySearch");
                    var textSearch = Field<TextBox>(c, "_txtDetailSearch");
                    grid.Focus();
                    var key = new object[] { new Message(), Keys.Control | Keys.F };
                    var handled = (bool)c.GetType().GetMethod("ProcessCmdKey", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(c, key);
                    var first = tableSearch.Focused;
                    c.FocusSearch();
                    var second = textSearch.Focused;
                    results.Add(Check(handled && first && second, name, $"Ctrl+F jumps to the table search{(first ? "" : " (NOT)")}, again to the text search{(second ? "" : " (NOT)")}"));

                    // load a few tables → remembered for this environment
                    filter.Text = "account, contoso_table001";
                    c.LoadEntities();
                    WaitUntil(Idle, 10000);

                    // Solution → Choose a solution… (search dialog replaced) → filter + remembered as recently used
                    var solutions = Field<List<SolutionInfo>>(c, "_solutions");
                    var chosen = solutions.First(s => !s.IsManaged && s.UniqueName == "Solution007");
                    var scope = new SolutionScope { Solution = chosen };
                    scope.Entities["contoso_table005"] = true;
                    Field<Dictionary<Guid, SolutionScope>>(c, "_scopeCache")[chosen.Id] = scope;
                    Menus.PickSolution = (owner, list, current) => list.First(s => s.Id == chosen.Id);
                    meter.Reset();
                    menu.DropDownItems.OfType<ToolStripMenuItem>().First(i => i.Text.StartsWith(Menus.ChooseSolutionText)).PerformClick();
                    WaitUntil(() => Idle() && Field<SolutionScope>(c, "_scope") == scope, 10000);
                    stall = meter.Stop();
                    var recent = menu.DropDownItems.OfType<ToolStripMenuItem>().Where(i => i.Tag is SolutionInfo).Select(i => ((SolutionInfo)i.Tag).UniqueName).ToList();
                    results.Add(Check(grid.Rows.Count == 1 && menu.Text.Contains(chosen.FriendlyName) && recent.SequenceEqual(new[] { "Solution007" }) && stall < 500, name,
                        $"“Choose a solution…” filters by the chosen solution ({grid.Rows.Count} table) and lists it under “Recently used”; UI blocked at most {stall} ms"));
                }

                // next start in the same environment: the last choice is suggested, nothing is loaded
                var next = new TranslationManagerControl();
                using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    next.Dock = DockStyle.Fill;
                    form.Controls.Add(next);
                    form.Show();
                    Application.DoEvents();
                    var queries = fake.MetadataQueries.Count;
                    SetPluginProperty(next, "Service", fake);
                    Call(next, "OnConnected", new ConnectionDetail(true) { ConnectionName = "LARGE", WebApplicationUrl = url });
                    WaitUntil(() => Field<List<SolutionInfo>>(next, "_solutions") != null, 10000);
                    WaitUntil(() => false, 100);
                    var filterText = Field<ToolStripTextBox>(next, "_txtFilter").Text;
                    var status = Field<ToolStripStatusLabel>(next, "_lblStatus").Text;
                    var recent = Field<ToolStripDropDownButton>(next, "_ddSolution").DropDownItems.OfType<ToolStripMenuItem>()
                        .Where(i => i.Tag is SolutionInfo).Select(i => ((SolutionInfo)i.Tag).UniqueName).ToList();
                    results.Add(Check(filterText == "account, contoso_table001" && status.Contains("Solution 007") && recent.SequenceEqual(new[] { "Solution007" })
                                      && fake.MetadataQueries.Count == queries, name,
                        $"next start: “Tables:” = “{filterText}”, status points to the last solution, “Recently used” = {string.Join(", ", recent)}, nothing loaded"));
                }
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                results.Add($"FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
            }
            finally
            {
                Menus.PickSolution = previous;
            }
            return results;
        }

        private static IEnumerable<string> LargeAudit(string outDir)
        {
            const string name = "Audit Manager (large)";
            var results = new List<string>();
            var fake = new FakeOrganizationService(20, LargeTables, LargeSolutions);
            var second = new FakeOrganizationService(20, LargeTables, 0);
            var total = fake.AllTables.Length;
            var c = new AuditManagerControl();
            var open = DataverseConnections.Open;
            try
            {
                using (var meter = new StallMeter())
                using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    c.Dock = DockStyle.Fill;
                    form.Controls.Add(c);
                    form.Show();
                    Application.DoEvents();
                    var entities = Field<Dictionary<string, AuditEntityRow>>(c, "_entities");
                    var envs = Field<List<DataverseEnvironment>>(c, "_envs");
                    var grid = Field<DataGridView>(c, "_gridEntities");
                    bool Idle() => !Field<bool>(c, "_busy") && entities.Values.All(e => e.AttributesLoaded || !e.AttributesLoading);

                    meter.Reset();
                    SetPluginProperty(c, "Service", fake);
                    SetPluginProperty(c, "ConnectionDetail", new ConnectionDetail(true) { ConnectionName = "DEV", WebApplicationUrl = "https://contoso-large-dev.crm4.dynamics.com/" });
                    Call(c, "RebuildEnvironments");
                    WaitUntil(() => Field<List<SolutionInfo>>(c, "_solutions") != null, 10000);
                    WaitUntil(() => false, 100);
                    var stall = meter.Stop();
                    var menu = Field<ToolStripDropDownButton>(c, "_ddSolution");
                    results.Add(Check(menu.DropDownItems.Count < 15 && stall < 500, name,
                        $"connect with {LargeSolutions} solutions: solution menu has {menu.DropDownItems.Count} entries, UI blocked at most {stall} ms"));

                    // + Add environment: signing in takes 1.5 s – in the background
                    DataverseConnections.Open = detail =>
                    {
                        System.Threading.Thread.Sleep(1500);
                        return second;
                    };
                    meter.Reset();
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    c.AdditionalConnectionDetails.Add(new ConnectionDetail(true) { ConnectionName = "TEST", WebApplicationUrl = "https://contoso-large-test.crm4.dynamics.com/" });
                    var addMs = watch.ElapsedMilliseconds;
                    var during = envs.Count;
                    WaitUntil(() => envs.Count == 2, 10000);
                    var connectedMs = watch.ElapsedMilliseconds;
                    stall = meter.Stop();
                    results.Add(Check(during == 1 && envs.Count == 2 && stall < 500, name,
                        $"adding an environment whose sign-in takes 1.5 s: connected in the background after {connectedMs} ms ({envs.Count} environments; the add itself took {addMs} ms), UI blocked at most {stall} ms"));
                    if (envs.Count < 2) return results;

                    Field<ToolStripTextBox>(c, "_txtFilter").Text = "";
                    meter.Reset();
                    c.LoadEntities();
                    WaitUntil(() => Idle() && entities.Count == total && grid.Rows.Count > 0, 30000);
                    WaitUntil(() => Idle(), 10000);
                    stall = meter.Stop();
                    results.Add(Check(entities.Count == total && grid.Rows.Count == total && stall < 1000, name,
                        $"all {total} tables in 2 environments listed, UI blocked at most {stall} ms"));

                    // comparison report: all shown tables with all columns (account: staged “off” in TEST → differs)
                    entities["account"].Flags[envs[1]].Current = false;
                    var path = Path.Combine(outDir, "audit-comparison.csv");
                    meter.Reset();
                    var task = c.ExportComparisonAsync(path);
                    WaitUntil(() => task.IsCompleted, 60000);
                    stall = meter.Stop();
                    var rows = Csv.Read(path);
                    var header = rows[0];
                    var columns = LargeTables * 40 + FakeOrganizationService.Tables.Length * 2;
                    var account = rows.FirstOrDefault(r => r.Count > 8 && r[0] == "account" && r[2] == "");
                    results.Add(Check(task.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && rows.Count == 1 + 1 + total + columns
                                      && header.Any(h => h.StartsWith("DEV (")) && header.Any(h => h.StartsWith("TEST (")) && header.Contains("Differs")
                                      && account != null && account[6] == "On" && account[7] == "Off (not saved)" && account[8] == "yes" && stall < 800, name,
                        $"comparison CSV: {rows.Count - 1} rows (organization + {total} tables + {columns} columns), DEV/TEST side by side, account On/Off → differs; UI blocked at most {stall} ms"));

                    // Ctrl+F → table search, again → column search
                    grid.Focus();
                    c.FocusSearch();
                    var first = Field<TextBox>(c, "_txtEntitySearch").Focused;
                    c.FocusSearch();
                    var secondBox = Field<TextBox>(c, "_txtFieldSearch").Focused;
                    results.Add(Check(first && secondBox, name, "Ctrl+F jumps to the table search, again to the column search"));
                }
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                results.Add($"FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
            }
            finally
            {
                DataverseConnections.Open = open;
            }
            return results;
        }

        /// <summary>The settings saved under the old name (D365Tools.*) are taken over after the rename to Itsum.*.</summary>
        private static IEnumerable<string> SettingsAfterRename(string outDir)
        {
            const string name = "Rename";
            var folder = Path.Combine(outDir, "settings-rename");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "D365Tools.AuditManager_Default.xml"),
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<ToolSettings xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\n" +
                "  <Theme>Dark</Theme>\n  <Languages><int>1033</int><int>1031</int></Languages>\n" +
                "  <Choices><EnvironmentChoice><Environment>https://contoso.crm4.dynamics.com</Environment><Tables>account</Tables></EnvironmentChoice></Choices>\n</ToolSettings>");
            var audit = ToolSettings.LoadPrevious("Itsum.AuditManager", folder);
            var translation = ToolSettings.LoadPrevious("Itsum.TranslationManager", folder); // no old file
            return new[]
            {
                Check(audit != null && audit.Theme == ThemeMode.Dark && audit.Languages.SequenceEqual(new[] { 1033, 1031 })
                      && audit.ChoiceFor("https://contoso.crm4.dynamics.com/")?.Tables == "account" && translation == null, name,
                    "settings of “D365Tools.AuditManager” are taken over by “Itsum.AuditManager” (theme, languages, last tables)")
            };
        }

        /// <summary>Ticking languages only changes the menu; the selection is applied once, when the menu closes.</summary>
        private static IEnumerable<string> LanguageMenuAppliesOnClose()
        {
            const string name = "Languages menu";
            var results = new List<string>();
            try
            {
                using (var strip = new ToolStrip())
                using (var host = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                {
                    var menu = new ToolStripDropDownButton("Languages");
                    strip.Items.Add(menu);
                    host.Controls.Add(strip);
                    host.Show();
                    var env = new EnvLanguages { Base = 1033, Provisioned = new[] { 1033, 1031, 1036 } };
                    var applied = new List<List<int>>();
                    Menus.FillLanguageMenu(menu, env, new List<int> { 1033 }, s => applied.Add(s));
                    menu.ShowDropDown();
                    var opened = WaitUntil(() => menu.DropDown.Visible, 1000);
                    foreach (var item in menu.DropDownItems.OfType<ToolStripMenuItem>().Where(i => i.Tag is int lcid && lcid != 1033).ToList())
                        item.Checked = true; // = ticking (CheckOnClick)
                    var whileOpen = applied.Count;
                    menu.HideDropDown();
                    WaitUntil(() => applied.Count > 0, 1000);
                    var afterClose = applied.Count;
                    menu.ShowDropDown();
                    WaitUntil(() => menu.DropDown.Visible, 1000);
                    menu.HideDropDown(); // closed again without a change
                    WaitUntil(() => false, 100);
                    results.Add(Check(opened && whileOpen == 0 && afterClose == 1 && applied.Count == 1 && applied[0].Count == 3, name,
                        $"ticking 2 languages applies nothing while the menu is open ({whileOpen}{(opened ? "" : ", menu did NOT open")}), once when it closes ({afterClose}: {string.Join(", ", applied.FirstOrDefault() ?? new List<int>())}), not again without a change ({applied.Count})"));
                }
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                results.Add($"FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
            }
            return results;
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
                    var strip = Field<ActivityBar>(c, "_activity").CurrentText;
                    results.Add(Check(strip.StartsWith("Saving"), name, $"coloured strip shows the save: “{strip}”"));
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
                    var strip = Field<ActivityBar>(c, "_activity").CurrentText;
                    results.Add(Check(strip.StartsWith("Saving"), name, $"coloured strip shows the save: “{strip}”"));
                    results.Add(Check(nameItem.IsSaving(1033), name, "cell being saved is marked as “saving”"));

                    var grid = Field<Dictionary<ItemArea, DataGridView>>(c, "_grids")[ItemArea.Fields];
                    var row = GridRow(c, ItemArea.Fields, i => i.Attribute == "accountnumber");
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
                    results.Add(Check(log.Count == 1 && (log[0].EnvironmentUrl ?? "").StartsWith("https://"), name, $"change log has the environment URL ({log.FirstOrDefault()?.EnvironmentUrl})"));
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

                    // " Name" in Dynamics, "Name" in the file (Excel/AI drop spaces): not a real change
                    var spaced = new TranslationItem { Kind = ItemKind.AttributeDisplayName, Entity = "account", Attribute = "contoso_spaced" };
                    spaced.Load(L(" Spaced Name ", "Mit Leerzeichen"));
                    var spacedKey = TranslationTransfer.KeyOf(spaced);
                    var spacedRow = new ImportRow { Key = spacedKey };
                    spacedRow.Values[1033] = "Spaced Name";
                    spacedRow.Values[1031] = "Mit Leerzeichen (neu)";
                    var spacedChanges = TranslationTransfer.Diff(new[] { spacedRow }, new Dictionary<string, TranslationItem> { [spacedKey] = spaced }, languages, out _, out _);
                    var onlySpaces = spacedChanges.FirstOrDefault(x => x.Lcid == 1033);
                    var realChange = spacedChanges.FirstOrDefault(x => x.Lcid == 1031);
                    results.Add(Check(spacedChanges.Count == 2 && onlySpaces != null && onlySpaces.WhitespaceOnly && realChange != null && !realChange.WhitespaceOnly,
                        name, "import: “ Spaced Name ” vs. “Spaced Name” is only a spaces difference, a new text is a real change"));
                    results.Add(Check(jsonChanges.Concat(csvChanges).All(x => !x.WhitespaceOnly), name, "round trip without spaces has no spaces-only differences"));

                    // the same through the tool: collecting, writing, reading and comparing run in the background
                    var ticks = 0;
                    using (var uiTimer = new Timer { Interval = 10 })
                    {
                        uiTimer.Tick += (s, e) => ticks++; // counts only while the UI thread is free
                        uiTimer.Start();
                        var viaTool = Path.Combine(outDir, "export-tool.csv");
                        var export = c.ExportToFileAsync(new List<string> { "account" }, viaTool);
                        WaitUntil(() => export.IsCompleted, 10000);
                        var toolTable = Csv.Read(viaTool);
                        var toolGerman = toolTable[0].FindIndex(h => h.Contains("(1031)"));
                        toolTable.First(r => r[0] == TranslationTransfer.KeyOf(number))[toolGerman] = "Kontonummer (Tool)";
                        Csv.Write(viaTool, toolTable[0], toolTable.Skip(1));
                        var compare = c.CompareFileAsync(viaTool);
                        WaitUntil(() => compare.IsCompleted, 10000);
                        var found = compare.Result?.Changes;
                        results.Add(Check(export.Result == items.Count, name, $"export through the tool in the background: {export.Result} of {items.Count} text(s) written"));
                        results.Add(Check(found != null && found.Count == 1 && found[0].Item == number && found[0].NewValue == "Kontonummer (Tool)" && !Field<bool>(c, "_busy") && ticks > 0,
                            name, $"import through the tool: file read and compared in the background ({found?.Count} change, UI thread free: {ticks} ticks)"));
                    }

                    // a big preview (thousands of changes) opens quickly – rows are added in one go
                    var many = Enumerable.Range(0, 5000).Select(i => new LabelChange { Item = number, Lcid = 1031, OldValue = "alt " + i, NewValue = "neu " + i }).ToList();
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    using (var big = (GridDialog)typeof(TranslationManagerControl).GetMethod("BuildChangePreview", BindingFlags.NonPublic | BindingFlags.Static)
                               .Invoke(null, new object[] { "Import – big", "Info", many, "Current", "From file", new[] { "Stage selected" } }))
                    {
                        big.StartPosition = FormStartPosition.Manual;
                        big.Location = new Point(-3000, -3000);
                        big.Show();
                        Application.DoEvents();
                        var shown = watch.ElapsedMilliseconds;
                        results.Add(Check(big.Grid.RowCount == 5000 && big.CheckedTags.Count() == 5000 && shown < 3000, name, $"preview with 5000 changes opens in {shown} ms"));
                    }

                    // preview: spaces shown as ␣, spaces-only rows last, unticked and coloured
                    var preview = (GridDialog)typeof(TranslationManagerControl).GetMethod("BuildChangePreview", BindingFlags.NonPublic | BindingFlags.Static)
                        .Invoke(null, new object[] { "Import – translations-account.csv",
                            "1 text(s) in the file differ from the current labels (ticked). Untick what you do not want. \n1 row(s) in orange at the end: only a space differs ([space] = a space). " +
                            "In Dynamics the text has a space at the start or end, the file not – the words are the same. Not ticked = nothing changes; tick them only to remove these spaces in Dynamics. " +
                            "\nStaged texts turn yellow – you can review them table → column → form, then save (or stage and save at once).",
                            spacedChanges, "Current", "From file", new[] { "Stage selected", "Stage selected and save" } });
                    using (preview)
                    {
                        preview.StartPosition = FormStartPosition.Manual;
                        preview.Location = new Point(-3000, -3000);
                        preview.Show();
                        Application.DoEvents();
                        var last = preview.Grid.Rows[preview.Grid.RowCount - 1];
                        results.Add(Check(Equals(last.Cells[0].Value, false) && (string)last.Cells[5].Value == "[space]Spaced Name[space]",
                            name, $"preview writes the spaces out (“{last.Cells[5].Value}”) and leaves the row unticked"));
                        var small = preview.ShowIcon && preview.Icon != null ? new Icon(preview.Icon, 16, 16) : null;
                        results.Add(Check(small != null && small.Width == 16, name, "dialog shows the tool's logo in the title bar (sharp 16 px image in the icon)"));
                        small?.Dispose();
                        using (var bitmap = new Bitmap(preview.Width, preview.Height))
                        {
                            preview.DrawToBitmap(bitmap, new Rectangle(0, 0, preview.Width, preview.Height));
                            bitmap.Save(Path.Combine(outDir, "import-preview.png"));
                        }
                        preview.Close();
                    }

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
                    var columns = Rows(c, ItemArea.Fields).Select(r => r.Item).Where(i => i.Kind == ItemKind.AttributeDisplayName).Select(i => i.Attribute).ToList();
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

                    // typed text is taken over when clicking somewhere else (toolbar button) – not only another cell
                    var grids = Field<Dictionary<ItemArea, DataGridView>>(c, "_grids");
                    var pivot = Field<PivotBar>(c, "_pivot");
                    Call(c, "FillDetailGrids"); // solution filter above was reset – show all columns again
                    pivot.Select((int)ItemArea.Fields);
                    Application.DoEvents();
                    var fields = grids[ItemArea.Fields];
                    var numberRow2 = GridRow(c, ItemArea.Fields, i => i == number);
                    fields.Focus();
                    fields.CurrentCell = numberRow2.Cells["lang_1033"];
                    fields.BeginEdit(true);
                    fields.EditingControl.Text = "Account No.";
                    var button = Field<ToolStrip>(c, "_toolbar").Items.OfType<ToolStripButton>().First();
                    // what a real click does (OnMouseDown alone does not raise the MouseDown event)
                    typeof(ToolStripItem).GetMethod("HandleMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(button, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 1, 1, 0) });
                    results.Add(Check(!fields.IsCurrentCellInEditMode && number.Get(1033) == "Account No." && number.IsDirty(1033),
                        name, $"typed text counts as changed after a click on a toolbar button (“{button.Text}”: edit mode {fields.IsCurrentCellInEditMode}, text “{number.Get(1033)}”)"));

                    // … and when the focus leaves the grid (e.g. into the search box)
                    fields.Focus();
                    fields.CurrentCell = numberRow2.Cells["lang_1031"];
                    fields.BeginEdit(true);
                    fields.EditingControl.Text = "Kontonr.";
                    Field<TextBox>(c, "_txtDetailSearch").Focus();
                    Application.DoEvents();
                    results.Add(Check(!fields.IsCurrentCellInEditMode && number.Get(1031) == "Kontonr." && number.IsDirty(1031),
                        name, "typed text counts as changed when the focus leaves the grid"));
                }
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                results.Add($"FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
            }
            return results;
        }

        /// <summary>A big table as in real orgs (account: ~600 columns, 40 forms, 200 views) – UI thread timings.</summary>
        private static IEnumerable<string> Performance()
        {
            const string name = "Translation Manager (performance)";
            var results = new List<string>();
            var c = (TranslationManagerControl)BuildTranslation();
            using (var form = new Form { Width = 1500, Height = 880, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
            {
                c.Dock = DockStyle.Fill;
                form.Controls.Add(c);
                form.Show();
                Application.DoEvents();
                ((Action)c.Tag)();

                var d = new EntityTranslations { LogicalName = "account", Label = "Account" };
                var random = new Random(1);
                var columns = Enumerable.Range(0, 600).Select(i => "col" + i).ToList();
                foreach (var col in columns)
                {
                    var item = new TranslationItem { Kind = ItemKind.AttributeDisplayName, Entity = "account", Attribute = col, AttributeLabel = col, Info1 = col, Info2 = "Text", Info3 = "Display name" };
                    item.Load(L("Column " + col, random.Next(4) == 0 ? "" : "Spalte " + col));
                    d.FieldItems.Add(item);
                    var description = new TranslationItem { Kind = ItemKind.AttributeDescription, Entity = "account", Attribute = col, Info1 = col, Info2 = "Text", Info3 = "Description" };
                    description.Load(L("Description of " + col, ""));
                    d.FieldItems.Add(description);
                }
                for (var o = 0; o < 1500; o++)
                {
                    var attribute = columns[o % 150];
                    var option = new TranslationItem { Kind = ItemKind.OptionLabel, Entity = "account", Attribute = attribute, OptionValue = o, Info1 = attribute, Info2 = o.ToString() };
                    option.UsedByAttributes.Add(attribute);
                    option.Load(L("Option " + o, "Option " + o));
                    d.OptionItems.Add(option);
                }
                for (var f = 0; f < 40; f++)
                {
                    var formId = Guid.NewGuid();
                    for (var e = 0; e < 250; e++)
                    {
                        var attribute = columns[random.Next(columns.Count)];
                        var cell = new TranslationItem { Kind = ItemKind.FormCell, Entity = "account", Attribute = attribute, FormId = formId, FormName = "Form " + f, FormType = "Main", ElementKind = "Field", ElementName = attribute, ElementId = Guid.NewGuid().ToString(), Info1 = "Form " + f, Info2 = "Field", Info3 = attribute };
                        cell.Load(L("Label " + attribute, "Beschriftung " + attribute));
                        d.FormItems.Add(cell);
                    }
                }
                var columnItems = d.FieldItems.Where(i => i.Kind == ItemKind.AttributeDisplayName).ToDictionary(i => i.Attribute);
                for (var v = 0; v < 200; v++)
                    for (var k = 0; k < 12; k++)
                    {
                        var attribute = columns[random.Next(columns.Count)];
                        d.ViewItems.Add(new TranslationItem { Kind = ItemKind.ViewUsage, Entity = "account", Attribute = attribute, ViewName = "View " + v, ViewType = "Public view", LinkedItem = columnItems[attribute], CanEdit = false, Info1 = "View " + v });
                    }
                Field<Dictionary<string, EntityTranslations>>(c, "_details")["account"] = d;

                double Time(Action action)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    action();
                    Application.DoEvents();
                    return sw.Elapsed.TotalMilliseconds;
                }
                string Ms(double ms) => $"{ms:0} ms";

                var grids = Field<Dictionary<ItemArea, DataGridView>>(c, "_grids");
                results.Add($"INFO  {name}: open table (all tabs filled): {Ms(Time(() => Call(c, "FillDetailGrids")))} – {grids.Sum(g => g.Value.RowCount)} rows");
                results.Add($"INFO  {name}: Columns tab only: {Ms(Time(() => Call(c, "FillGrid", ItemArea.Fields)))}");
                results.Add($"INFO  {name}: Forms tab only: {Ms(Time(() => Call(c, "FillGrid", ItemArea.Forms)))}");
                results.Add($"INFO  {name}: open table again (warm): {Ms(Time(() => Call(c, "FillDetailGrids")))}");
                var formsGrid = grids[ItemArea.Forms];
                Field<PivotBar>(c, "_pivot").Select((int)ItemArea.Forms);
                results.Add($"INFO  {name}: switch to Forms tab + paint: {Ms(Time(() => { formsGrid.Invalidate(); formsGrid.Update(); }))}");
                results.Add($"INFO  {name}: sort Forms tab by name: {Ms(Time(() => Call(c, "SortBy", ItemArea.Forms, formsGrid.Columns["info3"])))}");
                Field<PivotBar>(c, "_pivot").Select((int)ItemArea.Fields);
                results.Add($"INFO  {name}: search “col1” (all tabs): {Ms(Time(() => { Field<TextBox>(c, "_txtDetailSearch").Text = "col1"; Call(c, "FillDetailGrids"); }))}");
                Field<TextBox>(c, "_txtDetailSearch").Text = "";
                Call(c, "FillDetailGrids");
                results.Add($"INFO  {name}: expand all columns:{Ms(Time(() => Call(c, "SetAllExpanded", true)))} – {grids[ItemArea.Fields].RowCount} rows");
                Call(c, "SetAllExpanded", false);

                var fields = grids[ItemArea.Fields];
                var target = GridRow(c, ItemArea.Fields, i => i.Kind == ItemKind.AttributeDisplayName);
                results.Add($"INFO  {name}: one edit (cell value changed): {Ms(Time(() => target.Cells["lang_1031"].Value = "Neuer Text"))}");
                results.Add($"INFO  {name}: refresh colours (each save step): {Ms(Time(() => Call(c, "RefreshDetailVisuals")))}");
                results.Add($"INFO  {name}: paint Columns tab: {Ms(Time(() => { fields.Invalidate(); fields.Update(); }))}");

                var scope = new SolutionScope { Solution = new SolutionInfo { Id = Guid.NewGuid(), UniqueName = "big", FriendlyName = "Big" } };
                scope.Entities["account"] = false;
                foreach (var col in columns.Take(300)) scope.Attributes.Add("account." + col);
                SetField(c, "_scope", scope);
                results.Add($"INFO  {name}: with solution filter (all tabs): {Ms(Time(() => Call(c, "FillDetailGrids")))}");
                SetField(c, "_scope", null);

                var list = Enumerable.Range(0, 1500).Select(i => new EntityListItem { LogicalName = "table" + i, Labels = L("Table " + i, "Tabelle " + i) }).ToList();
                SetField(c, "_entityList", list);
                results.Add($"INFO  {name}: table list with 1500 tables: {Ms(Time(() => Call(c, "FillEntityGrid")))}");
                form.Close();
            }
            c.Dispose();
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
                    IEnumerable<TranslationItem> Shown() => Rows(c, ItemArea.Fields).Select(r => r.Item);

                    var children = Shown().Where(i => i.Attribute == "name" && i.Kind != ItemKind.AttributeDisplayName).ToList();
                    results.Add(Check(children.Count(i => i.Kind == ItemKind.FormCell) == 2 && children.Count(i => i.Kind == ItemKind.ViewUsage) == 2,
                        name, $"expanded column shows its form labels and views ({children.Count} rows)"));

                    var nameRow = GridRow(c, ItemArea.Fields, i => i.Kind == ItemKind.AttributeDisplayName && i.Attribute == "name");
                    results.Add(Check(((string)nameRow.Cells["exp"].Value ?? "").StartsWith("▾"), name, $"expander shows “{nameRow.Cells["exp"].Value}”"));

                    // translate a form label directly under the column
                    var formRow = GridRow(c, ItemArea.Fields, i => i.Kind == ItemKind.FormCell && i.FormType == "Quick create");
                    var formItem = Rows(c, ItemArea.Fields)[formRow.Index].Item;
                    columns.CurrentCell = formRow.Cells["lang_1031"];
                    var began = columns.BeginEdit(false);
                    columns.CancelEdit();
                    formRow.Cells["lang_1031"].Value = "Firmenname";
                    results.Add(Check(began && formItem.Get(1031) == "Firmenname" && formItem.IsDirty(1031), name, "form label can be translated under the column"));
                    var formsTabRow = GridRow(c, ItemArea.Forms, i => i == formItem);
                    results.Add(Check((string)formsTabRow.Cells["lang_1031"].Value == "Firmenname", name, "Forms tab shows the same new value"));

                    // views are info only
                    var viewRow = GridRow(c, ItemArea.Fields, i => i.Kind == ItemKind.ViewUsage);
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
                    Call(c, "ToggleExpand", RowIndex(c, ItemArea.Fields, i => i.Attribute == "primarycontactid"), (bool?)true);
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
                Trace(name + ": " + what);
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

                Step("starts empty with the table filter “account, contact, salesorder” (no start screen)", () =>
                {
                    if (Field<DataGridView>(control, "_gridEntities").Rows.Count != 0) throw new InvalidOperationException("tables listed before Load");
                    if (Field<ToolStripTextBox>(control, "_txtFilter").Text != "account, contact, salesorder") throw new InvalidOperationException("filter not prefilled");
                    if (Descendants(control).Any(x => x.GetType().Name == "TableChooser")) throw new InvalidOperationException("start screen still there");
                });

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
