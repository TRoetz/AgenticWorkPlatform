using System.Text.Json;
using System.Text.Json.Serialization;
using AgentPlatform.ControlPlane.Api.AgentCatalog;
using AgentPlatform.ControlPlane.Api.Auth;
using AgentPlatform.ControlPlane.Api.Admin;
using AgentPlatform.ControlPlane.Api.Planning;
using AgentPlatform.AgentRuntime.Maf;
using AgentPlatform.Integrations.Mcp;
using AgentPlatform.AgentRuntime.Abstractions;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.ToolGateway;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;
using AgentPlatform.WorkManagement.Infrastructure;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
builder.Services.AddSingleton<IClock, SystemClock>();
var platformDataDir = builder.Configuration["Platform:DataDirectory"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "App_Data", "platform");
builder.Services.AddSingleton<IDurableJournal>(new FileDurableJournal(Path.Combine(platformDataDir, "journal")));
builder.Services.AddSingleton<IApprovalStore>(new FileApprovalStore(Path.Combine(platformDataDir, "approvals")));
builder.Services.AddSingleton<IArtifactStore>(new FileArtifactStore(Path.Combine(platformDataDir, "artifacts")));
var agentCatalog = new AgentCatalogStore(platformDataDir);
builder.Services.AddSingleton(agentCatalog);
// Out-of-box personas ship with the app (AgentCatalog/agent-catalog.defaults.json, copied to
// the output directory): a fresh install or wiped data directory starts with the full persona
// set instead of an empty catalog. Live entries always win over the bundled defaults.
agentCatalog.SeedFromDefault(Path.Combine(AppContext.BaseDirectory, "AgentCatalog", "agent-catalog.defaults.json"));
// Ai:AgentInstructions seeds the catalog for keys it does not define yet, so config-
// defined personas are listable and editable through the agents API. The catalog is
// the live store — crew syncs its roles into it — config is only the bootstrap.
agentCatalog.SeedFromConfig(builder.Configuration.GetSection("Ai:AgentInstructions")
    .GetChildren().Select(child => new KeyValuePair<string, string>(child.Key, child.Value ?? string.Empty)));
// Playbook MCP server: when the genericised standards package is present, its read-only tools are
// registered for governed use and served through a lazily connected stdio MCP adapter.
var toolRegistry = new ToolRegistry();
var playbookRoot = PlaybookWiring.ResolveRoot(builder.Configuration);
var playbookServerDll = Path.Combine(AppContext.BaseDirectory, "AgentPlatform.Integrations.PlaybookMcp.dll");
var playbookAvailable = playbookRoot is not null && File.Exists(playbookServerDll);
if (playbookAvailable)
{
    foreach (var spec in PlaybookWiring.Catalog)
    {
        toolRegistry.Register(new ToolRegistration(spec.Name, ToolClass.ReadInternal, PlaybookWiring.ServerId, ToolReviewState.Approved, Idempotent: true));
    }
}

builder.Services.AddSingleton(toolRegistry);
builder.Services.AddSingleton(new PlaybookPackage(playbookRoot));
builder.Services.AddSingleton<IPolicyDecisionPoint, DefaultPolicyDecisionPoint>();
builder.Services.AddSingleton<AgentPlatform.ToolGateway.ISideEffectLedger>(
    new AgentPlatform.ToolGateway.FileSideEffectLedger(Path.Combine(platformDataDir, "side-effects")));
builder.Services.AddSingleton<IToolAdapter>(sp => playbookAvailable
    ? new LazyMcpToolAdapter("playbook", "dotnet", [playbookServerDll, "--root", playbookRoot!], sp.GetRequiredService<ILoggerFactory>().CreateLogger<LazyMcpToolAdapter>())
    : new UnconfiguredToolAdapter());
builder.Services.AddSingleton<AgentPlatform.ToolGateway.ToolGateway>();
builder.Services.AddSingleton<OrchestrationExecutionCoordinator>();
builder.Services.AddSingleton<OrchestrationRunStore>();
builder.Services.AddSingleton(sp => new AutopilotService(platformDataDir, builder.Configuration.GetValue<bool>("Autopilot:Enabled")));
builder.Services.AddSingleton<IAutopilotPolicy>(sp => sp.GetRequiredService<AutopilotService>());
builder.Services.AddSingleton(new GoalStore(platformDataDir));
builder.Services.AddSingleton<GoalDriver>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GoalDriver>());
var aiEndpoint = builder.Configuration["Ai:Endpoint"];
var wantFakeRuntime = builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Orchestration:EnableFakeRuntime");
if (wantFakeRuntime)
{
    builder.Services.AddSingleton<IPlatformAgentRuntime, FakeAgentRuntime>();
}
else if (!string.IsNullOrWhiteSpace(aiEndpoint))
{
    builder.Services.AddSingleton<IPlatformAgentRuntime>(sp => CreateMafRuntime(builder.Configuration, sp.GetRequiredService<AgentCatalogStore>(), sp.GetRequiredService<AiConnectionStore>(), sp.GetRequiredService<AgentPlatform.ToolGateway.ToolGateway>(), playbookAvailable));
}

