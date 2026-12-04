/*
 * SonarScanner for .NET
 * Copyright (C) SonarSource Sàrl
 * mailto: info AT sonarsource DOT com
 *
 * This program is free software; you can redistribute it and/or
 * modify it under the terms of the GNU Lesser General Public
 * License as published by the Free Software Foundation; either
 * version 3 of the License, or (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
 * Lesser General Public License for more details.
 *
 * You should have received a copy of the GNU Lesser General Public License
 * along with this program; if not, write to the Free Software Foundation,
 * Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.
 */

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SonarScanner.MSBuild.Shim;

public class ScannerEngineInput
{
    private const string SonarSources = "sonar.sources";
    private const string SonarTests = "sonar.tests";
    private const string SonarScannerApp = "sonar.scanner.app";
    private const string SonarScannerAppVersion = "sonar.scanner.appVersion";
    private const string SonarScannerAppValue = "ScannerMSBuild";
    private const string SonarScannerBootstrapStartTime = "sonar.scanner.bootstrapStartTime";

    // Credentials that are not part of SonarProperties.SensitivePropertyKeys (which also drives log redaction and the masked troubleshooting file).
    // They are only filtered out of the export.
    private static readonly string[] AdditionalExportSensitiveKeys =
    [
        "sonar.scanner.proxyUser",
        "sonar.scanner.proxyPassword",
        "sonar.scanner.keystorePassword",
        "javax.net.ssl.keyStorePassword"
    ];

    private readonly AnalysisConfig config;

    private readonly HashSet<string> moduleKeys = [];
    // ScannerEngine takes 2 mandatory string (non-null) properties
    // https://xtranet-sonarsource.atlassian.net/wiki/spaces/CodeOrches/pages/3155001372/Scanner+Bootstrapping#Scanner-Engine-contract
    private readonly Dictionary<string, string> scannerProperties = [];

    public ScannerEngineInput(AnalysisConfig config)
    {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        Add(SonarScannerApp, SonarScannerAppValue);
        Add(SonarScannerAppVersion, Utilities.ScannerVersion);
    }

    public ScannerEngineInput CloneWithoutSensitiveData()
    {
        var result = new ScannerEngineInput(config);
        result.moduleKeys.UnionWith(moduleKeys);
        foreach (var property in scannerProperties)
        {
            result.Add(property.Key, ProcessRunnerArguments.ContainsSensitiveData(property.Key) || ProcessRunnerArguments.ContainsSensitiveData(property.Value) ? "***" : property.Value);
        }
        return result;
    }

    // Properties are dropped, not masked, because the export is meant to be used as scanner engine input (see PostProcessor.ExportScannerEngineInput).
    // A property is dropped when its key or its value contains a sensitive marker, so credentials embedded in a value (-D options in sonar.scanner.javaOpts)
    // are caught too. Dropping a harmless property that mentions a marker is the safe side of this trade-off.
    public ScannerEngineInput CloneForExport()
    {
        var result = new ScannerEngineInput(config);
        // The constructor seeds the mandatory sonar.scanner.app properties. Start empty so they go through the same filter as every other property.
        result.scannerProperties.Clear();
        result.moduleKeys.UnionWith(moduleKeys);
        foreach (var property in scannerProperties.Where(x => !ContainsExportSensitiveData(x.Key) && !ContainsExportSensitiveData(x.Value)))
        {
            result.Add(property.Key, property.Value);
        }
        return result;
    }

    public override string ToString() =>
        JsonConvert.SerializeObject(
            new JObject
            {
                new JProperty("scannerProperties", new JArray(scannerProperties.Select(x => new JObject
                    {
                        { "key", x.Key },
                        { "value", x.Value },
                    })))
            },
            Formatting.Indented);

    public void AddBootstrapStartTime(DateTimeOffset startTime) =>
        Add(SonarScannerBootstrapStartTime, (startTime.ToUnixTimeSeconds() * 1_000).ToString()); // https://xtranet-sonarsource.atlassian.net/wiki/x/M4ANv

