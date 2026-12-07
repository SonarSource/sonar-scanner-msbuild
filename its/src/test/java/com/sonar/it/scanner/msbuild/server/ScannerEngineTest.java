/*
 * SonarScanner for .NET
 * Copyright (C) SonarSource Sàrl
 * mailto:info AT sonarsource DOT com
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
package com.sonar.it.scanner.msbuild.server;

import com.google.gson.Gson;
import com.sonar.it.scanner.msbuild.utils.AnalysisContext;
import com.sonar.it.scanner.msbuild.utils.ContextExtension;
import com.sonar.it.scanner.msbuild.utils.OSPlatform;
import com.sonar.it.scanner.msbuild.utils.ScannerEngineInput;
import com.sonar.it.scanner.msbuild.utils.ScannerEngineInput.ScannerProperty;
import com.sonar.it.scanner.msbuild.utils.TestUtils;
import com.sonar.it.scanner.msbuild.utils.Timeout;
import com.sonar.orchestrator.util.StreamConsumer;
import com.sonar.orchestrator.util.command.Command;
import com.sonar.orchestrator.util.command.CommandExecutor;
import java.io.File;
import java.io.IOException;
import java.io.StringWriter;
import java.nio.file.Files;
import java.nio.file.Paths;
import java.util.Arrays;
import java.util.regex.Pattern;
import java.util.stream.Collectors;
import javax.xml.parsers.DocumentBuilderFactory;
import javax.xml.parsers.ParserConfigurationException;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.extension.ExtendWith;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;
import org.sonarqube.ws.ProjectAnalyses;
import org.sonarqube.ws.client.projectanalyses.SearchRequest;
import org.xml.sax.SAXException;

import static com.sonar.it.scanner.msbuild.server.ServerTests.ORCHESTRATOR;
import static com.sonar.it.scanner.msbuild.utils.SonarAssertions.assertThat;
import static org.assertj.core.api.Assertions.tuple;
import static org.junit.jupiter.api.Assertions.assertTrue;

@ExtendWith({ServerTests.class, ContextExtension.class})
class ScannerEngineTest {

  @Test
  void dumpToFileExportsInputWithoutLaunchingEngine() throws IOException {
    var context = AnalysisContext.forServer("Empty");
    ORCHESTRATOR.getServer().provisionProject(context.projectKey, context.projectKey);
    var exportPath = context.projectDir.resolve("export.json").toAbsolutePath();
    context.begin
      .setProperty("sonar.scanner.internal.dumpToFile", exportPath.toString())
      .setProperty("sonar.scanner.skipJreProvisioning", "true")
      .setProperty("sonar.scanner.proxyPassword", "secret-proxy-password")
      .setProperty("sonar.buildString", "exported value");

    assertThat(context.begin.execute(ORCHESTRATOR).isSuccess()).isTrue();
    assertThat(context.build.execute().isSuccess()).isTrue();
    var endResult = context.end
      .setProperty("sonar.scanner.proxyPassword", "secret-proxy-password")
      .execute(ORCHESTRATOR, false);
    assertThat(endResult.isSuccess()).isTrue();
    // Asserted on the logs, not on the server: report processing is asynchronous, so an empty list of analyses alone would not prove that no report was submitted.
    assertThat(endResult.getLogsLines(x -> x.contains("More about the report processing at"))).isEmpty();

    try (var reader = Files.newBufferedReader(exportPath)) {
      var input = new Gson().fromJson(reader, ScannerEngineInput.class);
      assertThat(input.scannerProperties())
        .extracting(x -> tuple(x.key(), x.value()))
        .contains(tuple("sonar.buildString", "exported value"));
      assertThat(input.scannerProperties())
        .extracting(ScannerProperty::key)
        .doesNotContain("sonar.token", "sonar.login", "sonar.password", "sonar.scanner.proxyPassword");
    }
    assertThat(TestUtils.newWsClient(ORCHESTRATOR).projectAnalyses().search(new SearchRequest().setProject(context.projectKey)).getAnalysesList()).isEmpty();
  }

  @Test
  void dumpToFileFailsWhenExportPathIsUnwritable() {
    var context = AnalysisContext.forServer("Empty");
    ORCHESTRATOR.getServer().provisionProject(context.projectKey, context.projectKey);
    var exportPath = context.projectDir.resolve("missing-dir").resolve("export.json").toAbsolutePath();
    context.begin
      .setProperty("sonar.scanner.internal.dumpToFile", exportPath.toString())
      .setProperty("sonar.scanner.skipJreProvisioning", "true");

    assertThat(context.begin.execute(ORCHESTRATOR).isSuccess()).isTrue();
    assertThat(context.build.execute().isSuccess()).isTrue();
    var endResult = context.end.execute(ORCHESTRATOR, false);
    assertThat(endResult.isSuccess()).isFalse();
    assertThat(endResult.getLogs()).contains("Could not write Scanner Engine Input to '" + exportPath + "'.");
    assertThat(endResult.getLogsLines(x -> x.contains("More about the report processing at"))).isEmpty();
    assertThat(Files.exists(exportPath)).isFalse();
  }

  @Test
  void scannerInput_UTF8() {
    var context = AnalysisContext.forServer(Paths.get("ScannerEngine", "UTF8Filenames_äöü").toString());
    context.begin
      .setProperty("sonar.buildString", "'_äöüß_😊_ソナー") // Round trip a string property with problematic characters from the begin step to the final analysis result on the server
      .setDebugLogs(); // So we can assert filenames with problematic characters in the log output.
    var result = context.runAnalysis();

    assertTrue(result.isSuccess());
    var issues = TestUtils.projectIssues(ORCHESTRATOR, context.projectKey);
    assertThat(issues)
      .filteredOn(x -> x.getRule().equals("csharpsquid:S101"))
      .extracting(x -> tuple(x.getComponent(), x.getRule(), x.getMessage()))
      .containsExactlyInAnyOrder(
        tuple(
          context.projectKey + ":UTF8Filenames/UTF8Filename_äöüß_ソナー_😊.cs",
          "csharpsquid:S101",
          "Rename class 'UTF8Filename_äöüß_ソナー' to match pascal case naming rules, consider using 'Utf8Filenameäöüßソナー'.")
      );
    var analyses = TestUtils.newWsClient(ORCHESTRATOR).projectAnalyses().search(new SearchRequest().setProject(context.projectKey)).getAnalysesList();
    assertThat(analyses)
      .extracting(ProjectAnalyses.Analysis::getBuildString)
      .as("The round-tripped sonar.buildString property must match the input.")
      .containsExactly("'_äöüß_😊_ソナー");
    var logs = result.end().getLogs();
    var matchResults = Pattern.compile("DEBUG: 'UTF8Filenames/(UTF8Filename_.*\\.cs)' indexed with language 'cs'").matcher(logs).results();
    assertThat(matchResults)
      .extracting(x -> x.group(1))
      .hasSize(1)
      .as("Any of these can be found on Windows/Linux/MacOS" +
        "UTF8Filename_����_???_?.cs" +
        "UTF8Filename_����_???_??.cs" +
        "UTF8Filename_????_???_??.cs" +
        "UTF8Filename_äöüß_ソナー_😊.cs")
      .allSatisfy(x -> assertThat(x).matches("UTF8Filename_.{4}_[?|ソ][?|ナ][?|ー]_[?|😊]\\??.cs"));
  }

  @Test
  void javaExe_fromPath() throws ParserConfigurationException, IOException, SAXException {
    // Test if java.exe is found via %PATH% when skipJreProvisioning=true and JAVA_HOME=null
    var context = AnalysisContext.forServer("Empty");
    context.begin
      .setProperty("sonar.scanner.skipJreProvisioning", "false") // Download a JRE we can use in %PATH%
      .execute(ORCHESTRATOR);
    var jreDetails = jreDetailsFromSonarQubeAnalysisConfig(context);
    context.begin
      .setProperty("sonar.scanner.skipJreProvisioning", "true")
      .execute(ORCHESTRATOR); // Re-run the begin step with skipJreProvisioning, so JavaExePath is no longer present in SonarQubeAnalysisConfig.xml
    context.build.execute();
    var result = context.end
      .setEnvironmentVariable("JAVA_HOME", null)
      // %PATH% must be kept, because we run "dotnet.exe". We add the path of the JRE in the beginning, so it is found first.
      .setEnvironmentVariable("PATH", jreDetails.javaExe.getParent() + File.pathSeparator + System.getenv("PATH"))
      .setEnvironmentVariable("Path", null) // Windows: "Path" is the default name, and we need to make sure there is only one PATH
      .execute(ORCHESTRATOR);
    assertThat(result.isSuccess()).isTrue();
    var logs = result.getLogs();
    // https://github.com/SonarSource/sonar-scanner-cli/blob/5.0.2.4997/src/main/java/org/sonarsource/scanner/cli/SystemInfo.java#L62-L74
    assertThat(logs).contains("Java " + jreDetails.version + " " + jreDetails.vendor);
    assertThat(logs)
      .contains("Could not find Java in Analysis Config")
      .contains("'JAVA_HOME' environment variable not set")
      .contains("Could not find Java, falling back to using PATH: java");
    assertThat(TestUtils.scannerEngineInputJson(context))
      .hasAllSecretsRedacted()
      .containsKey("sonar.token");
  }

  @Test
  void javaExe_withCacheDirectory() {
    var context = AnalysisContext.forServer("Empty");
    var sonarHome = ContextExtension.currentTempDir().resolve(".sonar").toAbsolutePath().toString();
    context.begin
      .setProperty("sonar.userHome", sonarHome) // set the download directory for JRE
      .setProperty("sonar.scanner.skipJreProvisioning", "false")
      .setDebugLogs()
      .execute(ORCHESTRATOR);
    var result = context.runAnalysis();
    assertThat(result.isSuccess()).isTrue();
    if (OSPlatform.isWindows()) {
      var logs = result.end().getLogsLines(x -> x.contains("Executing file "));
      assertThat(logs).singleElement().satisfies(x -> assertThat(x).matches(".*\\\\[A-Z0-9]{6}~\\d\\\\.*")); // Find a DOS shortened directory name like \JUD26D~1\
    }
  }

  @Test
  void scannerEngineJarPath_PassedAsAbsolute() throws ParserConfigurationException, IOException, SAXException {
    var context = AnalysisContext.forServer("Empty");
    context.begin
      .setProperty("sonar.scanner.skipJreProvisioning", "false")
      .setProperty("sonar.userHome", "../relative/path/")
      .setDebugLogs();

    context.begin.execute(ORCHESTRATOR);

    assertThat(DocumentBuilderFactory.newInstance().newDocumentBuilder()
      .parse(context.projectDir.resolve(".sonarqube").resolve("conf").resolve("SonarQubeAnalysisConfig.xml").toFile())
      .getDocumentElement().getElementsByTagName("JavaExePath").item(0).getTextContent())
      .startsWithIgnoringCase(context.projectDir.toAbsolutePath().toString());
  }

  private static JreDetails jreDetailsFromSonarQubeAnalysisConfig(AnalysisContext context) throws ParserConfigurationException, IOException, SAXException {
    // Extract provisioned JRE from SonarQubeAnalysisConfig.xml -> <JavaExePath>
    var javaExe = new File(DocumentBuilderFactory.newInstance().newDocumentBuilder()
      .parse(context.projectDir.resolve(".sonarqube").resolve("conf").resolve("SonarQubeAnalysisConfig.xml").toFile())
      .getDocumentElement().getElementsByTagName("JavaExePath").item(0).getTextContent());
    assertThat(javaExe.exists()).isTrue();
    // Extract vendor and version from "jre/java.exe -XshowSettings:properties -version"
    var jreVersion = new StringWriter();
    CommandExecutor.create().execute(
      Command.create(javaExe.getAbsolutePath()).addArguments("-XshowSettings:properties", "-version"), new StreamConsumer.Pipe(jreVersion), Timeout.ONE_MINUTE.miliseconds);
    var jreVersionLines = jreVersion.toString().split("\\r?\\n\\s*");
    var jreVersionProps = Arrays.stream(jreVersionLines).map(elem -> elem.split("="))
      .filter(elem -> elem.length == 2)
      .collect(Collectors.toMap(e -> e[0].trim(), e -> e[1].trim()));
    return new JreDetails(javaExe, jreVersionProps.get("java.version"), jreVersionProps.get("java.vendor"));
  }

  record JreDetails(File javaExe, String version, String vendor) {
  }
}