var persistenceProvider = builder.Configuration["Persistence:Provider"] ?? "InMemory";
if (string.Equals(persistenceProvider, "Sqlite", StringComparison.OrdinalIgnoreCase))
{
    var connectionString = builder.Configuration.GetConnectionString("Platform") ?? "Data Source=agent-platform.db";
    builder.Services.AddDbContext<PlatformDbContext>(options => options.UseSqlite(connectionString));
    builder.Services.AddScoped<IWorkItemRepository, EfWorkItemRepository>();
    builder.Services.AddScoped<IProjectRepository, EfProjectRepository>();
}
else if (string.Equals(persistenceProvider, "SqlServer", StringComparison.OrdinalIgnoreCase))
{
    var connectionString = builder.Configuration.GetConnectionString("Platform");
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException("ConnectionStrings:Platform is required when Persistence:Provider is SqlServer.");
    }

    builder.Services.AddDbContext<PlatformDbContext>(options => options.UseSqlServer(connectionString));
    builder.Services.AddScoped<IWorkItemRepository, EfWorkItemRepository>();
    builder.Services.AddScoped<IProjectRepository, EfProjectRepository>();
}
else if (string.Equals(persistenceProvider, "InMemory", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IWorkItemRepository, InMemoryWorkItemRepository>();
    builder.Services.AddSingleton<IProjectRepository, InMemoryProjectRepository>();
}
else
{
    throw new InvalidOperationException($"Unsupported Persistence:Provider '{persistenceProvider}'.");
}

builder.Services.AddScoped<WorkItemService>();
builder.Services.AddScoped<ProjectService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient("stepflow");

// MCP server (streamable HTTP at /mcp) exposing the project tools in McpTools/ProjectTools.cs.
builder.Services.AddMcpServer()
    .WithToolsFromAssembly(typeof(Program).Assembly, new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        // Microsoft.Extensions.AI's tool factory marks the options read-only; reflection-based resolution must be explicit.
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        // Tool args mirror REST bodies, which use enum names ("Low"); the converter also still accepts ordinals.
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    })
    .WithHttpTransport();

// Platform edition (Administration page): standalone or crewConnected. A stored edition.json wins
// over appsettings for the Windshift bridge so the portal can switch editions without a redeploy;
// the bridge is only pre-enabled when the stored connection is complete (URL + set token variable),
// otherwise startup keeps whatever Identity:Mode the configuration declares.
var editionStore = new EditionStore(platformDataDir, new EditionSettings(
    EditionSettings.StandaloneEdition,
    new EditionWindshiftSettings(
        EditionStore.BlankToNull(builder.Configuration["Identity:Windshift:BaseUrl"]),
        "WINDSHIFT_SERVICE_TOKEN",
        builder.Configuration["Identity:Windshift:TenantId"] is { Length: > 0 } editionTenant ? editionTenant : "default"),
    new EditionCrewSettings(null, null, "CREW_API_KEY")));
builder.Services.AddSingleton(editionStore);
// Standalone identity store and session signing key (both inert in crewConnected mode, where
// Windshift owns users, groups, and credentials).
var identityStore = new LocalIdentityStore(platformDataDir);
builder.Services.AddSingleton(identityStore);
builder.Services.AddSingleton(new SessionTokens(platformDataDir));
var storedEdition = editionStore.Get();
if (storedEdition.IsCrewConnected && !string.IsNullOrWhiteSpace(storedEdition.Windshift.BaseUrl))
{
    var storedWindshiftToken = Environment.GetEnvironmentVariable(storedEdition.Windshift.ServiceTokenEnvironmentVariable);
    if (!string.IsNullOrWhiteSpace(storedWindshiftToken))
    {
        builder.Configuration["Identity:Mode"] = "windshift";
        builder.Configuration["Identity:Windshift:BaseUrl"] = storedEdition.Windshift.BaseUrl;
        builder.Configuration["Identity:Windshift:ServiceToken"] = storedWindshiftToken;
        builder.Configuration["Identity:Windshift:TenantId"] = storedEdition.Windshift.TenantId;
    }
}
// Windshift identity bridge (IDENTITY-AND-AUTHORIZATION.md §3.2, ADR-0005). Standalone mode
// leaves these registrations inert: the middleware no-ops unless Identity:Mode is 'windshift'.
builder.Services.Configure<WindshiftOptions>(builder.Configuration.GetSection(WindshiftOptions.SectionName));
var windshiftOptions = builder.Configuration.GetSection(WindshiftOptions.SectionName).Get<WindshiftOptions>();
if (windshiftOptions?.IsWindshift == true &&
    (string.IsNullOrWhiteSpace(windshiftOptions.Windshift.BaseUrl) || string.IsNullOrWhiteSpace(windshiftOptions.Windshift.ServiceToken)))
{
    throw new InvalidOperationException("Identity:Windshift:BaseUrl and Identity:Windshift:ServiceToken are required when Identity:Mode is 'windshift'.");
}
builder.Services.AddHttpClient("windshift");
builder.Services.AddSingleton<WindshiftIdentityResolver>();
builder.Services.AddHttpClient("windshift-pages");
builder.Services.AddSingleton<AgentPlatform.ControlPlane.Api.DesignDocs.WindshiftPagesClient>();
builder.Services.AddSingleton<AgentPlatform.ControlPlane.Api.DesignDocs.DesignDocMaterializer>();

