using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mono.Cecil;

namespace BinaryCompatChecker;

public partial class Checker
{
    /// <summary>
    /// When /ignoreSourceVersions is set, strips ", Version=x.x.x.x" from the source
    /// assembly name in diagnostic lines so baselines are version-agnostic.
    /// Matches patterns like:
    ///   In assembly 'Foo, Version=1.2.3.4, PublicKeyToken=...'
    ///   Assembly `Foo, Version=1.2.3.4, PublicKeyToken=...`
    /// Only strips the version from the source (reporting) assembly, not from the
    /// referenced (target) assembly.
    /// </summary>
    private static readonly Regex SourceVersionPattern = new(
        @"(?<=In assembly '[^']*?), Version=[\d]+\.[\d]+\.[\d]+\.[\d]+(?=[^']*?':)|" +
        @"(?<=Assembly `[^`]*?), Version=[\d]+\.[\d]+\.[\d]+\.[\d]+(?=[^`]*?`)",
        RegexOptions.Compiled);

    private static string StripSourceVersion(string line)
    {
        return SourceVersionPattern.Replace(line, "");
    }

    private static void ReportResults(CheckResult result)
    {
        var baselineFile = result.BaselineFile;
        var reportFile = result.ReportFile;
        var commandLine = result.CommandLine;

        List<string> reportLines = new();

        foreach (var diagnostic in result.ActualDiagnostics.OrderBy(s => s))
        {
            var text = diagnostic.Replace('\r', ' ').Replace('\n', ' ');
            text = text.Replace(", Culture=neutral", "");
            reportLines.Add(text);
        }

        if (File.Exists(baselineFile))
        {
            var baseline = File.ReadLines(baselineFile).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();

            // When ignoreSourceVersions is set, normalize both sides by stripping
            // source assembly versions before comparison. This allows a single baseline
            // to work across builds that produce different assembly versions.
            IEnumerable<string> baselineForCompare = baseline;
            IEnumerable<string> reportForCompare = reportLines;
            if (commandLine.IgnoreSourceVersions)
            {
                baselineForCompare = baseline.Select(StripSourceVersion);
                reportForCompare = reportLines.Select(StripSourceVersion);
            }

            // Determine if there is a mismatch.
            // In ignoreExtraBaselineEntries mode, only new lines (in report but not in baseline) count.
            // Missing expected lines are OK — assemblies may not be present in every build config.
            bool hasMismatch;
            if (commandLine.IgnoreExtraBaselineEntries)
            {
                var added = reportForCompare.Except(baselineForCompare, StringComparer.OrdinalIgnoreCase);
                hasMismatch = added.Any();
            }
            else
            {
                hasMismatch = !Enumerable.SequenceEqual(baselineForCompare, reportForCompare, StringComparer.OrdinalIgnoreCase);
            }

            if (hasMismatch)
            {
                if (commandLine.EnableDefaultOutput || commandLine.OutputSummary)
                {
                    if (!commandLine.IsBatchMode)
                    {
                        string customPrompt = commandLine.CustomFailurePrompt != null ? $"{Environment.NewLine}{commandLine.CustomFailurePrompt}" : "";
                        WriteError($@"Binary compatibility check failed.{customPrompt}
The current report is different from the baseline file.
Baseline file: {baselineFile}
Report file: {reportFile}");
                    }
                }

                if (commandLine.IsBatchMode)
                {
                    result.BaselineDiagnostics = baseline;
                    result.ActualDiagnostics = reportLines;
                }
                else
                {
                    if (commandLine.IgnoreSourceVersions)
                    {
                        OutputDiff(commandLine,
                            baseline.Select(StripSourceVersion),
                            reportLines.Select(StripSourceVersion));
                    }
                    else
                    {
                        OutputDiff(commandLine, baseline, reportLines);
                    }
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(reportFile));
                    File.WriteAllLines(reportFile, reportLines);
                }
                catch (Exception ex)
                {
                    WriteError(ex.Message);
                }

                result.Success = false;
            }
            else
            {
                if (commandLine.EnableDefaultOutput || commandLine.OutputSummary)
                {
                    if (!commandLine.IsBatchMode)
                    {
                        WriteLine($"Binary compatibility report matches the baseline file.", ConsoleColor.Green);
                    }
                }
            }
        }
        else if (!File.Exists(reportFile))
        {
            if (reportLines.Count > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(reportFile));

                // initial baseline creation mode
                File.WriteAllLines(reportFile, reportLines);

                if (commandLine.EnableDefaultOutput || commandLine.OutputSummary)
                {
                    if (!commandLine.IsBatchMode)
                    {
                        WriteError("Binary compatibility check failed.");
                        if (!string.IsNullOrEmpty(commandLine.CustomFailurePrompt))
                        {
                            WriteError(commandLine.CustomFailurePrompt);
                        }

                        WriteError($"Wrote {reportFile}");
                    }
                }

                result.BaselineDiagnostics = Array.Empty<string>();
                result.ActualDiagnostics = reportLines;

                if (!commandLine.IsBatchMode)
                {
                    OutputDiff(commandLine, Array.Empty<string>(), reportLines);
                }

                result.Success = false;
            }
        }

