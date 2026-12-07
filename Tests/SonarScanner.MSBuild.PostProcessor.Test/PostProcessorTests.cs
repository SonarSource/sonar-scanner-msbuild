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

using NSubstitute.ReceivedExtensions;
using SonarScanner.MSBuild.Shim;
using SonarScanner.MSBuild.TFS;
using static FluentAssertions.FluentActions;
using static SonarScanner.MSBuild.TFS.BuildVNextCoverageReportProcessor;

namespace SonarScanner.MSBuild.PostProcessor.Test;

[TestClass]
public class PostProcessorTests
{
    private const string CredentialsErrorMessage = "Credentials must be passed in both begin and end steps or not at all";
    private const string TruststorePasswordErrorMessage = "'sonar.scanner.truststorePassword' must be specified in the end step when specified during the begin step.";

    private readonly PostProcessor sut;
    private readonly TestContext testContext;
    private readonly TargetsUninstaller targetsUninstaller;
    private readonly AnalysisConfig config;
    private readonly SonarEngineWrapper engine;
    private readonly BuildVNextCoverageReportProcessor coverageReportProcessor;
    private readonly RoslynV1SarifFixer sarifFixer;
    private readonly ScannerEngineInputGenerator scannerEngineInputGenerator;
    private readonly ScannerEngineInput scannerEngineInput;
    private readonly TestRuntime runtime;
    private BuildSettings settings;

    public PostProcessorTests(TestContext testContext)
    {
        this.testContext = testContext;
        settings = BuildSettings.CreateForTesting(TestUtils.CreateTestSpecificFolderWithSubPaths(testContext));
        Directory.CreateDirectory(settings.SonarOutputDirectory);
        config = new()
        {
            SonarOutputDir = settings.SonarOutputDirectory,
            SonarConfigDir = settings.SonarConfigDirectory,
            EngineJarPath = "engine.jar"
        };
        config.SetBuildUri("http://test-build-uri");
        runtime = new();
        engine = Substitute.For<SonarEngineWrapper>(runtime, Substitute.For<IProcessRunner>());
        engine.Execute(null, null, null).ReturnsForAnyArgs(true);
        targetsUninstaller = Substitute.For<TargetsUninstaller>(runtime.Logger);
        coverageReportProcessor = Substitute
            .For<BuildVNextCoverageReportProcessor>(runtime);
        coverageReportProcessor.ProcessCoverageReports(null, null).ReturnsForAnyArgs(new AdditionalProperties([@"VS\Test\Path"], [@"VS\XML\Coverage\Path"], coverageConversionPerformed: true));
        sarifFixer = Substitute.For<RoslynV1SarifFixer>(runtime);
        scannerEngineInputGenerator = Substitute.For<ScannerEngineInputGenerator>(config, Substitute.For<IAnalysisPropertyProvider>(), runtime);
        scannerEngineInput = new ScannerEngineInput(config);
        sut = new PostProcessor(
            engine,
            runtime,
            targetsUninstaller,
            coverageReportProcessor,
            sarifFixer);
    }

    [TestMethod]
    public void Constructor_NullArguments_ThrowsArgumentNullException()
    {
        var engn = engine;
        var rntm = runtime;
        var tuin = targetsUninstaller;
        var crpr = coverageReportProcessor;
        Invoking(() => new PostProcessor(null, null, null, null, null)).Should().Throw<ArgumentNullException>().WithParameterName("sonarEngine");
        Invoking(() => new PostProcessor(engn, null, null, null, null)).Should().Throw<ArgumentNullException>().WithParameterName("runtime");
        Invoking(() => new PostProcessor(engn, rntm, null, null, null)).Should().Throw<ArgumentNullException>().WithParameterName("targetUninstaller");
        Invoking(() => new PostProcessor(engn, rntm, tuin, null, null)).Should().Throw<ArgumentNullException>().WithParameterName("coverageReportProcessor");
        Invoking(() => new PostProcessor(engn, rntm, tuin, crpr, null)).Should().Throw<ArgumentNullException>().WithParameterName("sarifFixer");
    }

