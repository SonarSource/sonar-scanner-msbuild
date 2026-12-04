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

using SonarScanner.MSBuild.Shim;
using SonarScanner.MSBuild.TFS;

namespace SonarScanner.MSBuild.PostProcessor;

public class PostProcessor
{
    private readonly SonarEngineWrapper sonarEngine;
    private readonly IRuntime runtime;
    private readonly TargetsUninstaller targetUninstaller;
    private readonly BuildVNextCoverageReportProcessor coverageReportProcessor;
    private readonly RoslynV1SarifFixer sarifFixer;

    private ScannerEngineInputGenerator scannerEngineInputGenerator;

    public PostProcessor(SonarEngineWrapper sonarEngine,
                         IRuntime runtime,
                         TargetsUninstaller targetUninstaller,
                         BuildVNextCoverageReportProcessor coverageReportProcessor,
                         RoslynV1SarifFixer sarifFixer)
    {
        this.sonarEngine = sonarEngine ?? throw new ArgumentNullException(nameof(sonarEngine));
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.targetUninstaller = targetUninstaller ?? throw new ArgumentNullException(nameof(targetUninstaller));
        this.coverageReportProcessor = coverageReportProcessor ?? throw new ArgumentNullException(nameof(coverageReportProcessor));
        this.sarifFixer = sarifFixer ?? throw new ArgumentNullException(nameof(sarifFixer));
    }

    public virtual bool Execute(string[] args, AnalysisConfig config, BuildSettings settings)
    {
        _ = args ?? throw new ArgumentNullException(nameof(args));
        _ = config ?? throw new ArgumentNullException(nameof(config));
        _ = settings ?? throw new ArgumentNullException(nameof(settings));
        var startTime = runtime.DateTime.OffsetNow;
        runtime.Logger.SuspendOutput(); // Wait for the correct verbosity to be calculated
        targetUninstaller.UninstallTargets(config.SonarBinDir);
        if (!ArgumentProcessor.TryProcessArgs(args, runtime.Logger, out var cmdLineArgs))
        {
            runtime.Logger.ResumeOutput();
            return false;   // logging already done
        }
        runtime.Logger.Verbosity = VerbosityCalculator.ComputeVerbosity(config.CreatePropertyProvider(true, runtime.Logger), runtime.Logger);
        runtime.Logger.ResumeOutput();
        LogStartupSettings(config, settings);
        if (!CheckCredentialsInCommandLineArgs(config, cmdLineArgs) || !CheckEnvironmentConsistency(config, settings))
        {
            return false;   // logging already done
        }

        var projects = ProjectLoader.LoadFrom(config.SonarOutputDir);
        sarifFixer.FixReports(projects);
        scannerEngineInputGenerator ??= new ScannerEngineInputGenerator(config, cmdLineArgs, runtime);
        if (scannerEngineInputGenerator.Generate(projects, startTime) is { } input)
        {
            // This is the last moment where we can set telemetry, because telemetry needs to be written before the scanner/engine invocation.
            runtime.Telemetry[TelemetryKeys.EndstepCoverageConversion] = ProcessCoverageReport(config, settings, input);
            runtime.Telemetry.Write(settings.SonarOutputDirectory);
            DumpScannerEngineInput(settings, input);
            // The export comes last, after coverage processing and telemetry, so it holds what a regular analysis would have sent to the engine.
            // The setting is read from the merged provider: the begin step persisted it in the local settings of the analysis config.
            return config.CreatePropertyProvider(true, runtime.Logger).TryGetProperty(SonarProperties.DumpToFile, out var dumpToFile)
                ? ExportScannerEngineInput(dumpToFile.Value, input)
                : sonarEngine.Execute(config, input.ToString(), cmdLineArgs);
        }
        else
        {
            return false;
        }
    }

    internal void SetScannerEngineInputGenerator(ScannerEngineInputGenerator scannerEngineInputGenerator) =>
        this.scannerEngineInputGenerator = scannerEngineInputGenerator;

    private bool ExportScannerEngineInput(string path, ScannerEngineInput input)
    {
        // The exported file is meant to be used as scanner engine input again. That is why sensitive properties are removed instead of being masked
        // like in the troubleshooting file (see DumpScannerEngineInput): a masked value would be used as a real credential, a missing one can be provided again.
        // The path is provided by the user, so a path that cannot be written is reported as an error and not as a crash of the end step.
        try
        {
            runtime.File.WriteAllText(path, input.CloneForExport().ToString());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            runtime.LogError(Resources.ERROR_WritingScannerEngineInput, path);
            return false;
        }
    }