        ListExaminedAssemblies(result, reportFile);

        if (commandLine.ReportIVT)
        {
            WriteIVTReport(result, reportFile);

            WriteIVTReport(result, 
                reportFile,
                ".ivt.roslyn.txt",
                u => Framework.IsRoslynAssembly(u.ExposingAssembly) && !Framework.IsRoslynAssembly(u.ConsumingAssembly));
        }
    }

    public static void WriteError(string text)
    {
        WriteLine(text, ConsoleColor.Red, Console.Error);
    }

    public static void WriteWarning(string text)
    {
        WriteLine(text, ConsoleColor.Yellow, Console.Error);
    }

    public static void WriteLine(string text = "", ConsoleColor? color = null, TextWriter writer = null)
    {
        writer ??= Console.Out;

        lock (writer)
        {
            Write(text, color, writer);
            writer.WriteLine();
        }
    }

    public static void Write(string text, ConsoleColor? color = null, TextWriter writer = null)
    {
        writer ??= Console.Out;

        lock (writer)
        {
            ConsoleColor originalColor = ConsoleColor.Gray;
            if (color != null)
            {
                originalColor = Console.ForegroundColor;
                Console.ForegroundColor = color.Value;
            }

            writer.Write(text);

            if (color != null)
            {
                Console.ForegroundColor = originalColor;
            }
        }
    }

    public static void OutputDiff(CommandLine commandLine, IEnumerable<string> baseline, IEnumerable<string> reportLines)
    {
        var removed = baseline.Except(reportLines, StringComparer.OrdinalIgnoreCase);
        var added = reportLines.Except(baseline, StringComparer.OrdinalIgnoreCase);

        if (removed.Any())
        {
            if (commandLine.EnableDefaultOutput || commandLine.OutputExpectedWarnings)
            {
                if (commandLine.EnableDefaultOutput || commandLine.OutputSummary)
                {
                    WriteWarning("=================================");
                    WriteWarning("These expected lines are missing:");
                    WriteExpectedWarnings(removed);
                    WriteWarning("=================================");
                }
                else
                {
                    WriteExpectedWarnings(removed);
                }
            }
        }

        if (added.Any())
        {
            if (commandLine.EnableDefaultOutput || commandLine.OutputNewWarnings)
            {
                if (commandLine.EnableDefaultOutput || commandLine.OutputSummary)
                {
                    WriteError("=================================");
                    WriteError("These actual lines are new:");
                    WriteNewWarnings(added);
                    WriteError("=================================");
                }
                else
                {
                    WriteNewWarnings(added);
                }
            }
        }
    }

    private static void WriteExpectedWarnings(IEnumerable<string> removed)
    {
        foreach (var removedLine in removed)
        {
            WriteWarning(removedLine);
        }
    }

    private static void WriteNewWarnings(IEnumerable<string> added)
    {
        foreach (var addedLine in added)
        {
            WriteError(addedLine);
        }
    }

    private void ReportVersionMismatches(IReadOnlyList<AppConfigFile> appConfigFiles, Dictionary<string, List<VersionMismatch>> versionMismatchesByName)
    {
        int appConfigCount = appConfigFiles.Count;
        var allAppConfigNames = appConfigFiles.Select(f => f.FileName).ToArray();
        var targetsNetCore = new Dictionary<AssemblyDefinition, bool>();
        bool? isNetCoreApp = null;

        // .NET Core and .NET 5+ load an assembly that has the same identity and a higher version
        // than the referenced one. .NET Framework needs a binding redirect for that.
        bool IsLoadedByNetCore(AssemblyDefinition referencer)
        {
            if (!targetsNetCore.TryGetValue(referencer, out bool referencerTargetsNetCore))
            {
                referencerTargetsNetCore = TargetsNetCore(referencer);
                targetsNetCore[referencer] = referencerTargetsNetCore;
            }

            // An assembly that targets .NET Core can only be loaded by .NET Core.
            if (referencerTargetsNetCore)
            {
                return true;
            }

            // A .NET Standard or .NET Framework assembly can be loaded by either runtime
            // (.NET Core apps do contain net472 assemblies),
            // so the entry points found in the scan are used instead.
            isNetCoreApp ??= IsNetCoreApp();
            return isNetCoreApp.Value;
        }

        foreach (var versionMismatch in versionMismatchesByName.Values.SelectMany(list => list))
        {
            if (!versionMismatch.ExpectedReference.HasPublicKey && !versionMismatch.ActualAssembly.Name.HasPublicKey)
            {
                continue;
            }

            var expected = versionMismatch.ExpectedReference;
            var actual = versionMismatch.ActualAssembly.Name;

            // Missing types and members are checked separately,
            // so a higher version that lacks a required API is still reported.
            if (actual.Version > expected.Version &&
                string.Equals(actual.Name, expected.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(actual.Culture, expected.Culture, StringComparison.OrdinalIgnoreCase) &&
                actual.IsWindowsRuntime == expected.IsWindowsRuntime &&
                actual.GetToken() == expected.GetToken() &&
                IsLoadedByNetCore(versionMismatch.Referencer))
            {
                continue;
            }

            string referencedFullName = expected.FullName;
            if (referencedFullName.StartsWith("netstandard,"))
            {
                continue;
            }

            string actualFilePath = versionMismatch.ActualAssembly.MainModule.FileName;
            if (actualFilePath.Contains("Mono.framework"))
            {
                continue;
            }

            if (Framework.IsFrameworkRedirect(versionMismatch.ExpectedReference.Name))
            {
                continue;
            }

            if (resolvedFromFramework.Contains(actualFilePath))
            {
                continue;
            }

            actualFilePath = GetRelativePath(actualFilePath);

            string appConfigs = "";

            if (appConfigCount > 0)
            {
                var exceptConfigs =
                    versionMismatch.HandledByAppConfigs.Concat(
                    commandLine.IgnoreVersionMismatchForAppConfigs);
                var defendants = allAppConfigNames
                    .Except(exceptConfigs, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                // all app.configs have been exonerated, do not report the version mismatch
                if (defendants.Length == 0)
                {
                    continue;
                }
                else if (versionMismatch.HandledByAppConfigs.Count > 0)
                {
                    appConfigs = $". Not handled by: {string.Join(", ", defendants)}";
                }
            }

            diagnostics.Add($"Assembly `{versionMismatch.Referencer.Name.Name}` is referencing `{referencedFullName}` but found `{versionMismatch.ActualAssembly.FullName}` at `{actualFilePath}`{appConfigs}");
        }
    }

    private static void WriteIVTReport(CheckResult result, string primaryReportFile, string fileName = ".ivt.txt", Func<IVTUsage, bool> usageFilter = null)
    {
        var commandLine = result.CommandLine;

        string filePath = Path.ChangeExtension(primaryReportFile, fileName);
        var sb = new StringBuilder();

        var usages = result.IVTUsages
            .Where(u => !Framework.IsNetFrameworkAssembly(u.ConsumingAssembly) && !Framework.IsNetFrameworkAssembly(u.ExposingAssembly));

        if (usageFilter != null)
        {
            usages = usages.Where(u => usageFilter(u));
        }

        if (!usages.Any())
        {
            return;
        }

        foreach (var exposingAssembly in usages
            .GroupBy(u => u.ExposingAssembly)
            .OrderBy(g => g.Key))
        {
            sb.AppendLine($"{exposingAssembly.Key}");
            sb.AppendLine($"{new string('=', exposingAssembly.Key.Length)}");
            foreach (var consumingAssembly in exposingAssembly.GroupBy(u => u.ConsumingAssembly).OrderBy(g => g.Key))
            {
                sb.AppendLine($"  Consumed in: {consumingAssembly.Key}");
                foreach (var ivt in consumingAssembly.Select(s => s.Member).Distinct().OrderBy(s => s))
                {
                    sb.AppendLine("    " + ivt);
                }

                sb.AppendLine();
            }

            sb.AppendLine();
        }

        if (sb.Length > 0)
        {
            File.WriteAllText(filePath, sb.ToString());
            if (commandLine.EnableDefaultOutput && !commandLine.IsBatchMode)
            {
                WriteLine($"Wrote {filePath}", ConsoleColor.Green);
            }
        }
    }

    private static void ListExaminedAssemblies(CheckResult result, string reportFile)
    {
        var commandLine = result.CommandLine;

        if (!commandLine.ListAssemblies)
        {
            return;
        }

        string filePath = Path.ChangeExtension(reportFile, ".Assemblies.txt");
        var assembliesExamined = result.AssembliesExamined.OrderBy(s => s);
        File.WriteAllLines(filePath, assembliesExamined);
        if (commandLine.EnableDefaultOutput && !commandLine.IsBatchMode)
        {
            WriteLine($"Wrote {filePath}", ConsoleColor.Green);
        }
    }
}