    public void AddProject(ProjectData project)
    {
        _ = project ?? throw new ArgumentNullException(nameof(project));
        var guid = project.Guid;
        moduleKeys.Add(guid);
        Add("sonar.modules", string.Join(",", moduleKeys));
        Add(guid, SonarProperties.ProjectKey, config.SonarProjectKey + ":" + guid);
        Add(guid, SonarProperties.ProjectName, project.Project.ProjectName);
        Add(guid, SonarProperties.ProjectBaseDir, project.Project.ProjectFileDirectory().FullName);
        Add(guid, SonarProperties.WorkingDirectory, Path.Combine(config.SonarOutputDir, ".sonar", $"mod{moduleKeys.Count - 1}"));    // zero-based index
        if (!string.IsNullOrWhiteSpace(project.Project.Encoding))
        {
            Add(guid, SonarProperties.SourceEncoding, project.Project.Encoding.ToLowerInvariant());
        }
        Add(guid, project.Project.ProjectType == ProjectType.Product ? SonarTests : SonarSources, string.Empty);
        Add(guid, project.Project.ProjectType == ProjectType.Product ? SonarSources : SonarTests, project.SonarQubeModuleFiles);
    }

    public void AddVsTestReportPaths(string[] paths) =>
        Add(SonarProperties.VsTestReportsPaths, paths);

    public void AddVsXmlCoverageReportPaths(string[] paths) =>
        Add(SonarProperties.VsCoverageXmlReportsPaths, paths);

    public void AddUserSettings(IAnalysisPropertyProvider properties)
    {
        _ = properties ?? throw new ArgumentNullException(nameof(properties));
        // https://github.com/SonarSource/sonar-scanner-msbuild/issues/543 We should no longer pass the sonar.verbose=true parameter to the Scanner Engine
        foreach (var setting in properties.GetAllProperties())
        {
            Add(setting.Id, setting.Value);
        }
    }

    public void AddConfig(DirectoryInfo projectBaseDir)
    {
        Add(SonarProperties.ProjectKey, config.SonarProjectKey);
        Add(SonarProperties.ProjectName, config.SonarProjectName);
        Add(SonarProperties.ProjectVersion, config.SonarProjectVersion);
        Add(SonarProperties.WorkingDirectory, Path.Combine(config.SonarOutputDir, ".sonar"));
        Add(SonarProperties.ProjectBaseDir, projectBaseDir.FullName);
        Add(SonarProperties.PullRequestCacheBasePath, config.ReadAdditionalSetting(SonarProperties.PullRequestCacheBasePath));
    }

    public void AddSharedFiles(AnalysisFiles analysisFiles)
    {
        Add(SonarSources, analysisFiles.Sources);
        Add(SonarTests, analysisFiles.Tests);
    }

    public void Add(string keyPrefix, string keySuffix, IEnumerable<FileInfo> paths) =>
        Add(keyPrefix, keySuffix, paths.Select(x => x.FullName));

    public void Add(string keyPrefix, string keySuffix, string value) =>
        Add($"{keyPrefix}.{keySuffix}", value);

    internal void Add(string keyPrefix, string keySuffix, IEnumerable<string> values) =>
        Add(keyPrefix, keySuffix, ToMultiValueProperty(values));

    private static bool ContainsExportSensitiveData(string value) =>
        ProcessRunnerArguments.ContainsSensitiveData(value)
        || AdditionalExportSensitiveKeys.Any(x => value.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0);

    private void Add(string key, IEnumerable<FileInfo> paths) =>
        Add(key, paths.Select(x => x.FullName));

    private void Add(string key, IEnumerable<string> values) =>
        Add(key, ToMultiValueProperty(values));

    private void Add(string key, string value)
    {
        if (value is not null)
        {
            scannerProperties[key] = value;
        }
    }

    private static string ToMultiValueProperty(IEnumerable<string> paths)
    {
        return paths is null ? null : string.Join(",", paths.Select(Encode));

        // RFC4180 2.5: Each field may or may not be enclosed in double quotes
        // RFC4180 2.6: Fields containing line breaks (CRLF), double quotes, and commas should be enclosed in double-quotes.
        // RFC4180 2.7: If double-quotes are used to enclose fields, then a double-quote appearing inside a field must be escaped by preceding it with another double quote.
        static string Encode(string value) =>
            value.IndexOfAny(['\r', '\n', '\"', ',']) >= 0
                ? $"\"{value.Replace("\"", "\"\"")}\""
                : value;
    }
}