// Planning discovery loop (PLANNING-CONTRACT.md): file-backed sessions under the platform data
// directory. The facilitator runtime is the scripted one unless a live Ai:Endpoint and a real
// (non-fake) runtime are configured — Development and tests always get deterministic proposals.
builder.Services.AddSingleton(new PlanningSessionStore(Path.Combine(platformDataDir, "planning")));
// Platform-wide default AI connection (Administration page); per-agent overrides live in the catalog.
// The models file (stored setting, else Ai:ModelsFile, else %USERPROFILE%\.omp\agent\models.yml) lets
// agents name a registry model and inherit that provider's endpoint and key.
var aiModelsFile = new AiModelsFileStore(builder.Configuration);
builder.Services.AddSingleton(aiModelsFile);
var aiConnectionStore = new AiConnectionStore(platformDataDir, new AiConnectionSettings(
    builder.Configuration["Ai:Endpoint"],
    builder.Configuration["Ai:Model"],
    builder.Configuration["Ai:ApiKeyEnvironmentVariable"] ?? "OPENAI_API_KEY",
    builder.Configuration["Ai:ApiKey"],
    builder.Configuration["Ai:ModelsFile"],
    builder.Configuration.GetValue("Ai:TimeoutSeconds", 600)), aiModelsFile);
builder.Services.AddSingleton(aiConnectionStore);
// A path saved through Administration wins over appsettings from the first request.
aiModelsFile.Reload(aiConnectionStore.Get().ModelsFile);
builder.Services.AddSingleton<IDiscoveryRuntime>(sp => CreateDiscoveryRuntime(builder.Configuration, wantFakeRuntime, aiEndpoint, sp));
builder.Services.AddSingleton<EditionPlanningProjectSource>();
builder.Services.AddSingleton<PlanningSessionService>();

// Workload Authorization Grant (WAG-CONTRACT): with Identity:WorkloadAuthzGrant:Enabled the
// platform signs WAG assertions for its agent workloads and exchanges them for scoped
// Windshift access tokens on workload-initiated calls, instead of the shared service PAT.
builder.Services.Configure<WorkloadAuthzGrantOptions>(builder.Configuration.GetSection(WorkloadAuthzGrantOptions.SectionName));
builder.Services.AddSingleton(sp => new WorkloadIdentityProvider(Path.Combine(builder.Environment.ContentRootPath, "App_Data")));
builder.Services.AddHttpClient("windshift-wag");
builder.Services.AddSingleton<WagTokenBroker>();

var entraEnabled = builder.Configuration.GetValue<bool>("Auth:Entra:Enabled");
if (entraEnabled)
{
    var authority = builder.Configuration["Auth:Entra:Authority"];
    var audience = builder.Configuration["Auth:Entra:Audience"];
    if (string.IsNullOrWhiteSpace(authority) || string.IsNullOrWhiteSpace(audience))
    {
        throw new InvalidOperationException("Auth:Entra:Authority and Auth:Entra:Audience are required when Entra authentication is enabled.");
    }

    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.Authority = authority;
            options.Audience = audience;
            options.MapInboundClaims = false;
        });
}
else
{
    builder.Services.AddAuthentication();
}

