using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Serialization;
using XrmToolBox.Extensibility;

namespace Itsum.Shared
{
    /// <summary>What was last used in one environment – offered again on the next start (nothing is loaded automatically).</summary>
    public class EnvironmentChoice
    {
        /// <summary>Environment URL (lower case).</summary>
        public string Environment { get; set; }

        /// <summary>Last table filter that was loaded ("" = all tables).</summary>
        public string Tables { get; set; }

        /// <summary>Solutions used last, most recent first (ids). The first one was active when the tool was left, unless <see cref="SolutionActive"/> is false.</summary>
        public List<Guid> Solutions { get; set; } = new List<Guid>();

        /// <summary>A solution filter was active at the end (otherwise the table filter).</summary>
        public bool SolutionActive { get; set; }
    }

    /// <summary>Per-tool settings, stored by XrmToolBox's SettingsManager (survive restarts and updates).</summary>
    public class ToolSettings
    {
        /// <summary>Recently used solutions kept per environment.</summary>
        public const int RecentSolutions = 5;

        /// <summary>Last choice per environment (tables / solutions).</summary>
        public List<EnvironmentChoice> Choices { get; set; } = new List<EnvironmentChoice>();

        /// <summary>The remembered choice of an environment (created when <paramref name="create"/>).</summary>
        public EnvironmentChoice ChoiceFor(string url, bool create = false)
        {
            var key = (url ?? string.Empty).Trim().TrimEnd('/').ToLowerInvariant();
            if (key.Length == 0) return create ? new EnvironmentChoice() : null;
            var choice = Choices.FirstOrDefault(c => string.Equals(c.Environment, key, StringComparison.Ordinal));
            if (choice == null && create)
            {
                choice = new EnvironmentChoice { Environment = key };
                Choices.Add(choice);
            }
            return choice;
        }

        /// <summary>Remembers loaded tables (no solution filter).</summary>
        public void RememberTables(string url, string tables)
        {
            var choice = ChoiceFor(url, true);
            choice.Tables = tables ?? string.Empty;
            choice.SolutionActive = false;
        }

        /// <summary>Remembers a chosen solution (null = solution filter removed).</summary>
        public void RememberSolution(string url, Guid? solution)
        {
            var choice = ChoiceFor(url, true);
            choice.SolutionActive = solution.HasValue;
            if (!solution.HasValue) return;
            choice.Solutions.Remove(solution.Value);
            choice.Solutions.Insert(0, solution.Value);
            if (choice.Solutions.Count > RecentSolutions) choice.Solutions.RemoveRange(RecentSolutions, choice.Solutions.Count - RecentSolutions);
        }

        public ThemeMode Theme { get; set; } = ThemeMode.System;

        /// <summary>LCIDs of the language columns the user picked. Empty = base language + first additional language.</summary>
        public int[] Languages { get; set; } = new int[0];

        /// <summary>Translation Manager: kinds of places NOT shown under an expanded column (e.g. "Views").</summary>
        public string[] HiddenOccurrences { get; set; } = new string[0];

        /// <summary>Tests: keep settings in memory instead of XrmToolBox's settings folder (never touch the user's real settings).</summary>
        internal static Dictionary<Type, ToolSettings> TestStore { get; set; }

        public static ToolSettings Load(Type pluginType)
        {
            if (TestStore != null)
                return TestStore.TryGetValue(pluginType, out var stored) ? stored : new ToolSettings();
            try
            {
                if (SettingsManager.Instance.TryLoad(pluginType, out ToolSettings settings, "Default") && settings != null)
                    return settings;
                var previous = LoadPrevious(pluginType.Assembly.GetName().Name, Paths.SettingsPath);
                if (previous != null)
                {
                    previous.Save(pluginType); // taken over once
                    return previous;
                }
            }
            catch
            {
                // Settings are a convenience – never block the tool because of them
            }
            return new ToolSettings();
        }

        /// <summary>
        /// Settings saved under the earlier name of the tools (“D365Tools.AuditManager” → now “Itsum.AuditManager”),
        /// so theme, languages and the last choices survive the rename. Null if there are none.
        /// </summary>
        internal static ToolSettings LoadPrevious(string assembly, string settingsFolder)
        {
            const string prefix = "Itsum.";
            if (!assembly.StartsWith(prefix, StringComparison.Ordinal) || string.IsNullOrEmpty(settingsFolder)) return null;
            var file = Path.Combine(settingsFolder, "D365Tools." + assembly.Substring(prefix.Length) + "_Default.xml");
            if (!File.Exists(file)) return null;
            using (var stream = File.OpenRead(file))
                return new XmlSerializer(typeof(ToolSettings)).Deserialize(stream) as ToolSettings;
        }

        public void Save(Type pluginType)
        {
            if (TestStore != null)
            {
                TestStore[pluginType] = this;
                return;
            }
            try
            {
                SettingsManager.Instance.Save(pluginType, this, "Default");
            }
            catch
            {
                // ignore (e.g. read-only profile)
            }
        }
    }

    /// <summary>Project links, read from assembly metadata that MSBuild generates from Directory.Build.props/.targets.</summary>
    internal static class ToolInfo
    {
        private static string Meta(string key) =>
            typeof(ToolInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value ?? string.Empty;

        public static string RepositoryUrl => Meta("RepositoryUrl").TrimEnd('/');

        private static string[] RepoParts
        {
            get
            {
                if (!Uri.TryCreate(RepositoryUrl, UriKind.Absolute, out var uri)) return new string[0];
                return uri.AbsolutePath.Trim('/').Split('/');
            }
        }

        public static string GitHubUser => RepoParts.Length > 0 ? RepoParts[0] : string.Empty;
        public static string GitHubRepository => RepoParts.Length > 1 ? RepoParts[1] : string.Empty;
        /// <summary>The tool's own README section (Directory.Build.targets → ToolDocsUrl), otherwise the README.</summary>
        public static string HelpUrl
        {
            get
            {
                var docs = Meta("HelpUrl");
                if (docs.Contains("#")) return docs;
                return RepositoryUrl.Length > 0 ? RepositoryUrl + "#readme" : string.Empty;
            }
        }
    }
}
