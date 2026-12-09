using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentPlatform.AgentRuntime.Abstractions;
using AgentPlatform.AgentRuntime.Maf;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.ToolGateway;
using AgentPlatform.WorkManagement.Domain;
using Microsoft.Extensions.AI;
using OpenAI;

var clock = new SystemClock();
var demoSettings = await DemoSettings.LoadAsync(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
var itemResult = WorkItem.Create(
    new WorkItemDraft(
        TenantId: "demo",
        Title: "Create a simple task board",
        Objective: "Plan, implement, and check a small command-line task board.",
        ExpectedOutcome: "A buildable .NET console project with a small automated check harness.",
        AcceptanceCriteria:
        [
            "The generated project builds.",
            "Tasks can be added, listed, and completed.",
            "The generated checks pass.",
        ],
        RequesterId: "demo-user"),
    clock);
if (!itemResult.IsSuccess)
{
    throw new InvalidOperationException(itemResult.Error!.Message);
}

var item = itemResult.Value!;
var artifacts = new InMemoryArtifactStore();
var registry = new ToolRegistry();
var gateway = new AgentPlatform.ToolGateway.ToolGateway(
    registry,
    new DefaultPolicyDecisionPoint(),
    new NoToolsAdapter(),
    new SideEffectLedger(),
    clock);
IPlatformAgentRuntime runtime = demoSettings.RuntimeMode.ToLowerInvariant() switch
{
    "scripted" => new DemoAgentRuntime(clock),
    "maf" => new MafAgentRuntime(
        CreateChatClient(demoSettings.Ai),
        demoSettings.Ai.Model,
        profile => demoSettings.Ai.AgentInstructions.TryGetValue(profile.Name, out var instructions)
            ? instructions
            : throw new InvalidOperationException($"No AI instructions configured for agent '{profile.Name}'.")),
    _ => throw new InvalidOperationException($"Unsupported RuntimeMode '{demoSettings.RuntimeMode}'. Use Scripted or Maf."),
};
var guardedRuntime = new GuardedAgentRuntime(runtime);
var orchestrator = new WorkItemOrchestrator(
    guardedRuntime,
    gateway,
    artifacts,
    clock,
    new InMemoryDurableJournal(),
    new InMemoryApprovalStore());
var grant = new CapabilityGrant(item.Id, [], Classification.Internal, clock.UtcNow.AddHours(1));
// The budget is shared across all packages in the run; reasoning models spend completion tokens on hidden reasoning.
var budget = new BudgetEnvelope(maxTokens: 40_000, maxCost: 1m, maxToolCalls: 0, maxRetries: 0);
var input = new OrchestrationInput(
    item,
    new WorkPlan(
        [
            new WorkPackage("planner", "Define the smallest useful task-board scope.", "planner"),
            new WorkPackage("developer", "Generate the task-board app from the agreed scope.", "developer", ["planner"]),
            new WorkPackage("qa", "Generate checks for the task-board behavior.", "qa", ["developer"]),
        ],
        maxParallelism: 1),
    grant,
    budget,
    ApproverIds: [],
    RequiredDeliverables: ["planner.json", "developer.json", "qa.json"]);

Console.WriteLine("Running the Planner -> Developer -> QA agent team...");
var result = await orchestrator.RunAsync(input, CancellationToken.None);
Console.WriteLine($"Orchestration: {result.Outcome} - {result.Detail}");
if (result.Outcome != RunOutcome.Completed || result.Manifest is null)
{
    throw new InvalidOperationException("The agent team did not produce an accepted project.");
}

var outputDirectory = args.Length > 0
    ? Path.GetFullPath(args[0])
    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeneratedTaskBoard"));
await WriteGeneratedProjectAsync(result.Manifest, artifacts, outputDirectory);
Console.WriteLine($"Generated project: {outputDirectory}");

await RunAcceptanceWithRepairAsync(outputDirectory, guardedRuntime, item, grant, budget, clock);

Console.WriteLine();
Console.WriteLine("Run the generated task board with:");
Console.WriteLine($"  dotnet run --project \"{Path.Combine(outputDirectory, "TaskBoard", "TaskBoard.csproj")}\"");

static async Task WriteGeneratedProjectAsync(
    DeliverableManifest manifest, IArtifactStore store, string outputDirectory)
{
    const string markerName = ".agent-team-demo-owned";
    if (Directory.Exists(outputDirectory) && Directory.EnumerateFileSystemEntries(outputDirectory).Any() &&
        !File.Exists(Path.Combine(outputDirectory, markerName)))
    {
        throw new IOException($"Refusing to overwrite a non-empty directory without {markerName}: {outputDirectory}");
    }

    if (Directory.Exists(outputDirectory))
    {
        // Demo-owned sandbox: drop stale files from previous runs (old lock files, obj/, bin/).
        Directory.Delete(outputDirectory, recursive: true);
    }

    Directory.CreateDirectory(outputDirectory);
    await File.WriteAllTextAsync(Path.Combine(outputDirectory, markerName), "Generated by AgentTeamDemo.\n", new UTF8Encoding(false));
    // Isolate the generated sandbox from the host repository's Directory.Build.props and central package management.
    await File.WriteAllTextAsync(Path.Combine(outputDirectory, "Directory.Build.props"), "<Project />\n");
    await File.WriteAllTextAsync(Path.Combine(outputDirectory, "Directory.Packages.props"), "<Project />\n");
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

    foreach (var packageId in new[] { "developer", "qa" })
    {
        var deliverable = manifest.Items.Single(x => x.Name == $"{packageId}.json");
        var bytes = await store.GetAsync(deliverable.Artifact, CancellationToken.None)
            ?? throw new InvalidOperationException($"Missing generated artifact {deliverable.Name}.");
        var payload = JsonSerializer.Deserialize<GeneratedFileSet>(bytes, options)
            ?? throw new InvalidOperationException($"Invalid file payload in {deliverable.Name}.");

        await WritePackageFilesAsync(outputDirectory, payload);
    }
}

static async Task WritePackageFilesAsync(string outputDirectory, GeneratedFileSet payload)
{
    foreach (var file in payload.Files)
    {
        var relativePath = file.Path.Replace('\\', '/');
        var segments = relativePath.Split('/');
        if (Path.IsPathRooted(file.Path) || segments.Any(s => s is "" or "." or "..") ||
            segments.Any(s => s.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))))
        {
            throw new InvalidOperationException($"Unsafe generated path: {file.Path}");
        }

        var destination = Path.GetFullPath(Path.Combine(outputDirectory, relativePath));
        if (!destination.StartsWith(outputDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Generated path escapes the output directory: {file.Path}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await File.WriteAllTextAsync(destination, file.Content, new UTF8Encoding(false));
    }
}

static async Task RunAcceptanceWithRepairAsync(
    string outputDirectory,
    IPlatformAgentRuntime runtime,
    WorkItem item,
    CapabilityGrant grant,
    BudgetEnvelope budget,
    SystemClock clock)
{
    const int maxRepairRounds = 2;
    for (var round = 0; ; round++)
    {
        try
        {
            await RunCommandAsync(outputDirectory, "dotnet", "build", "TaskBoard.Checks/TaskBoard.Checks.csproj", "--configuration", "Release", "--nologo");
            await RunCommandAsync(outputDirectory, "dotnet", "run", "--no-build", "--configuration", "Release", "--project", "TaskBoard.Checks/TaskBoard.Checks.csproj");
            return;
        }
        catch (InvalidOperationException failure) when (round < maxRepairRounds)
        {
            var owner = ResponsiblePackage(failure.Message);
            Console.WriteLine();
            Console.WriteLine($"Acceptance failed; asking the {owner} agent to repair (round {round + 1}/{maxRepairRounds})...");
            var repaired = await RepairPackageAsync(runtime, owner, failure.Message, item, grant, budget, clock);
            if (repaired is null)
            {
                throw;
            }

            await WritePackageFilesAsync(outputDirectory, repaired);
        }
    }
}

static string ResponsiblePackage(string failure) =>
    failure.Contains("error CS", StringComparison.Ordinal) && !failure.Contains("TaskBoard.Checks", StringComparison.Ordinal)
        ? "developer"
        : "qa";

static async Task<GeneratedFileSet?> RepairPackageAsync(
    IPlatformAgentRuntime runtime,
    string packageId,
    string failure,
    WorkItem item,
    CapabilityGrant grant,
    BudgetEnvelope budget,
    SystemClock clock)
{
    var result = await runtime.RunAsync(
        new AgentRunRequest(
            Ulid.New(clock.UtcNow),
            $"{packageId}-repair",
            new AgentDefinitionRef(packageId, "1"),
            $"Your previous output failed acceptance. Failure output:{Environment.NewLine}{failure}{Environment.NewLine}" +
            "Regenerate the complete file set, fixing these errors while keeping every other requirement and file identical.",
            [],
            grant,
            budget,
            new CorrelationContext(item.Id.ToString(), null)),
        CancellationToken.None);
    if (result.Status != AgentRunStatus.Succeeded || string.IsNullOrWhiteSpace(result.StructuredOutput))
    {
        Console.WriteLine($"Repair run for {packageId} returned {result.Status}: {result.Summary} {result.Failure}");
        return null;
    }

    try
    {
        return JsonSerializer.Deserialize<GeneratedFileSet>(
            result.StructuredOutput, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
    catch (JsonException ex)
    {
        Console.WriteLine($"Repair output for {packageId} is not a file set: {ex.Message}");
        return null;
    }
}

static async Task RunCommandAsync(string workingDirectory, string fileName, params string[] arguments)
{
    var startInfo = new ProcessStartInfo(fileName)
    {
        WorkingDirectory = workingDirectory,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    foreach (var argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    using var process = Process.Start(startInfo)
        ?? throw new InvalidOperationException($"Could not start {fileName}.");
    var outputTask = process.StandardOutput.ReadToEndAsync();
    var errorTask = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    var output = await outputTask;
    var error = await errorTask;
    if (!string.IsNullOrWhiteSpace(output))
    {
        Console.Write(output);
    }

    if (!string.IsNullOrWhiteSpace(error))
    {
        Console.Error.Write(error);
    }

    if (process.ExitCode != 0)
    {
        throw new InvalidOperationException(
            $"{fileName} exited with code {process.ExitCode}.{Environment.NewLine}{output}{error}");
    }
}

static IChatClient CreateChatClient(AiProviderSettings settings)
{
    var provider = settings.Provider.Trim();
    if (!provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) &&
        !provider.Equals("OpenAICompatible", StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException($"Unsupported AI provider '{settings.Provider}'. Supported providers are OpenAI and OpenAICompatible.");
    }

    if (string.IsNullOrWhiteSpace(settings.Model))
    {
        throw new InvalidOperationException("AI:Model must be configured.");
    }

    if (!EnvironmentVariable.IsValidName(settings.ApiKeyEnvironmentVariable))
    {
        throw new InvalidOperationException("AI:ApiKeyEnvironmentVariable must name an environment variable.");
    }

    var apiKey = Environment.GetEnvironmentVariable(settings.ApiKeyEnvironmentVariable);
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        throw new InvalidOperationException(
            $"Set the '{settings.ApiKeyEnvironmentVariable}' environment variable before selecting RuntimeMode 'Maf'.");
    }

    Uri? endpoint = null;
    if (!string.IsNullOrWhiteSpace(settings.Endpoint) &&
        (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("https" or "http")))
    {
        throw new InvalidOperationException("AI:Endpoint must be an absolute HTTP or HTTPS URL.");
    }

    if (provider.Equals("OpenAICompatible", StringComparison.OrdinalIgnoreCase) && endpoint is null)
    {
        throw new InvalidOperationException("AI:Endpoint is required for the OpenAICompatible provider.");
    }

    var options = new OpenAIClientOptions();
    if (endpoint is not null)
    {
        options.Endpoint = endpoint;
    }

    // Local inference servers under load can exceed the 100s client default; make the request timeout explicit.
    options.NetworkTimeout = TimeSpan.FromSeconds(settings.TimeoutSeconds ?? 600);

    return new OpenAI.Chat.ChatClient(settings.Model, new System.ClientModel.ApiKeyCredential(apiKey), options).AsIChatClient();
}

sealed record GeneratedFileSet(IReadOnlyList<GeneratedFile> Files);
sealed record GeneratedFile(string Path, string Content);

sealed record DemoSettings(string RuntimeMode, AiProviderSettings Ai)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<DemoSettings> LoadAsync(string path)
    {
        var json = await File.ReadAllTextAsync(path);
        return JsonSerializer.Deserialize<DemoSettings>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Could not read demo configuration from {path}.");
    }
}

sealed record AiProviderSettings(
    string Provider,
    string Model,
    string? Endpoint,
    string ApiKeyEnvironmentVariable,
    Dictionary<string, string> AgentInstructions,
    int? TimeoutSeconds = null);

static class EnvironmentVariable
{
    public static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}

sealed class DemoAgentRuntime(IClock clock) : IPlatformAgentRuntime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] Commands = ["add <title>", "list", "done <id>", "exit"];

    public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = request.WorkPackageId switch
        {
            "planner" => JsonSerializer.Serialize(new
            {
                scope = "An in-memory command-line task board.",
                commands = Commands,
            }, JsonOptions),
            "developer" => JsonSerializer.Serialize(new GeneratedFileSet(
            [
                new GeneratedFile("TaskBoard/TaskBoard.csproj", TaskBoardProject),
                new GeneratedFile("TaskBoard/Program.cs", TaskBoardProgram),
                new GeneratedFile("TaskBoard/TaskBoardLogic.cs", TaskBoardLogic),
            ]), JsonOptions),
            "qa" => JsonSerializer.Serialize(new GeneratedFileSet(
            [
                new GeneratedFile("TaskBoard.Checks/TaskBoard.Checks.csproj", ChecksProject),
                new GeneratedFile("TaskBoard.Checks/Program.cs", ChecksProgram),
            ]), JsonOptions),
            _ => throw new InvalidOperationException($"Unknown demo package {request.WorkPackageId}."),
        };

        var evidenceId = $"demo-evidence-{request.WorkPackageId}";
        var evidence = new EvidenceRecord(
            evidenceId,
            EvidenceType.Observation,
            $"demo://agent-team/{request.WorkPackageId}",
            ContentHash.Sha256(output),
            null,
            clock.UtcNow);
        var claim = new Claim(
            $"demo-claim-{request.WorkPackageId}",
            $"The {request.WorkPackageId} agent produced its structured project output.",
            [evidenceId],
            Confidence.Medium,
            Verification.Verified);
        return Task.FromResult(new AgentRunResult(
            AgentRunStatus.Succeeded,
            $"{request.Agent.Name} completed its package.",
            output,
            [claim],
            [evidence],
            [],
            new AgentUsage("scripted-demo", 0, 0, 0, 0m, "NZD")));
    }

    private const string TaskBoardProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
""";

    private const string TaskBoardProgram = """
using TaskBoardApp;

var board = new TaskBoard();
Console.WriteLine("TaskBoard: add <title> | list | done <id> | exit");

while (true)
{
    Console.Write("> ");
    var input = Console.ReadLine();
    if (input is null)
    {
        break;
    }

    var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0)
    {
        continue;
    }

    switch (parts[0].ToLowerInvariant())
    {
        case "add":
            if (parts.Length < 2)
            {
                Console.WriteLine("Usage: add <title>");
                break;
            }
            var added = board.Add(parts[1]);
            Console.WriteLine($"Added #{added.Id}: {added.Title}");
            break;
        case "list":
            foreach (var task in board.List())
            {
                Console.WriteLine($"[{(task.IsComplete ? "x" : " ")}] {task.Id}: {task.Title}");
            }
            break;
        case "done":
            if (parts.Length < 2 || !int.TryParse(parts[1], out var id) || !board.Complete(id))
            {
                Console.WriteLine("Usage: done <existing-id>");
                break;
            }
            Console.WriteLine($"Completed #{id}.");
            break;
        case "exit":
            return;
        default:
            Console.WriteLine("Unknown command.");
            break;
    }
}
""";

    private const string TaskBoardLogic = """
