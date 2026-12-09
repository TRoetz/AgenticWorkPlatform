# Agent Team Demo

This runnable example uses `WorkItemOrchestrator` directly to generate and validate a small .NET task-board project. Its default scripted mode needs the .NET 10 SDK but no model provider, MCP server, API server, or credentials.

## Configure the runtime and provider

The demo reads [`AgentTeamDemo/appsettings.json`](AgentTeamDemo/appsettings.json). By default:

- `runtimeMode: "Scripted"` runs the deterministic offline team.
- `ai.provider: "OpenAI"` selects the OpenAI API when MAF mode is enabled.
- `ai.model` selects the model.
- `ai.timeoutSeconds` (optional, default 600) sets the per-request timeout for the model endpoint; loaded local inference servers can exceed the 100-second client default.
- `ai.apiKeyEnvironmentVariable` names the environment variable holding the API key; the key itself must not go in the JSON file.
- `ai.agentInstructions` contains the Planner, Developer, and QA system instructions.

To run the **MafAgentRuntime** version, edit `runtimeMode` to `"Maf"`, then set the API key and run:

```powershell
$env:OPENAI_API_KEY = "<your-key>"
dotnet run --project Demo/AgentTeamDemo/AgentTeamDemo.csproj --configuration Release
```

The built-in provider factory supports `OpenAI` and `OpenAICompatible`. For an OpenAI-compatible service, set `ai.provider` to `"OpenAICompatible"` and set `ai.endpoint` to its absolute HTTP(S) base URL. The configured API key is sent as a bearer token; services with different authentication require a custom `IChatClient` setup. Azure-native credential flows are not built into this demo.

MAF calls can incur provider charges. The current `MafAgentRuntime` reports token usage but not estimated cost, so apply spending limits at the provider. Generated source is written to the selected output directory; review it before use.

## Run it

From the repository root:

```powershell
dotnet run --project Demo/AgentTeamDemo/AgentTeamDemo.csproj --configuration Release
```

The demo writes the generated project to `Demo/GeneratedTaskBoard`, builds the QA harness and application, and runs the generated checks. If choosing a different output location, pass it as the first argument:

```powershell
dotnet run --project Demo/AgentTeamDemo/AgentTeamDemo.csproj --configuration Release -- C:\Temp\GeneratedTaskBoard
```

The output folder is marked `.agent-team-demo-owned`. Existing non-empty folders without that marker are not overwritten. Re-running into a marked folder regenerates the demo files.

Run the generated interactive task board with:

```powershell
dotnet run --project Demo/GeneratedTaskBoard/TaskBoard/TaskBoard.csproj
```

Commands: `add <title>`, `list`, `done <id>`, and `exit`.

## Agent team

The demo assembles three packages in a dependency-ordered `WorkPlan`:

| Agent | Package | Output |
|---|---|---|
| Planner | `planner` | Agreed scope and command list |
| Developer | `developer` | TaskBoard project and implementation |
| QA | `qa` | Dependency-free behavior-check project |

Each package returns a structured runtime result with a claim and evidence. The orchestrator journals the agent steps, stores package artifacts, checks required deliverables, and returns a manifest. The demo materializes the developer and QA artifacts, builds the generated projects, and runs the QA harness.

If the build or the generated checks fail, the demo feeds the failure output back to the responsible agent (developer or QA) and regenerates that package's files, for up to two repair rounds, before failing the run.

`DemoAgentRuntime` is deterministic scripted behavior, not an LLM. This keeps the default example repeatable and offline. Selecting `runtimeMode: "Maf"` uses the repository's `MafAgentRuntime`, configured with the provider and agent instructions from `appsettings.json`.

The demo grants no tools and its adapter intentionally rejects invocation. It does not write outside the selected generated-project directory.