builder.Services.AddAuthorization();
builder.Services.AddSingleton(sp => new PlatformFeatureStore(platformDataDir, sp.GetRequiredService<IArtifactStore>()));
builder.Services.AddSingleton<AgentPlatform.Evidence.Domain.IEvidenceSink>(sp => sp.GetRequiredService<PlatformFeatureStore>());
var openTelemetry = builder.Services.AddOpenTelemetry();
openTelemetry.WithTracing(tracing =>
{
    tracing.AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddSource(Telemetry.SourceName);
    if (builder.Configuration.GetValue<bool>("OpenTelemetry:Otlp:Enabled"))
    {
        tracing.AddOtlpExporter(options => ConfigureOtlp(options, builder.Configuration));
    }

    var connectionString = builder.Configuration["OpenTelemetry:AzureMonitor:ConnectionString"];
    if (!string.IsNullOrWhiteSpace(connectionString))
    {
        tracing.AddAzureMonitorTraceExporter(options => options.ConnectionString = connectionString);
    }
});
openTelemetry.WithMetrics(metrics =>
{
    metrics.AddMeter(Telemetry.MeterName);
    if (builder.Configuration.GetValue<bool>("OpenTelemetry:Otlp:Enabled"))
    {
        metrics.AddOtlpExporter(options => ConfigureOtlp(options, builder.Configuration));
    }

    var connectionString = builder.Configuration["OpenTelemetry:AzureMonitor:ConnectionString"];
    if (!string.IsNullOrWhiteSpace(connectionString))
    {
        metrics.AddAzureMonitorMetricExporter(options => options.ConnectionString = connectionString);
    }
});
openTelemetry.WithLogging(logging =>
{
    if (builder.Configuration.GetValue<bool>("OpenTelemetry:Otlp:Enabled"))
    {
        logging.AddOtlpExporter(options => ConfigureOtlp(options, builder.Configuration));
    }

    var connectionString = builder.Configuration["OpenTelemetry:AzureMonitor:ConnectionString"];
    if (!string.IsNullOrWhiteSpace(connectionString))
    {
        logging.AddAzureMonitorLogExporter(options => options.ConnectionString = connectionString);
    }
});

var app = builder.Build();

if (identityStore.SeedAdminPassword is { } seedAdminPassword)
{
    StartupLog.LogSeededAdminPassword(app.Logger, seedAdminPassword);
}

if (aiModelsFile.Providers.Count > 0)
{
    StartupLog.LogModelsFileLoaded(app.Logger, aiModelsFile.Providers.Count, aiModelsFile.Path);
}
else if (aiModelsFile.LoadError is not null)
{
    StartupLog.LogModelsFileUnusable(app.Logger, aiModelsFile.Path, aiModelsFile.LoadError);
}