    private void LogStartupSettings(AnalysisConfig config, BuildSettings settings)
    {
        var environmentMessage = settings.IsAzureDevOps ? Resources.SETTINGS_InTeamBuild : Resources.SETTINGS_NotInTeamBuild;
        runtime.LogDebug(Resources.MSG_LoadingConfig, config.FileName);
        runtime.LogDebug(environmentMessage);
        runtime.LogDebug(
            Resources.SETTING_DumpSettings,
            settings.AnalysisBaseDirectory,
            settings.BuildDirectory,
            settings.SonarBinDirectory,
            settings.SonarConfigDirectory,
            settings.SonarOutputDirectory,
            settings.AnalysisConfigFilePath);
    }

    private void DumpScannerEngineInput(BuildSettings settings, ScannerEngineInput engineInput)
    {
        var path = Path.Combine(settings.SonarOutputDirectory, "ScannerEngineInput.json");
        var sanitizedOutput = engineInput.CloneWithoutSensitiveData().ToString();
        runtime.LogDebug(Resources.MSG_WritingScannerEngineInput, path);
        runtime.LogDebug(sanitizedOutput);
        runtime.File.WriteAllText(path, sanitizedOutput); // For customer troubleshooting only
    }

    /// <summary>
    /// Returns a boolean indicating whether the information in the environment variables matches that in the analysis config file to detect invalid Agent setup.
    /// </summary>
    private bool CheckEnvironmentConsistency(AnalysisConfig config, BuildSettings settings)
    {
        // Currently we're only checking that the build Uris match as this is the most likely error - it probably means that an old analysis config file has been left behind somehow.
        // e.g. a build definition used to include analysis but has changed so that it is no longer an analysis build, but there is still an old analysis config on disc.
        if (!settings.IsAzureDevOps)
        {
            return true;
        }

        var configUri = config.ReadBuildUri();
        var environmentUri = settings.BuildUri;
        if (string.Equals(configUri, environmentUri, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        else
        {
            runtime.LogError(Resources.ERROR_BuildUrisDontMatch, environmentUri, configUri, settings.AnalysisConfigFilePath);
            return false;
        }
    }

    /// <summary>
    /// Credentials must be passed to both begin and end step (or not passed at all). If the credentials are passed to only
    /// one of the steps the analysis will fail so let's fail-fast with an explicit message.
    /// </summary>
    private bool CheckCredentialsInCommandLineArgs(AnalysisConfig config, IAnalysisPropertyProvider cmdLineArgs)
    {
        var hasCredentialsInEndStep = cmdLineArgs.HasProperty(SonarProperties.SonarToken) || cmdLineArgs.HasProperty(SonarProperties.SonarUserName);
        if (config.HasBeginStepCommandLineCredentials ^ hasCredentialsInEndStep)
        {
            runtime.LogError(Resources.ERROR_CredentialsNotSpecified);
            return false;
        }

        ScannerJavaOpts.TryGetFromEnvironment(out _, out var sonarScannerOpts);
        var hasTruststorePasswordInEndStep = cmdLineArgs.HasProperty(SonarProperties.TruststorePassword)
            || (sonarScannerOpts is not null && sonarScannerOpts.Contains("-Djavax.net.ssl.trustStorePassword="));
        // Truststore password must be passed to the end step when it was passed to the begin step
        // However, it is not mandatory to pass it to the begin step to pass it to the end step
        if (config.HasBeginStepCommandLineTruststorePassword && !hasTruststorePasswordInEndStep)
        {
            runtime.LogError(Resources.ERROR_TruststorePasswordNotSpecified);
            return false;
        }

        return true;
    }

    private bool ProcessCoverageReport(AnalysisConfig config, BuildSettings settings, ScannerEngineInput scannerEngineInput)
    {
#if NETFRAMEWORK
        if (settings.IsAzureDevOps)
        {
            runtime.LogInfo(Resources.MSG_ConvertingCoverageReports);
            var additionalProperties = coverageReportProcessor.ProcessCoverageReports(config, settings);
            scannerEngineInput.AddVsTestReportPaths(additionalProperties.VsTestReportsPaths);
            scannerEngineInput.AddVsXmlCoverageReportPaths(additionalProperties.VsCoverageXmlReportsPaths);
            return additionalProperties.CoverageConversionPerformed;
        }
#endif
        return false;
    }
}
