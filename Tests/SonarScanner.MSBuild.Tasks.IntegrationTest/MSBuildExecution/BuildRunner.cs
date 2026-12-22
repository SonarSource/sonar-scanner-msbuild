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

namespace SonarScanner.MSBuild.Tasks.IntegrationTest;

/// <summary>
/// Utility classes that handles executing msbuild.exe and return a log describing the build.
/// </summary>
public static class BuildRunner
{
    public static BuildLog BuildTargets(TestContext testContext, string projectFile, params string[] targets) =>
        BuildTargets(testContext, projectFile, buildShouldSucceed: true, targets: targets);

    public static BuildLog BuildTargets(TestContext testContext, string projectFile, bool buildShouldSucceed, params string[] targets)
    {
        // Expecting a path like "C:\Program Files (x86)\Microsoft Visual Studio\2017\Enterprise\MSBuild\15.0\Bin\msbuild.exe"
        var exePath = MSBuildLocator.GetMSBuildPath(testContext);
        exePath.Should().NotBeNull("Test setup failure - failed to locate MSBuild.exe");
        File.Exists(exePath).Should().BeTrue($"expecting the returned msbuild.exe file to exist. File path: {exePath}");
        var executable = Path.GetFileName(exePath);
        // Case-insensitive: MSBUILD_PATH yields "MSBuild.exe", while ISetupInstance.ResolvePath yields "msbuild.exe".
        executable.Should().MatchRegex(@"(?i)(msbuild\.exe|dotnet)");

        // We generate binary log because the build is being run in a separate process so we can't directly capture the property values or which tasks/targets were executed.
        var projectDir = Path.GetDirectoryName(projectFile);
        var binaryLogPath = Path.Combine(projectDir, Path.ChangeExtension(Path.GetRandomFileName(), ".binlog"));
        List<string> msbuildArgs =
        [
            .. executable == "dotnet" ? (string[])["msbuild"] : [],
            projectFile,
            "/bl:" + binaryLogPath,
            // The projects must not inherit Tests/Directory.Build.targets, regardless of where they are located.
            "/p:ImportDirectoryBuildTargets=false",
            // The projects must not import the user-level ImportBefore/ImportAfter targets: TargetsInstallerTests writes there while these builds run in parallel,
            // so the builds would pick up its dummy targets, and their reads block its writes on Unix (FileShare is enforced via flock).
            "/p:ImportUserLocationsByWildcardBeforeMicrosoftCommonTargets=false",
            "/p:ImportUserLocationsByWildcardAfterMicrosoftCommonTargets=false"
        ];
        Console.WriteLine("Project Directory: " + projectDir);

        msbuildArgs.Add($"/t:{(targets?.Length > 0 ? string.Join(";", targets) : $"{TargetConstants.Restore};{TargetConstants.DefaultBuild}")}");

        // Run the build
        var args = new ProcessRunnerArguments(exePath)
        {
            CmdLineArgs = msbuildArgs.Select(x => new ProcessRunnerArguments.Argument(x)).ToArray()
        };
        var logger = new ConsoleLogger(true);
        var runtime = new Runtime(
            new OperatingSystemProvider(FileWrapper.Instance, logger),
            DirectoryWrapper.Instance,
            FileWrapper.Instance,
            logger,
            new Telemetry(FileWrapper.Instance, logger),
            new DateTimeWrapper(),
            new AnalysisWarnings(FileWrapper.Instance, logger));
        var runner = new ProcessRunner(runtime);
        var success = runner.Execute(args);

        File.Exists(binaryLogPath).Should().BeTrue();
        testContext.AddResultFile(binaryLogPath);

        success.Succeeded.Should().Be(buildShouldSucceed);

        return new BuildLog(binaryLogPath);
    }
}