// Generate (or load) the WiP signing key at startup regardless of the WAG flag so provisioning
// can register this platform against its public JWK set (contract §2).
app.Services.GetRequiredService<WorkloadIdentityProvider>();
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = exception => exception is BadHttpRequestException ? StatusCodes.Status400BadRequest : StatusCodes.Status500InternalServerError,
});
// Standalone session bearer tokens become the request principal before the Windshift bridge runs.
app.UseSessionAuthentication();
app.UseAuthentication();
app.UseAuthorization();
app.UseWindshiftAuthentication();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'";
    await next();
});
// SPA client routes: rewrite unknown non-API GET paths to the app root so deep links
// survive refresh; static files then serve index.html. API paths are untouched, so
// unknown /api routes stay 404. (An endpoint MapFallback was rejected here: with a
// fallback endpoint registered the router stopped matching POST /work-items/{id}/cancel.)
app.Use(async (context, next) =>
{
    if (context.Request.Method is "GET" or "HEAD" && !context.Request.Path.StartsWithSegments("/api"))
    {
        var relative = context.Request.Path.Value?.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        var known = !string.IsNullOrEmpty(relative)
            && File.Exists(Path.Combine(app.Environment.WebRootPath ?? "wwwroot", relative));
        if (!known)
        {
            context.Request.Path = "/";
        }
    }

    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapOpenApi();
app.MapMcp("/mcp");

if (app.Configuration.GetValue<bool>("Persistence:EnsureCreated") &&
    !string.Equals(persistenceProvider, "InMemory", StringComparison.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Database.EnsureCreatedAsync();
}

var api = app.MapGroup("/api/v1");
api.MapPost("/work-items", (CreateWorkItemRequest body, HttpContext http, WorkItemService svc, CancellationToken ct) =>
    WorkItemEndpoints.CreateAsync(body, http, svc, ct));

api.MapGet("/work-items", (string? tenantId, HttpContext http, WorkItemService svc, CancellationToken ct) =>
    WorkItemEndpoints.ListAsync(tenantId, http, svc, ct));

api.MapPatch("/work-items/{id}/project", (string id, AttachProjectRequest body, HttpContext http, WorkItemService svc, ProjectService projects, CancellationToken ct) =>
    WorkItemEndpoints.AttachProjectAsync(id, body, http, svc, projects, ct));

api.MapGet("/work-items/{id}", (string id, HttpContext http, WorkItemService svc, CancellationToken ct) =>
    WorkItemEndpoints.GetAsync(id, http, svc, ct));

api.MapGet("/work-items/{id}/timeline", (string id, HttpContext http, WorkItemService svc, CancellationToken ct) =>
    WorkItemEndpoints.TimelineAsync(id, http, svc, ct));

api.MapPost("/work-items/{id}/submit", (string id, HttpContext http, WorkItemService svc, CancellationToken ct) =>
    WorkItemEndpoints.SubmitAsync(id, http, svc, ct));

api.MapPost("/work-items/{id}/cancel", (string id, [FromBody] CancelRequest? body, HttpContext http, WorkItemService svc, CancellationToken ct) =>
    WorkItemEndpoints.CancelAsync(id, body, http, svc, ct));

api.MapPost("/work-items/{id}/resubmit", (string id, HttpContext http, WorkItemService svc, CancellationToken ct) =>
    WorkItemEndpoints.ResubmitAsync(id, http, svc, ct));

api.MapGet("/autopilot", (HttpContext http, AutopilotService autopilot) =>
    PlatformEndpoints.GetAutopilot(http, autopilot));

api.MapPut("/autopilot", (AutopilotToggle body, HttpContext http, AutopilotService autopilot) =>
    PlatformEndpoints.SetAutopilot(body, http, autopilot));

api.MapGet("/agents/definitions", (HttpContext http, AgentCatalogStore store) =>
    AgentEndpoints.ListAsync(http, store));

api.MapPut("/agents/definitions/{key}", (string key, AgentCatalogUpsertRequest body, HttpContext http, AgentCatalogStore store) =>
    AgentEndpoints.UpsertAsync(key, body, http, store));

api.MapDelete("/agents/definitions/{key}", (string key, HttpContext http, AgentCatalogStore store) =>
    AgentEndpoints.DeleteAsync(key, http, store));

/// <summary>
/// Builds the MAF runtime. The platform default connection comes from <see cref="AiConnectionStore"/>
/// (Administration-managed, bootstrapped from appsettings); each agent may override endpoint, model
/// and key variable through its catalog entry. The shared client is built lazily so a missing API
/// key fails per-run with a clear error instead of at startup, and per-agent overrides get their own
/// cached clients.
/// </summary>
static IPlatformAgentRuntime CreateMafRuntime(IConfiguration configuration, AgentCatalogStore catalog, AiConnectionStore connections, ToolGateway gateway, bool playbookTools)
{
    var ai = configuration.GetSection("Ai");
    var instructions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var child in ai.GetSection("AgentInstructions").GetChildren())
    {
        instructions[child.Key] = child.Value ?? string.Empty;
    }

    // Catalog (crew-synced / API-managed) wins over the static config value; config
    // remains the fallback for catalogs that were never seeded.
    RunToolFactory? tools = playbookTools ? session => PlaybookWiring.CreateAgentTools(gateway, session) : null;

    var timeoutSeconds = connections.Get().TimeoutSeconds;
    var clients = new System.Collections.Concurrent.ConcurrentDictionary<string, IChatClient>();
    IChatClient ClientFor(string endpoint, string model, string? apiKey, string keyVariable)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                $"No API key for the live AI endpoint: set the platform default connection's apiKey (Administration > AI connection), set the '{keyVariable}' environment variable, or use a model whose models-file provider carries a key.");
        }

        // The key is part of the cache identity so an updated key (PUT ai-connection) takes effect without a restart.
        return clients.GetOrAdd($"{endpoint}|{model}|{apiKey}", _ =>
        {
            var options = new OpenAI.OpenAIClientOptions
            {
                Endpoint = new Uri(endpoint),
                // Local inference servers under load can exceed the 100s client default; make the request timeout explicit.
                NetworkTimeout = TimeSpan.FromSeconds(timeoutSeconds),
            };
            return new OpenAI.Chat.ChatClient(model, new System.ClientModel.ApiKeyCredential(apiKey), options).AsIChatClient();
        });
    }

    // Per-agent connection resolution: catalog override fields win over the platform default; a model
    // matched in the models file pins its provider endpoint and fills key gaps.
    IChatClient? ResolveChat(AgentDefinitionRef definition)
    {
        var effective = connections.ResolveFor(catalog.Get(definition.Name));
        if (string.IsNullOrWhiteSpace(effective.Endpoint) || string.IsNullOrWhiteSpace(effective.Model))
        {
            return null;
        }

        return ClientFor(effective.Endpoint, effective.Model, effective.ApiKey, effective.ApiKeyEnvironmentVariable);
    }

    string? ResolveModel(AgentDefinitionRef definition)
    {
        var effective = connections.ResolveFor(catalog.Get(definition.Name));
        return string.IsNullOrWhiteSpace(effective.Model) ? null : effective.Model;
    }

    var fallbackEffective = connections.ResolveFor(null);
    var fallbackEndpoint = fallbackEffective.Endpoint ?? configuration["Ai:Endpoint"];
    var fallbackModel = fallbackEffective.Model ?? ai["Model"] ?? throw new InvalidOperationException("Ai:Model must be configured when Ai:Endpoint is set.");
    IChatClient fallbackChat;
    if (string.IsNullOrWhiteSpace(fallbackEndpoint))
    {
        fallbackChat = new MissingKeyChatClient(fallbackEffective.ApiKeyEnvironmentVariable);
    }
    else
    {
        try
        {
            fallbackChat = ClientFor(fallbackEndpoint, fallbackModel, fallbackEffective.ApiKey, fallbackEffective.ApiKeyEnvironmentVariable);
        }
        catch (InvalidOperationException)
        {
            // Missing key for the platform default: agents with their own complete connection still run;
            // the rest fail per-run with the same clear error.
            fallbackChat = new MissingKeyChatClient(fallbackEffective.ApiKeyEnvironmentVariable);
        }
    }

    return new AgentPlatform.AgentRuntime.Maf.MafAgentRuntime(
        fallbackChat, fallbackModel,
        definition => BuildSystemPrompt(catalog, instructions, definition.Name, playbookTools),
        tools, ResolveChat, ResolveModel);
}

