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

using System.Collections.Concurrent;

namespace TestUtilities;

public static class TestUtils
{
    // Target file names
    public const string AnalysisTargetFile = "SonarQube.Integration.targets";
    public const string ImportsBeforeFile = "SonarQube.Integration.ImportBefore.targets";

    /// <summary>
    /// Test class + Test name --> Test directory. Used to prevent creating multiple directories for the same test
    /// in case CreateTestSpecificFolder is called multiple times.
    /// </summary>
    private static readonly ConcurrentDictionary<string, string> TestDirectoriesMap = new();

    /// <summary>
    /// Root of all test specific folders. It is outside of the repository, so the test folders neither inherit Directory.Build.* files from Tests/ nor share a folder with the test binaries.
    /// MSTest 4.3+ on .NET Core sets TestContext.TestRunDirectory to the output folder of the test project.
    /// </summary>
    private static readonly Lazy<string> TestRoot = new(CreateTestRoot);

    private static readonly string[] RepositoryConfigFiles = ["global.json", "NuGet.Config"];

    #region Public methods

    /// <summary>
    /// Creates a new folder specific to the current test and returns the
    /// full path to the new folder. This method will return the same path
    /// if called multiple times from within the same test.
    /// </summary>
    public static string CreateTestSpecificFolderWithSubPaths(TestContext testContext, params string[] subDirNames)
    {
        var fullPath = CreateTestSpecificFolder(testContext);
        if (subDirNames.Length > 0)
        {
            fullPath = Path.Combine([fullPath, .. subDirNames]);
            Directory.CreateDirectory(fullPath);
        }

        return fullPath;
    }

    /// <summary>
    /// Creates a new text file in the specified directory
    /// </summary>
    /// <param name="substitutionArgs">Optional. Arguments that will be substituted into <param name="content">.</param></param>
    /// <returns>Returns the full path to the created file</returns>
    public static string CreateTextFile(string parentDir, string fileName, string content, params string[] substitutionArgs)
    {
        Directory.CreateDirectory(parentDir);
        var fullPath = Path.Combine(parentDir, fileName);

        var formattedContent = content;
        if (substitutionArgs is not null && substitutionArgs.Length > 0)
        {
            formattedContent = string.Format(System.Globalization.CultureInfo.InvariantCulture, content, substitutionArgs);
        }

        File.WriteAllText(fullPath, formattedContent);
        return fullPath;
    }

    /// <summary>
    /// Deletes a file in the specified directory
    /// </summary>
    public static void DeleteTextFile(string parentDir, string fileName)
    {
        Directory.Exists(parentDir).Should().BeTrue("Test setup error: expecting the parent directory to exist: {0}", parentDir);
        var fullPath = Path.Combine(parentDir, fileName);
        File.Delete(fullPath);

        File.Exists(fullPath).Should().BeFalse("File still exists.");
    }

    /// <summary>
    /// Ensures that the ImportBefore targets exist in a test-specific folder
    /// </summary>
    public static string EnsureImportBeforeTargetsExists(TestContext testContext)
    {
        var filePath = Path.Combine(CreateTestSpecificFolder(testContext), ImportsBeforeFile);
        if (File.Exists(filePath))
        {
            testContext.WriteLine("ImportBefore target file already exists: {0}", filePath);
        }
        else
        {
            testContext.WriteLine("Extracting ImportBefore target file to {0}", filePath);
            CreateTestSpecificFolder(testContext);
            ExtractResourceToFile("TestUtilities.Embedded.SonarQube.Integration.ImportBefore.targets", filePath);
        }
        return filePath;
    }

    /// <summary>
    /// Ensures the analysis targets exist in a test-specific folder
    /// </summary>
    public static string EnsureAnalysisTargetsExists(TestContext testContext)
    {
        var filePath = Path.Combine(CreateTestSpecificFolder(testContext), AnalysisTargetFile);
        if (File.Exists(filePath))
        {
            testContext.WriteLine("Analysis target file already exists: {0}", filePath);
        }
        else
        {
            testContext.WriteLine("Extracting analysis target file to {0}", filePath);
            CreateTestSpecificFolder(testContext);
            ExtractResourceToFile("TestUtilities.Embedded.SonarQube.Integration.targets", filePath);
        }
        return filePath;
    }

    /// <summary>
    /// Ensures the default properties file exists in the specified folder
    /// </summary>
    public static string EnsureDefaultPropertiesFileExists(string targetDir, TestContext testContext)
    {
        var filePath = Path.Combine(targetDir, FilePropertyProvider.DefaultFileName);
        if (File.Exists(filePath))
        {
            testContext.WriteLine("Default properties file already exists: {0}", filePath);
        }
        else
        {
            testContext.WriteLine("Extracting default properties file to {0}", filePath);
            Directory.CreateDirectory(targetDir);
            ExtractResourceToFile("TestUtilities.Embedded.SonarQube.Analysis.xml", filePath);
        }
        return filePath;
    }

