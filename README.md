# Codex Agent Monitor

Local execution monitor for Codex CLI and Desktop sessions. The web interface displays session activity and agent timelines.

## Run locally

Install the .NET 10 SDK and run:

```sh
dotnet run --project src/CodexAgentMonitor.Web
```

Open [the local monitor](http://127.0.0.1:5180). The monitor reads session logs from `~/.codex/sessions` or `$CODEX_HOME/sessions`. Open **Simulation**, select a scenario and speed, then choose **Start** to watch its activity without a Codex installation. Use **Pause** and **Resume** to control playback. **Reset** clears the simulation history.

The `Monitor` configuration section supports `AdditionalDirectories`, `DataDirectory`, `Port`, `ReconciliationSeconds`, and `ParserDiagnostics`. For example, set `Monitor__AdditionalDirectories__0` to an absolute directory containing rollout logs. The default indexes are in the platform's local application data directory under `CodexAgentMonitor`.

## Verify

```sh
dotnet build
pwsh tests/CodexAgentMonitor.Tests/bin/Debug/net10.0/playwright.ps1 install chromium
dotnet test
```

Anonymized CLI and Desktop examples are available under `tests/CodexAgentMonitor.Tests/Fixtures`. To run the tests without a browser, use `dotnet test --filter "Category!=Browser"`.

