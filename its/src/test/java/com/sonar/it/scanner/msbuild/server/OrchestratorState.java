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

import com.sonar.it.scanner.msbuild.utils.AnalysisContext;
import com.sonar.it.scanner.msbuild.utils.ContextExtension;
import com.sonar.it.scanner.msbuild.utils.QualityProfile;
import com.sonar.orchestrator.Orchestrator;
import com.sonar.orchestrator.container.Edition;
import com.sonar.orchestrator.locator.FileLocation;
import java.util.UUID;
import org.sonarqube.ws.client.HttpConnector;
import org.sonarqube.ws.client.WsClientFactories;
import org.sonarqube.ws.client.qualityprofiles.SearchRequest;
import org.sonarqube.ws.client.qualityprofiles.SetDefaultRequest;
import org.sonarqube.ws.client.usertokens.GenerateRequest;

import static org.junit.jupiter.api.Assertions.assertTrue;

public class OrchestratorState {

  private final Orchestrator orchestrator;
  private volatile int usageCount;
  // Never reset, a failed startup should not be retried by the next test class. Only accessed under the lock.
  private Throwable startupFailure;
  private String token;

  public OrchestratorState(Orchestrator orchestrator) {
    this.orchestrator = orchestrator;
  }

  public void startOnce() {
    synchronized (OrchestratorState.class) {
      usageCount += 1;
      // Fail fast without restarting the server, and propagate the original failure to every caller
      if (startupFailure != null) {
        throw new IllegalStateException("Previous OrchestratorState startup failed", startupFailure);
      } else if (usageCount == 1) {
        // Warmup failures are AssertionFailedError, hence AssertionError
        try {
          start();
        } catch (RuntimeException | AssertionError e) {
          startupFailure = e;
          throw e;
        }
      }
    }
  }

  public void stopOnce() {
    synchronized (OrchestratorState.class) {
      usageCount -= 1;
      if (usageCount == 0) {
        orchestrator.stop();
      }
    }
  }

  private void start() {
    orchestrator.start();
    var server = orchestrator.getServer();
    for (var profile : QualityProfile.allProfiles()) {
      server.restoreProfile(FileLocation.of(String.format("qualityProfiles/%s.xml", profile)));
    }
    var wsClient = WsClientFactories.getDefault().newClient(HttpConnector.newBuilder().url(server.getUrl()).credentials("admin", "admin").build());
    // Sonar way comperhansive is available after 2026.1 LTA, somewhere from 2026.4.1+
    if (server.getEdition() == Edition.COMMUNITY || server.version().isGreaterThan(2026, 1)) {
      for (var profile : wsClient.qualityprofiles().search(new SearchRequest()).getProfilesList()) {
        if (profile.getName().equals("Sonar way comprehensive")) {
          wsClient.qualityprofiles().setDefault(new SetDefaultRequest().setLanguage(profile.getLanguage()).setQualityProfile(profile.getName()));
        }
      }
    }
    token = wsClient
      .userTokens()
      .generate(new GenerateRequest().setName("ITs-" + UUID.randomUUID()))
      .getToken();
    // To avoid a race condition in scanner file cache mechanism we analyze single project before any test to populate the cache
    analyzeEmptyProject();
  }

  public String token() {
    if (token == null) {
      throw new RuntimeException("OrchestratorState was not started and token is not available yet.");
    }
    return token;
  }

  private void analyzeEmptyProject() {
    ContextExtension.init("OrchestratorState.Startup." + Thread.currentThread().getName());
    try {
      var result = AnalysisContext.forServer("Empty").runAnalysis();
      assertTrue(result.begin().isSuccess(), "Orchestrator warmup failed - begin step");
      assertTrue(result.build().isSuccess(), "Orchestrator warmup failed - build");
      assertTrue(result.end().isSuccess(), "Orchestrator warmup failed - end step");
      assertTrue(false, "DO NOT MERGE: forced warmup failure to validate SCAN4NET-1947");
    } catch (RuntimeException | AssertionError e) {
      cleanupAfterFailure(e);
      throw e;
    }
    ContextExtension.cleanup();
  }

  // A cleanup failure must not replace the warmup failure, which is the one reported to every test class
  private static void cleanupAfterFailure(Throwable failure) {
    try {
      ContextExtension.cleanup();
    } catch (RuntimeException e) {
      failure.addSuppressed(e);
    }
  }
}