/// <summary>Catalog/config persona prompt, plus the playbook-volume grounding directive when the persona is assigned volumes and the tools are live.</summary>
static string BuildSystemPrompt(AgentCatalogStore catalog, IReadOnlyDictionary<string, string> instructions, string profile, bool playbookTools)
{
    var entry = catalog.Get(profile);
    var prompt = entry?.SystemPrompt ?? instructions.GetValueOrDefault(profile, string.Empty);
    if (playbookTools && entry?.PlaybookVolumes is { Count: > 0 })
    {
        prompt += $"\n\nAssigned playbook volumes: {string.Join("; ", entry.PlaybookVolumes)}.\nGround your work in these volumes with the playbook tools: playbook.list_volumes to orient, playbook.search to locate, then playbook.get_section or playbook.get_file; cite the exact file path and section number you relied on.";
    }

    return prompt;
}

static IDiscoveryRuntime CreateDiscoveryRuntime(IConfiguration configuration, bool fakeRuntime, string? aiEndpoint, IServiceProvider services)
{
    var forced = string.Equals(configuration["Planning:Runtime"], "scripted", StringComparison.OrdinalIgnoreCase);
    if (forced || fakeRuntime)
    {
        return new ScriptedDiscoveryRuntime();
    }

    // The facilitator uses the platform default connection (Administration-managed, bootstrapped
    // from appsettings); a missing endpoint or key falls back to the scripted runtime so the
    // portal stays usable offline instead of failing every planning request.
    var connections = services.GetRequiredService<AiConnectionStore>();
    var effective = connections.ResolveFor(null);
    if (string.IsNullOrWhiteSpace(effective.Endpoint) || !effective.KeyConfigured)
    {
        return new ScriptedDiscoveryRuntime();
    }

    var model = effective.Model ?? throw new InvalidOperationException("Ai:Model must be configured when Ai:Endpoint is set.");
    var options = new OpenAI.OpenAIClientOptions
    {
        Endpoint = new Uri(effective.Endpoint),
        // Local inference servers under load can exceed the 100s client default; make the request timeout explicit.
        NetworkTimeout = TimeSpan.FromSeconds(connections.Get().TimeoutSeconds),
    };
    var chat = new OpenAI.Chat.ChatClient(model, new System.ClientModel.ApiKeyCredential(effective.ApiKey!), options).AsIChatClient();

    // Catalog (crew-synced / API-managed) wins over the static config value; config
    // remains the fallback for catalogs that were never seeded.
    var persona = services.GetRequiredService<AgentCatalogStore>().InstructionsFor("solution-architect")
        ?? configuration["Ai:AgentInstructions:solution-architect"]
        ?? string.Empty;
    var visionEnabled = !string.Equals(configuration["Planning:Vision"], "off", StringComparison.OrdinalIgnoreCase);
    return new MafDiscoveryRuntime(chat, model, persona, services.GetRequiredService<PlanningSessionStore>(), services.GetRequiredService<ILogger<MafDiscoveryRuntime>>(), visionEnabled);
}

PlatformEndpoints.Map(api);
AdminEndpoints.Map(api);
AuthEndpoints.Map(api);
PlaybookEndpoints.Map(api);
OrchestrationEndpoints.Map(api);
ProjectOrchestrationEndpoints.Map(api);
ProjectEndpoints.Map(api);
GoalsEndpoints.Map(api);
PlanningEndpoints.Map(api);
StepFlowProxyEndpoints.Map(app);
await app.RunAsync();

static void ConfigureOtlp(OpenTelemetry.Exporter.OtlpExporterOptions options, IConfiguration configuration)
{
    var endpoint = configuration["OpenTelemetry:Otlp:Endpoint"];
    if (!string.IsNullOrWhiteSpace(endpoint))
    {
        options.Endpoint = new Uri(endpoint);
    }
}

/// <summary>Exposed for WebApplicationFactory-based tests.</summary>
public partial class Program
{
}
/// <summary>Placeholder client used when the platform default key is absent; surfaces the misconfiguration per run.</summary>
sealed class MissingKeyChatClient(string keyVariable) : IChatClient
{
    private InvalidOperationException Misconfigured() =>
        new($"Set an API key to use the live AI endpoint: the platform default connection's apiKey (Administration > AI connection), the '{keyVariable}' environment variable, or a model from the models file (Ai:ModelsFile).");

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw Misconfigured();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw Misconfigured();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}


