using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace Itsum.Shared
{
    internal static class Menus
    {
        /// <summary>"Theme" dropdown with Windows default / Light / Dark.</summary>
        public static ToolStripDropDownButton ThemeMenu(Action<ThemeMode> onChanged)
        {
            var menu = new ToolStripDropDownButton("Theme") { ToolTipText = "Light or dark appearance (saved per tool)" };
            void Add(string text, ThemeMode mode)
            {
                var item = new ToolStripMenuItem(text) { Tag = mode };
                item.Click += (s, e) => onChanged(mode);
                menu.DropDownItems.Add(item);
            }
            Add("Windows default", ThemeMode.System);
            Add("Light", ThemeMode.Light);
            Add("Dark", ThemeMode.Dark);
            menu.DropDownOpening += (s, e) =>
            {
                foreach (ToolStripMenuItem item in menu.DropDownItems)
                    item.Checked = (ThemeMode)item.Tag == UiTheme.Mode;
            };
            return menu;
        }

        /// <summary>
        /// Replaces the items of a dropdown in one layout pass. Adding items one by one lays out the whole
        /// dropdown after every item – with hundreds of solutions that froze XrmToolBox for a minute.
        /// </summary>
        public static void Refill(ToolStripDropDownItem menu, IEnumerable<ToolStripItem> items)
        {
            var dropDown = menu.DropDown;
            dropDown.SuspendLayout();
            try
            {
                // not disposed: the refill can run inside a click/check handler of one of these items
                menu.DropDownItems.Clear();
                menu.DropDownItems.AddRange(items.ToArray());
                UiTheme.ApplyMenu(menu);
            }
            finally
            {
                dropDown.ResumeLayout(true);
            }
        }

        /// <summary>State of a "Languages" dropdown: the selection is applied once, when the dropdown closes.</summary>
        private sealed class LanguageMenuState
        {
            public EnvLanguages Env;
            public List<int> Applied = new List<int>();
            public Action<List<int>> OnChanged;
        }

        /// <summary>
        /// Fills a "Languages" dropdown with the installed languages. The dropdown stays open while ticking;
        /// <paramref name="onChanged"/> receives the new selection when the dropdown closes – ticking three languages
        /// rebuilds the grids once, not three times.
        /// </summary>
        public static void FillLanguageMenu(ToolStripDropDownButton menu, EnvLanguages env, IList<int> selected, Action<List<int>> onChanged)
        {
            if (!(menu.Tag is LanguageMenuState state))
            {
                state = new LanguageMenuState();
                menu.Tag = state;
                menu.DropDownClosed += (s, e) => ApplyLanguageSelection(menu);
            }
            state.Env = env;
            state.OnChanged = onChanged;
            state.Applied = selected?.ToList() ?? new List<int>();

            if (env == null || !env.All.Any())
            {
                menu.Text = "Languages";
                Refill(menu, new ToolStripItem[] { new ToolStripMenuItem("Connect to load the installed languages") { Enabled = false } });
                return;
            }

            menu.Text = "Languages: " + string.Join(", ", state.Applied.Select(Languages.Name));
            var items = new List<ToolStripItem>();
            foreach (var lcid in env.All)
            {
                var item = new ToolStripMenuItem(Languages.Label(lcid) + (lcid == env.Base ? "  – base language" : ""))
                {
                    Tag = lcid,
                    Checked = state.Applied.Contains(lcid),
                    CheckOnClick = true
                };
                item.CheckedChanged += (s, e) =>
                {
                    var selection = CheckedLanguages(menu);
                    if (selection.Count == 0)
                    {
                        item.Checked = true; // keep at least one language
                        return;
                    }
                    menu.Text = "Languages: " + string.Join(", ", Languages.Order(selection, env).Select(Languages.Name));
                };
                items.Add(item);
            }
            items.Add(new ToolStripSeparator());
            var reset = new ToolStripMenuItem("Reset to default (base + first additional language)");
            reset.Click += (s, e) =>
            {
                foreach (var mi in menu.DropDownItems.OfType<ToolStripMenuItem>().Where(i => i.Tag is int))
                    mi.Checked = env.Defaults.Contains((int)mi.Tag);
                ApplyLanguageSelection(menu);
            };
            items.Add(reset);
            Refill(menu, items);
        }

        private static List<int> CheckedLanguages(ToolStripDropDownButton menu) =>
            menu.DropDownItems.OfType<ToolStripMenuItem>().Where(i => i.Tag is int && i.Checked).Select(i => (int)i.Tag).ToList();

        /// <summary>Applies the ticked languages (when the dropdown closes) – only if they changed.</summary>
        internal static void ApplyLanguageSelection(ToolStripDropDownButton menu)
        {
            if (!(menu.Tag is LanguageMenuState state) || state.Env == null || state.OnChanged == null) return;
            var selection = CheckedLanguages(menu);
            if (selection.Count == 0) return;
            var ordered = Languages.Order(selection, state.Env);
            if (ordered.SequenceEqual(state.Applied)) return;
            state.Applied = ordered;
            state.OnChanged(ordered);
        }

        /// <summary>Opens the solution search dialog (replaceable for tests); null = cancelled.</summary>
        internal static Func<IWin32Window, IList<SolutionInfo>, SolutionInfo, SolutionInfo> PickSolution = SolutionPicker.Pick;

        /// <summary>Text of the menu entry that opens the search dialog.</summary>
        internal const string ChooseSolutionText = "Choose a solution…";

        /// <summary>
        /// "Solution" dropdown: no filter, "Choose a solution…" (search dialog – environments have hundreds of solutions,
        /// far too many for a menu), the recently used solutions of this environment, and the option to add saved changes
        /// to an unmanaged solution. The menu stays short, so it is simply rebuilt.
        /// </summary>
        public static void FillSolutionMenu(ToolStripDropDownButton menu, IList<SolutionInfo> solutions, SolutionInfo selected,
            IEnumerable<Guid> recent, bool addToSolution, Action<SolutionInfo> onSelect, Action<bool> onAddToggle)
        {
            menu.Text = selected == null ? "Solution: all" : "Solution: " + selected.FriendlyName;
            menu.ToolTipText = selected == null
                ? "Filter the tables by a solution"
                : $"{selected.FriendlyName} ({selected.UniqueName}{(selected.IsManaged ? ", managed" : "")}, version {selected.Version})";
            if (solutions == null)
            {
                Refill(menu, new ToolStripItem[] { new ToolStripMenuItem("Connect to load the solutions") { Enabled = false } });
                return;
            }

            var addEnabled = selected != null && !selected.IsManaged;
            var addTip = selected == null ? "Select an unmanaged solution first."
                : selected.IsManaged ? "Managed solutions cannot be changed – only used as a filter."
                : $"Changed tables/columns/choices/forms are added to “{selected.FriendlyName}” so you can move them with the solution.";

            var items = new List<ToolStripItem>();
            var all = new ToolStripMenuItem("All tables (no solution filter)") { Checked = selected == null, Tag = "all" };
            all.Click += (s, e) => onSelect(null);
            items.Add(all);

            var managed = solutions.Count(s => s.IsManaged);
            var pick = new ToolStripMenuItem(ChooseSolutionText + $"   ({solutions.Count - managed} unmanaged, {managed} managed)")
            {
                Tag = "pick",
                Enabled = solutions.Count > 0,
                ToolTipText = "Search all solutions of this environment"
            };
            pick.Click += (s, e) =>
            {
                IWin32Window owner = menu.Owner?.FindForm() ?? (IWin32Window)menu.Owner;
                var chosen = PickSolution(owner, solutions, selected);
                if (chosen != null) onSelect(chosen);
            };
            items.Add(pick);

            // recently used in this environment (the current one first)
            var byId = new Dictionary<Guid, SolutionInfo>();
            foreach (var solution in solutions) byId[solution.Id] = solution;
            var shown = new List<SolutionInfo>();
            if (selected != null && byId.ContainsKey(selected.Id)) shown.Add(byId[selected.Id]);
            foreach (var id in recent ?? Enumerable.Empty<Guid>())
            {
                if (shown.Count >= ToolSettings.RecentSolutions) break;
                if (byId.TryGetValue(id, out var solution) && shown.All(x => x.Id != id)) shown.Add(solution);
            }
            if (shown.Count > 0)
            {
                items.Add(new ToolStripSeparator());
                items.Add(new ToolStripMenuItem("Recently used") { Enabled = false });
                foreach (var solution in shown)
                {
                    var item = new ToolStripMenuItem("   " + solution) { Checked = selected?.Id == solution.Id, ToolTipText = $"Version {solution.Version}", Tag = solution };
                    var current = solution;
                    item.Click += (s, e) => onSelect(current);
                    items.Add(item);
                }
            }

            items.Add(new ToolStripSeparator());
            var add = new ToolStripMenuItem("Add saved changes to the selected solution")
            {
                CheckOnClick = true,
                Checked = addToSolution && addEnabled,
                Enabled = addEnabled,
                ToolTipText = addTip
            };
            add.CheckedChanged += (s, e) => onAddToggle(add.Checked);
            items.Add(add);
            Refill(menu, items);
        }

        /// <summary>Keeps a dropdown open while check items are clicked.</summary>
        public static void KeepOpenOnCheck(ToolStripDropDownButton menu)
        {
            menu.DropDown.Closing += (s, e) =>
            {
                if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked && menu.DropDown.Items.OfType<ToolStripMenuItem>().Any(i => i.Selected && i.CheckOnClick))
                    e.Cancel = true;
            };
        }
    }
}