    public static string CreateValidEmptyRuleset(string parentDir, string fileNameWithoutExtension) =>
       CreateTextFile(parentDir, fileNameWithoutExtension + ".ruleset",
           """
           <?xml version='1.0' encoding='utf-8'?>
           <RuleSet xmlns:xsd='http://www.w3.org/2001/XMLSchema' xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance' Name='x' Description='x' ToolsVersion='14.0'>
           </RuleSet>
           """);

    /// <summary>
    /// Creates a batch file with the name of the current test
    /// </summary>
    /// <returns>Returns the full file name of the new file</returns>
    public static string WriteExecutableScriptForTest(TestContext context, string content)
    {
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        var fileExtension = isWindows ? ".bat" : ".sh";
        var testPath = CreateTestSpecificFolder(context);
        var fileName = Path.Combine(testPath, context.TestName + fileExtension);
        File.Exists(fileName).Should().BeFalse("Not expecting a script file to already exist: {0}", fileName);
        File.WriteAllText(fileName, content.ToUnixLineEndings());
#if NET

        if (!isWindows)
        {
            File.SetUnixFileMode(fileName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        }
#endif
        return fileName;
    }

    /// <summary>
    /// Creates a project info under the specified analysis root directory
    /// together with the supporting project and content files, along with GUID and additional properties (if specified)
    /// </summary>
    public static string CreateProjectWithFiles(TestContext testContext,
                                                string projectName,
                                                string projectLanguage,
                                                string analysisRootPath,
                                                Guid projectGuid,
                                                bool createContentFiles = true,
                                                AnalysisProperties additionalProperties = null)
    {
        // Create a project with content files in a new subdirectory
        var projectDir = CreateTestSpecificFolderWithSubPaths(testContext, Path.Combine("projects", projectName));
        var projectFilePath = Path.Combine(projectDir, Path.ChangeExtension(projectName, "proj"));
        CreateEmptyFile(projectDir, Path.ChangeExtension(projectName, "proj"));

        // Create a project info file in the correct location under the analysis root
        var contentProjectInfo = CreateProjectInfoInSubDir(
            analysisRootPath,
            projectName,
            projectLanguage,
            projectGuid,
            ProjectType.Product,
            false,
            projectFilePath,
            "UTF-8",
            additionalProperties); // not excluded

        // Create content / managed files if required
        if (createContentFiles)
        {
            var contentFile = CreateEmptyFile(projectDir, "contentFile1.txt");
            var contentFileList = CreateFile(projectDir, "contentList.txt", contentFile);
            AddAnalysisResult(contentProjectInfo, AnalysisResultFileType.FilesToAnalyze, contentFileList);
        }

        return contentProjectInfo;
    }

    /// <summary>
    /// Creates a project info under the specified analysis root directory
    /// together with the supporting project and content files, along with additional properties (if specified)
    /// </summary>
    public static string CreateProjectWithFiles(TestContext testContext, string projectName, string analysisRootPath, bool createContentFiles = true, AnalysisProperties additionalProperties = null) =>
        CreateProjectWithFiles(testContext, projectName, null, analysisRootPath, Guid.NewGuid(), createContentFiles, additionalProperties);

    public static string CreateEmptyFile(string parentDir, string fileName) =>
        CreateFile(parentDir, fileName, string.Empty);

    public static string CreateFile(string parentDir, string fileName, string content)
    {
        Directory.CreateDirectory(parentDir);
        var fullPath = Path.Combine(parentDir, fileName);
        File.WriteAllText(fullPath, content);
        return fullPath;
    }

    /// <summary>
    /// Creates a new project info file in a new subdirectory with the given additional properties.
    /// </summary>
    public static string CreateProjectInfoInSubDir(
        string parentDir,
        string projectName,
        string projectLanguage,
        Guid projectGuid,
        ProjectType projectType,
        bool isExcluded,
        string fullProjectPath,
        string encoding,
        AnalysisProperties additionalProperties = null)
    {
        var newDir = Path.Combine(parentDir, projectName);
        Directory.CreateDirectory(newDir); // ensure the directory exists

        var project = new ProjectInfo()
        {
            FullPath = fullProjectPath,
            ProjectName = projectName,
            ProjectLanguage = projectLanguage,
            ProjectGuid = projectGuid,
            ProjectType = projectType,
            IsExcluded = isExcluded,
            Encoding = encoding
        };

        if (additionalProperties is not null)
        {
            project.AnalysisSettings = additionalProperties;
        }

        var filePath = Path.Combine(newDir, FileConstants.ProjectInfoFileName);
        project.Save(filePath);
        return filePath;
    }

    public static void AddAnalysisResult(string projectInfoFile, AnalysisResultFileType fileType, string location)
    {
        var projectInfo = ProjectInfo.Load(projectInfoFile);
        projectInfo.AddAnalyzerResult(fileType, location);
        projectInfo.Save(projectInfoFile);
    }

    public static void EnsureDefaultPropertiesFileDoesNotExist()
    {
        var defaultPropertiesFilePath = DefaultPropertiesFilePath();
        if (File.Exists(defaultPropertiesFilePath))
        {
            File.Delete(defaultPropertiesFilePath);
        }
    }

    /// <summary>
    /// Returns a OS specific drive root for a path. It returns <c>c:\</c> on Windows and <c>/mnt/c/</c> on Linux/MacOS. It can be used to build OS-independent drive rooted paths.
    /// </summary>
    public static string DriveRoot(string driveLetter = "c") =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? @$"{driveLetter}:\" : @$"/mnt/{driveLetter}/";

    /// <summary>
    /// Deletes the root of the test specific folders. Best effort: a locked file must not fail the test run.
    /// </summary>
    public static void DeleteTestRoot()
    {
        if (TestRoot.IsValueCreated)
        {
            try
            {
                Directory.Delete(TestRoot.Value, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing to do, the folder is in the temp folder.
            }
        }
    }

    #endregion Public methods

    #region Private methods

    private static string CreateTestSpecificFolder(TestContext testContext) =>
        TestDirectoriesMap.GetOrAdd(
            testContext.FullyQualifiedTestClassName + testContext.TestDisplayName,
            x =>
            {
                var uniqueDir = UniqueDirectory.CreateNext(TestRoot.Value);
                File.AppendAllText(Path.Combine(TestRoot.Value, "testmap.txt"), $"{testContext.TestName} : {uniqueDir}{Environment.NewLine}");
                return Path.Combine(TestRoot.Value, uniqueDir);
            });

    private static string CreateTestRoot()
    {
        // The test folders are outside of the repository. Copy the files that configure the SDK and the NuGet restore, so the generated projects build as they would inside of it.
        // global.json also pins the SDK that msbuild.exe resolves from the project folder.
        var repositoryRoot = AncestorsOf(AppContext.BaseDirectory).FirstOrDefault(x => File.Exists(Path.Combine(x.FullName, "global.json")))
            ?? throw new InvalidOperationException($"Test setup failure - could not find global.json in any parent folder of {AppContext.BaseDirectory}.");
        var sources = RepositoryConfigFiles.Select(x => Path.Combine(repositoryRoot.FullName, x)).ToArray();
        foreach (var source in sources)
        {
            File.Exists(source).Should().BeTrue($"the test folders need the repository's {Path.GetFileName(source)}.");
        }
        var root = Path.Combine(ResolveSymbolicLinks(Path.GetTempPath()), "SonarScannerMSBuildTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        foreach (var source in sources)
        {
            File.Copy(source, Path.Combine(root, Path.GetFileName(source)));
        }
        return root;

        static IEnumerable<DirectoryInfo> AncestorsOf(string path)
        {
            for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            {
                yield return directory;
            }
        }
    }

    /// <summary>
    /// On macOS, the temp folder is under /var, which is a symbolic link to /private/var. Directory.GetCurrentDirectory() and child processes report the resolved path,
    /// so the test folders must use it too, otherwise paths computed by the product code do not match the expected test folder paths.
    /// </summary>
    private static string ResolveSymbolicLinks(string path)
    {
#if NET
        var directory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        if (directory.Parent is null)
        {
            return directory.FullName;
        }
        var resolved = new DirectoryInfo(Path.Combine(ResolveSymbolicLinks(directory.Parent.FullName), directory.Name));
        return resolved.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? resolved.FullName;
#else
        return path;    // .NET Framework only runs on Windows, where the temp folder is not a symbolic link.
#endif
    }

    private static void ExtractResourceToFile(string resourceName, string filePath)
    {
        var stream = typeof(TestUtils).Assembly.GetManifestResourceStream(resourceName);
        using (var reader = new StreamReader(stream))
        {
            File.WriteAllText(filePath, reader.ReadToEnd());
        }
    }

    private static string DefaultPropertiesFilePath()
    {
        var defaultPropertiesFilePath = Path.Combine(
            Path.GetDirectoryName(typeof(SonarScanner.MSBuild.Common.AnalysisConfig).Assembly.Location),
            FilePropertyProvider.DefaultFileName);
        return defaultPropertiesFilePath;
    }

    #endregion Private methods
}