public sealed record CreateWorkItemRequest(
    string TenantId, string Title, string Objective, string ExpectedOutcome, IReadOnlyList<string>? AcceptanceCriteria,
    RiskLevel Risk = RiskLevel.Low, DataClassification Classification = DataClassification.Internal, string? ProjectId = null,
    string? Scope = null, string? Exclusions = null, DateTimeOffset? Deadline = null, string? SourceSystemId = null);

public sealed record AttachProjectRequest(string ProjectId);

public sealed record CancelRequest(string? Reason);

public sealed record AutopilotToggle(bool Enabled);

internal sealed class UnconfiguredToolAdapter : IToolAdapter
{
    public Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No tool adapter is configured.");
}

public sealed record WorkItemDto(string Id, string Title, string State, long Version, string CorrelationId, string? ProjectId = null)
{
    public static WorkItemDto From(WorkItem i) => new(i.Id.ToString(), i.Title, i.State.ToString(), i.RowVersion, i.CorrelationId, i.ProjectId?.ToString());
}

internal static class Problems
{
    public static IResult From(ErrorInfo error) => Results.Problem(
        statusCode: error.Code switch
        {
            "NotFound" => 404,
            "ConcurrencyConflict" => 412,
            "Forbidden" or "SelfApproval" => 403,
            "InvalidTransition" => 409,
            "Conflict" => 409,
            _ => 400,
        },
        title: error.Code,
        detail: error.Message);
}

/// <summary>
/// Development-only actor resolution from headers. Production replaces this with Microsoft Entra ID JWT validation
/// (spec 3.1, 11); see ADR-0004. Disabled unless explicitly enabled by configuration.
/// </summary>
internal static class Auth
{
    public static Actor? Resolve(HttpContext http)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var enabled = configuration.GetValue<bool>("Auth:DevHeaders");
        if (enabled && http.Request.Headers.TryGetValue("X-Actor-Id", out var devId) && !string.IsNullOrWhiteSpace(devId))
        {
            return new Actor(devId.ToString(), ActorKind.Human);
        }

        if (http.User.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var actorId = http.User.FindFirst("oid")?.Value ?? http.User.FindFirst("sub")?.Value ??
            http.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var kind = http.User.FindFirst("actor_kind")?.Value == "agent" ? ActorKind.Agent : ActorKind.Human;
        return string.IsNullOrWhiteSpace(actorId) ? null : new Actor(actorId, kind);
    }

    public static bool HasRole(HttpContext http, params string[] roles)
    {
        if (http.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("Auth:DevHeaders") &&
            http.Request.Headers.ContainsKey("X-Actor-Id"))
        {
            return true;
        }

        return roles.Any(role => http.User.IsInRole(role) || http.User.Claims.Any(c => c.Type == "roles" && c.Value == role));
    }

    public static bool TryGetTenant(HttpContext http, string? requestedTenant, out string? tenantId)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var developmentHeaders = configuration.GetValue<bool>("Auth:DevHeaders") && http.Request.Headers.ContainsKey("X-Actor-Id");
        if (developmentHeaders)
        {
            var headerTenant = http.Request.Headers["X-Tenant-Id"].FirstOrDefault();
            if (requestedTenant is not null && headerTenant is not null &&
                !string.Equals(requestedTenant, headerTenant, StringComparison.Ordinal))
            {
                tenantId = null;
                return false;
            }

            tenantId = requestedTenant ?? headerTenant;
            return true;
        }

        var claimTenant = http.User.FindFirst("platform_tenant")?.Value ?? http.User.FindFirst("platform_tenant_id")?.Value;
        if (string.IsNullOrWhiteSpace(claimTenant) ||
            (requestedTenant is not null && !string.Equals(requestedTenant, claimTenant, StringComparison.Ordinal)))
        {
            tenantId = null;
            return false;
        }

        tenantId = claimTenant;
        return true;
    }
}
/// <summary>Connects to the playbook MCP server on first use; host startup never blocks on a child process.</summary>
internal sealed class LazyMcpToolAdapter(string serverName, string command, IReadOnlyList<string> arguments, ILogger<LazyMcpToolAdapter> logger) : IToolAdapter, IAsyncDisposable
{
    private readonly SemaphoreSlim _connect = new(1, 1);
    private McpSdkToolAdapter? _inner;

    public async Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken)
    {
        var inner = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        return await inner.InvokeAsync(toolName, normalizedArguments, idempotencyKey, cancellationToken).ConfigureAwait(false);
    }

    private async Task<McpSdkToolAdapter> ConnectAsync(CancellationToken cancellationToken)
    {
        if (_inner is not null)
        {
            return _inner;
        }

        await _connect.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_inner is not null)
            {
                return _inner;
            }

            _inner = await McpSdkToolAdapter.ConnectStdioAsync(serverName, command, arguments, cancellationToken).ConfigureAwait(false);