namespace TaskBoardApp;

public sealed record TaskItem(int Id, string Title, bool IsComplete);

public sealed class TaskBoard
{
    private readonly List<TaskItem> _tasks = [];

    public TaskItem Add(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Task title is required.", nameof(title));
        }

        var task = new TaskItem(_tasks.Count + 1, title.Trim(), false);
        _tasks.Add(task);
        return task;
    }

    public IReadOnlyList<TaskItem> List() => _tasks.AsReadOnly();

    public bool Complete(int id)
    {
        var index = _tasks.FindIndex(task => task.Id == id);
        if (index < 0)
        {
            return false;
        }

        _tasks[index] = _tasks[index] with { IsComplete = true };
        return true;
    }
}
""";

    private const string ChecksProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\TaskBoard\TaskBoard.csproj" />
  </ItemGroup>
</Project>
""";

    private const string ChecksProgram = """
using TaskBoardApp;

var board = new TaskBoard();
var first = board.Add("Try the demo");
if (first.Id != 1 || board.List().Count != 1 || first.IsComplete)
{
    throw new InvalidOperationException("Adding and listing a task failed.");
}

if (!board.Complete(first.Id) || !board.List().Single().IsComplete)
{
    throw new InvalidOperationException("Completing a task failed.");
}

if (board.Complete(999))
{
    throw new InvalidOperationException("Completing an unknown task should fail.");
}

Console.WriteLine("All TaskBoard checks passed.");
""";
}

sealed class NoToolsAdapter : IToolAdapter
{
    public Task<string> InvokeAsync(
        string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The demo intentionally has no external tools.");
}