    [TestMethod]
    public void PostProc_NoProjectsToAnalyze_NoExecutionTriggered()
    {
        Execute(withProject: false).Should().BeFalse("Expecting post-processor to have failed");
        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
        runtime.Logger.Should().HaveNoErrors()
            .And.HaveNoWarnings();
        runtime.AnalysisWarnings.Should().HaveNoMessages();
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_ExecutionSucceedsWithErrorLogs()
    {
        engine.WhenForAnyArgs(x => x.Execute(null, null, null)).Do(x => runtime.LogError("Errors"));

        Execute().Should().BeTrue("Expecting post-processor to have succeeded");
        engine.Received().Execute(
            config,
            Arg.Any<string>(),
            Arg.Is<IAnalysisPropertyProvider>(x => !x.GetAllProperties().Any()));
        runtime.Logger.Should().HaveErrors(1)
            .And.HaveNoWarnings();
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_ExecutionSucceedsTelemetryIsWritten()
    {
        Execute().Should().BeTrue("Expecting post-processor to have succeeded");
        runtime.Telemetry.OutputPath.Should().Be(settings.SonarOutputDirectory, because: "Telemetry.Write() needs to be called.");
    }

    [TestMethod]
    public void PostProc_FailsOnInvalidArgs()
    {
        Execute("/d:sonar.foo=bar").Should().BeFalse("Expecting post-processor to have failed");
        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
        runtime.Logger.Should().HaveErrors(1)
            .And.HaveNoWarnings();
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_ValidArgsPassedThrough()
    {
        config.HasBeginStepCommandLineCredentials = true;
        var suppliedArgs = new[]
        {
            "/d:sonar.password=\"my pwd\"",
            "/d:sonar.login=login",
            "/d:sonar.token=token",
        };
        var expectedArgs = new[]
        {
            "-Dsonar.password=\"my pwd\"",
            "-Dsonar.login=login",
            "-Dsonar.token=token"
        };
        scannerEngineInput.Add("sonar", "unsafe.value", "This value contains sensitive sonar.token and should be sanitized in the file dump");

        Execute(suppliedArgs).Should().BeTrue("Expecting post-processor to have succeeded");
        engine.Received().Execute(
            config,
            Arg.Any<string>(),
            Arg.Is<IAnalysisPropertyProvider>(x => x.GetAllProperties().Select(x => $"-D{x.Id}={x.Value}").SequenceEqual(expectedArgs)));

        var expectedScannerEngineInput = $$"""
            {
              "scannerProperties": [
                {
                  "key": "sonar.scanner.app",
                  "value": "ScannerMSBuild"
                },
                {
                  "key": "sonar.scanner.appVersion",
                  "value": "{{Utilities.ScannerVersion}}"
                },
                {
                  "key": "sonar.unsafe.value",
                  "value": "***"
                }
              ]
            }
            """;
        runtime.File.Received().WriteAllText(Path.Combine(settings.SonarOutputDirectory, "ScannerEngineInput.json"), expectedScannerEngineInput.ToEnvironmentLineEndings());
        runtime.Logger.Should().HaveDebugs($"Writing Scanner Engine Input to {Path.Combine(config.SonarOutputDir, "ScannerEngineInput.json")}");
        runtime.Logger.Should().HaveDebugs(expectedScannerEngineInput);
        runtime.Logger.Should().HaveNoErrors();
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_ScannerEngineFails()
    {
        config.HasBeginStepCommandLineCredentials = true;
        engine.Execute(null, null, null).ReturnsForAnyArgs(false);

        Execute(["/d:sonar.token=token"]).Should().BeFalse("Expecting post-processor to fail");

        engine.Received(1).Execute(
            config,
            $$"""
            {
              "scannerProperties": [
                {
                  "key": "sonar.scanner.app",
                  "value": "ScannerMSBuild"
                },
                {
                  "key": "sonar.scanner.appVersion",
                  "value": "{{Utilities.ScannerVersion}}"
                }
              ]
            }
            """
                .ToEnvironmentLineEndings(),
            Arg.Is<CmdLineArgPropertyProvider>(x => x.GetAllProperties().Count() == 1 && x.GetAllProperties().Any(x => x.Id == "sonar.token" && x.Value == "token")));
        runtime.Logger.Should().HaveNoErrors();
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_WhenSettingInFileButNoCommandLineArg_Fail()
    {
        config.HasBeginStepCommandLineCredentials = true;

        Execute().Should().BeFalse();
        runtime.Logger.Should().HaveErrors(CredentialsErrorMessage);
        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_TruststorePasswordNotProvided_Fail()
    {
        config.HasBeginStepCommandLineTruststorePassword = true;

        Execute().Should().BeFalse();
        runtime.Logger.Should().HaveErrors(TruststorePasswordErrorMessage);
        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_TruststorePasswordProvided_DoesNotFail()
    {
        config.HasBeginStepCommandLineTruststorePassword = true;

        Execute("/d:sonar.scanner.truststorePassword=foo").Should().BeTrue();
        runtime.Logger.Should().NotHaveError(TruststorePasswordErrorMessage);
    }

    [TestMethod]
    [DataRow("javax.net.ssl.trustStorePassword=foo")]
    [DataRow("javax.net.ssl.trustStorePassword=\"foo\"")]
    [DataRow("javax.net.ssl.trustStorePassword=")]
    public void PostProc_TruststorePasswordProvidedThroughEnv_DoesNotFail(string truststorePasswordProp)
    {
        config.HasBeginStepCommandLineTruststorePassword = true;
        using var env = CleanScope();
        env.SetVariable(EnvironmentVariables.SonarScannerOptsVariableName, $"-D{truststorePasswordProp}");

        Execute().Should().BeTrue();
        runtime.Logger.Should().NotHaveError(TruststorePasswordErrorMessage);
    }

    [TestMethod]
    public void PostProc_TruststorePasswordProvidedThroughScannerJavaOptsEnv_DoesNotFail()
    {
        config.HasBeginStepCommandLineTruststorePassword = true;
        using var env = CleanScope();
        env.SetVariable(EnvironmentVariables.SonarScannerJavaOptsVariableName, "-Djavax.net.ssl.trustStorePassword=foo");

        Execute().Should().BeTrue();
        runtime.Logger.Should().NotHaveError(TruststorePasswordErrorMessage);
    }

    [TestMethod]
    public void PostProc_TruststorePasswordOnlyInScannerOptsWhileScannerJavaOptsIsSet_Fail()
    {
        // SONAR_SCANNER_JAVA_OPTS wins, so the password in SONAR_SCANNER_OPTS never reaches the Scanner Engine
        config.HasBeginStepCommandLineTruststorePassword = true;
        using var env = new EnvironmentVariableScope();
        env.SetVariable(EnvironmentVariables.SonarScannerJavaOptsVariableName, "-Xmx2048m");
        env.SetVariable(EnvironmentVariables.SonarScannerOptsVariableName, "-Djavax.net.ssl.trustStorePassword=foo");

        Execute().Should().BeFalse();
        runtime.Logger.Should().HaveErrors(TruststorePasswordErrorMessage);
    }

    [TestMethod]
    public void PostProc_PasswordNotProvidedDuringBeginStepAndTruststorePasswordProvidedThroughEnvDuringEndStep_DoesNotFail()
    {
        config.HasBeginStepCommandLineTruststorePassword = false;
        using var env = CleanScope();
        env.SetVariable(EnvironmentVariables.SonarScannerOptsVariableName, "-Djavax.net.ssl.trustStorePassword=foo");

        Execute().Should().BeTrue();
        runtime.Logger.Should().NotHaveError(TruststorePasswordErrorMessage);
    }

    [TestMethod]
    public void PostProc_PasswordNotProvidedDuringBeginStepAndTruststorePasswordProvidedEndStep_DoesNotFail()
    {
        config.HasBeginStepCommandLineTruststorePassword = false;
        using var env = CleanScope();

        Execute("/d:sonar.scanner.truststorePassword=foo").Should().BeTrue();
        runtime.Logger.Should().NotHaveError(TruststorePasswordErrorMessage);
    }

    [TestMethod]
    [DataRow("sonar.scanner.truststorePassword=")]
    [DataRow("sonar.scanner.truststorePassword")]
    public void PostProc_InvalidTruststorePasswordProvided_Fail(string truststorePasswordProperty)
    {
        config.HasBeginStepCommandLineTruststorePassword = true;

        Execute($"/d:{truststorePasswordProperty}").Should().BeFalse();
        runtime.Logger.Should().HaveErrors($"The format of the analysis property {truststorePasswordProperty} is invalid");
        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_InvalidTruststorePasswordProvidedInEnv_Fail()
    {
        config.HasBeginStepCommandLineTruststorePassword = true;
        using var env = CleanScope();
        env.SetVariable(EnvironmentVariables.SonarScannerOptsVariableName, "-Dsonar.scanner.truststorePassword");

        Execute().Should().BeFalse();
        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_WhenNoSettingInFileAndCommandLineArg_Fail()
    {
        Execute("/d:sonar.token=foo").Should().BeFalse();
        runtime.Logger.Should().HaveErrors(CredentialsErrorMessage);
        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
        VerifyTargetsUninstaller();
    }

    [TestMethod]
    public void PostProc_WhenNoSettingInFileAndNoCommandLineArg_DoesNotFail()
    {
        Execute().Should().BeTrue();
        runtime.Logger.Should().NotHaveError(CredentialsErrorMessage)
            .And.NotHaveError(TruststorePasswordErrorMessage);
    }

    [TestMethod]
    public void PostProc_WhenSettingInFileAndCommandLineArg_DoesNotFail()
    {
        config.HasBeginStepCommandLineCredentials = true;

        Execute("/d:sonar.token=foo").Should().BeTrue();
        runtime.Logger.Should().NotHaveError(CredentialsErrorMessage);
    }

    [TestMethod]
    public void PostProc_SarifReportsAreFixedBeforeGeneratingResult()
    {
        Execute().Should().BeTrue();
        Received.InOrder(() =>
            {
                sarifFixer.FixReports(Arg.Is<IEnumerable<ProjectInfo>>(x => x.Single().ProjectName == "withFiles1"));
                scannerEngineInputGenerator.Generate(Arg.Is<ProjectInfo[]>(x => x.Single().ProjectName == "withFiles1"), Arg.Any<DateTimeOffset>());
            });
    }

    [TestMethod]
    public void Execute_NullArgs_Throws() =>
        sut.Invoking(x => x.Execute(null, new AnalysisConfig(), BuildSettings.CreateForTesting())).Should().ThrowExactly<ArgumentNullException>().And.ParamName.Should().Be("args");

    [TestMethod]
    public void Execute_NullAnalysisConfig_Throws() =>
        sut.Invoking(x => x.Execute([], null, BuildSettings.CreateForTesting())).Should().ThrowExactly<ArgumentNullException>().And.ParamName.Should().Be("config");

    [TestMethod]
    public void Execute_NullTeamBuildSettings_Throws() =>
        sut.Invoking(x => x.Execute([], new AnalysisConfig(), null)).Should().ThrowExactly<ArgumentNullException>().And.ParamName.Should().Be("settings");

    [TestMethod]
    public void Execute_NotTeamBuild_NoCoverageProcessorCalled()
    {
        SubstituteSettings(false);

        Execute().Should().BeTrue();
        coverageReportProcessor.DidNotReceiveWithAnyArgs().ProcessCoverageReports(null, null);
        runtime.Telemetry.Should().HaveMessage("dotnetenterprise.s4net.endstep.coverage_conversion", false);
    }

    [TestMethod]
    public void Execute_TeamBuild_CoverageReportProcessorCalled()
    {
        SubstituteSettings(true);

        Execute().Should().BeTrue();
        AssertProcessCoverageReportsCalledIfNetFramework();

#if NETFRAMEWORK
        var reader = new ScannerEngineInputReader(scannerEngineInput.ToString());
        reader.AssertProperty("sonar.cs.vstest.reportsPaths", Path.Combine("VS", "Test", "Path"));
        reader.AssertProperty("sonar.cs.vscoveragexml.reportsPaths", Path.Combine("VS", "XML", "Coverage", "Path"));
        runtime.Telemetry.Should().HaveMessage("dotnetenterprise.s4net.endstep.coverage_conversion", true);
#else
        runtime.Telemetry.Should().HaveMessage("dotnetenterprise.s4net.endstep.coverage_conversion", false);
#endif
    }

    [TestMethod]
    public void PostProc_DumpToFile_ExportsAfterCoverageAndTelemetryWithoutEngine()
    {
        SubstituteSettings(true);
        var path = Path.Combine(settings.AnalysisBaseDirectory, "export.json");
        config.LocalSettings = [new(SonarProperties.DumpToFile, path)];
        scannerEngineInput.Add("sonar", "token", "test-value");
        scannerEngineInput.Add("safe", "key", "safe value");
        string telemetryOutputPathAtExport = null;
        var coverageTelemetryLoggedAtExport = false;
        runtime.File.When(x => x.WriteAllText(path, Arg.Any<string>())).Do(
            _ =>
            {
                telemetryOutputPathAtExport = runtime.Telemetry.OutputPath;
                coverageTelemetryLoggedAtExport = runtime.Telemetry.Messages.ContainsKey("dotnetenterprise.s4net.endstep.coverage_conversion");
            });

        Execute().Should().BeTrue();

        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
        telemetryOutputPathAtExport.Should().Be(settings.SonarOutputDirectory, "telemetry must be written before the export");
        coverageTelemetryLoggedAtExport.Should().BeTrue("coverage processing must complete before the export");
        runtime.Telemetry.OutputPath.Should().Be(settings.SonarOutputDirectory);
        AssertProcessCoverageReportsCalledIfNetFramework();
        runtime.File.Received(1).WriteAllText(path, Arg.Is<string>(x => x == scannerEngineInput.CloneWithoutSensitiveData(null).ToString()));
        runtime.File.Received(1).WriteAllText(
            Path.Combine(settings.SonarOutputDirectory, "ScannerEngineInput.json"),
            Arg.Is<string>(x => x == scannerEngineInput.CloneWithoutSensitiveData().ToString()));
        new ScannerEngineInputReader(scannerEngineInput.CloneWithoutSensitiveData(null).ToString()).AssertPropertyDoesNotExist(SonarProperties.SonarToken);
    }

    [TestMethod]
    [DataRow("io")]
    [DataRow("unexpected")]
    public void PostProc_DumpToFile_WriteFails_LogsErrorAndReturnsFalse(string failure)
    {
        var path = Path.Combine(settings.AnalysisBaseDirectory, "export.json");
        config.LocalSettings = [new(SonarProperties.DumpToFile, path)];
        Exception exception = failure == "io"
            ? new IOException("Disk full.")
            : new InvalidOperationException("Unexpected failure.");
        runtime.File.When(x => x.WriteAllText(path, Arg.Any<string>())).Do(_ => throw exception);

        Execute().Should().BeFalse();

        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
        runtime.Logger.Should().HaveErrors($"Could not write Scanner Engine Input to '{path}'. {exception.Message}");
    }

    [TestMethod]
    public void PostProc_DumpToFile_NoProjectsToAnalyze_DoesNotWriteExportAndReturnsFalse()
    {
        var path = Path.Combine(settings.AnalysisBaseDirectory, "export.json");
        config.LocalSettings = [new(SonarProperties.DumpToFile, path)];

        Execute(withProject: false).Should().BeFalse();

        runtime.File.DidNotReceiveWithAnyArgs().WriteAllText(null, null);
        engine.DidNotReceiveWithAnyArgs().Execute(null, null, null);
    }

    private static EnvironmentVariableScope CleanScope() =>
        new EnvironmentVariableScope()
            .SetVariable(EnvironmentVariables.SonarScannerJavaOptsVariableName, null)
            .SetVariable(EnvironmentVariables.SonarScannerOptsVariableName, null);

    private bool Execute(string arg) =>
        Execute([arg]);

    private bool Execute(string[] args = null, bool withProject = true)
    {
        args ??= [];
        TestUtils.CreateProjectWithFiles(testContext, "withFiles1", config.SonarOutputDir);
        var startTime = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        runtime.DateTime.OffsetNow.Returns(startTime);
        scannerEngineInputGenerator.Generate(Arg.Any<ProjectInfo[]>(), startTime).Returns(withProject ? scannerEngineInput : null); // make sure runtime.DateTime.OffsetNow is used for startTime
        sut.SetScannerEngineInputGenerator(scannerEngineInputGenerator);
        var success = sut.Execute(args, config, settings);
        _ = runtime.DateTime.Received(1).OffsetNow;
        return success;
    }

    private void AssertProcessCoverageReportsCalledIfNetFramework() =>
#if NETFRAMEWORK
        coverageReportProcessor.ReceivedWithAnyArgs().ProcessCoverageReports(null, null);
#else
        coverageReportProcessor.DidNotReceiveWithAnyArgs().ProcessCoverageReports(null, null);
#endif

    private void VerifyTargetsUninstaller() =>
        targetsUninstaller.Received(1).UninstallTargets(Arg.Any<string>());

    private void SubstituteSettings(bool isAzDo)
    {
        settings = BuildSettings.CreateForTesting(analysisBaseDirectory: "basedir", isAzDo: isAzDo, buildUri: config.ReadBuildUri());
    }
}