#pragma warning disable CA1848, CA1873
            logger.LogInformation("Connected to MCP server '{Server}'.", serverName);
#pragma warning restore CA1848, CA1873
            return _inner;
        }
        catch (Exception ex)
        {
#pragma warning disable CA1848
            logger.LogError(ex, "Failed to connect to MCP server '{Server}'; tool calls will fail until the next attempt.", serverName);
#pragma warning restore CA1848
            throw;
        }
        finally
        {
            _connect.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_inner is not null)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }

        _connect.Dispose();
    }
}

/// <summary>Playbook tool catalog and agent-facing wiring; the single source of truth shared by registry registration and run-time tool schemas.</summary>
internal static class PlaybookWiring
{
    public const string ServerId = "playbook";
    public const string ResourcePrefix = "playbook://";

    internal sealed record ToolSpec(string Name, string Description);

    // Names and descriptions must match the tools exposed by AgentPlatform.Integrations.PlaybookMcp.
    internal static readonly ToolSpec[] Catalog =
    [
        new("playbook.list_volumes", "List the playbook volumes (standards domains) with their file counts."),
        new("playbook.search", "Search the engineering playbook for a topic; returns matching sections ranked by relevance, each with its file path and section number. Search before fetching: results tell you exactly which file and section to read."),
        new("playbook.get_file", "Return the full markdown of one playbook file by package-relative path (for example 'Volume 5 - Application Engineering Standards/1. .NET and C# Standards.md')."),
        new("playbook.get_section", "Extract one numbered section (e.g. '7.2') from a playbook file; cite exact standard text with this."),
    ];

    /// <summary>Configured root wins; otherwise walk up from the app base directory looking for a playbook package.</summary>
    public static string? ResolveRoot(IConfiguration configuration)
    {
        var configured = configuration["Playbook:Root"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; dir is not null && depth < 10; depth++)
        {
            var candidate = Path.Combine(dir.FullName, "playbook", "manifest.json");
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(Path.Combine(dir.FullName, "playbook"));
            }

            dir = dir.Parent;
        }

        return null;
    }

    public static IReadOnlyList<AITool> CreateAgentTools(ToolGateway gateway, RunToolSession session)
    {
        var invoker = new PlaybookToolInvoker(gateway, session);
        var type = typeof(PlaybookToolInvoker);
        return
        [
            AIFunctionFactory.Create(type.GetMethod(nameof(PlaybookToolInvoker.ListVolumes))!, invoker, "playbook.list_volumes", Catalog[0].Description),
            AIFunctionFactory.Create(type.GetMethod(nameof(PlaybookToolInvoker.Search))!, invoker, "playbook.search", Catalog[1].Description),
            AIFunctionFactory.Create(type.GetMethod(nameof(PlaybookToolInvoker.GetFile))!, invoker, "playbook.get_file", Catalog[2].Description),
            AIFunctionFactory.Create(type.GetMethod(nameof(PlaybookToolInvoker.GetSection))!, invoker, "playbook.get_section", Catalog[3].Description),
        ];
    }
}

/// <summary>Governed tool wrappers: every call flows through the tool gateway with the run's capability grant; receipts become evidence.</summary>
public sealed class PlaybookToolInvoker(ToolGateway gateway, RunToolSession session)
{
    public Task<string> ListVolumes(CancellationToken cancellationToken) => InvokeAsync("playbook.list_volumes", "{}", cancellationToken);

    public Task<string> Search(string query, CancellationToken cancellationToken) =>
        InvokeAsync("playbook.search", JsonSerializer.Serialize(new { query }), cancellationToken);

    public Task<string> GetFile(string path, CancellationToken cancellationToken) =>
        InvokeAsync("playbook.get_file", JsonSerializer.Serialize(new { path }), cancellationToken);

    public Task<string> GetSection(string path, string section, CancellationToken cancellationToken) =>
        InvokeAsync("playbook.get_section", JsonSerializer.Serialize(new { path, section }), cancellationToken);

    private async Task<string> InvokeAsync(string toolName, string arguments, CancellationToken cancellationToken)
    {
        if (!session.CanMakeCall)
        {
            return "Tool call budget exhausted for this run; stop calling tools and finish with a summary.";
        }

        var result = await gateway.InvokeAsync(
            new ToolCall(toolName, PlaybookWiring.ResourcePrefix, Classification.Internal, arguments, session.AgentId, session.Grant, null, null),
            cancellationToken).ConfigureAwait(false);
        session.RecordCall(result.Receipt);
        return result.Outcome == ToolOutcome.Completed
            ? result.Output ?? string.Empty
            : $"Tool '{toolName}' did not complete: {result.Reason}";
    }
}

