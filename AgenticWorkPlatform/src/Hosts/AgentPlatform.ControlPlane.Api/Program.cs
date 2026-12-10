using System.Text.Json;
using System.Text.Json.Serialization;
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
builder.Services.AddSingleton<ToolRegistry>();
builder.Services.AddSingleton<IPolicyDecisionPoint, DefaultPolicyDecisionPoint>();
builder.Services.AddSingleton<SideEffectLedger>();
builder.Services.AddSingleton<IToolAdapter, UnconfiguredToolAdapter>();
builder.Services.AddSingleton<AgentPlatform.ToolGateway.ToolGateway>();
builder.Services.AddSingleton<OrchestrationExecutionCoordinator>();
builder.Services.AddSingleton<OrchestrationRunStore>();
builder.Services.AddSingleton(sp => new AutopilotService(platformDataDir, builder.Configuration.GetValue<bool>("Autopilot:Enabled")));
builder.Services.AddSingleton<IAutopilotPolicy>(sp => sp.GetRequiredService<AutopilotService>());
var aiEndpoint = builder.Configuration["Ai:Endpoint"];
var wantFakeRuntime = builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Orchestration:EnableFakeRuntime");
if (wantFakeRuntime)
{
    builder.Services.AddSingleton<IPlatformAgentRuntime, FakeAgentRuntime>();
}
else if (!string.IsNullOrWhiteSpace(aiEndpoint))
{
    builder.Services.AddSingleton<IPlatformAgentRuntime>(sp => CreateMafRuntime(builder.Configuration, aiEndpoint));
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
    })
    .WithHttpTransport();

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
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = exception => exception is BadHttpRequestException ? StatusCodes.Status400BadRequest : StatusCodes.Status500InternalServerError,
});
app.UseAuthentication();
app.UseAuthorization();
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
api.MapPost("/work-items", async (CreateWorkItemRequest body, HttpContext http, WorkItemService svc, CancellationToken ct) =>
{
    var actor = Auth.Resolve(http);
    if (actor is null)
    {
        return Results.Unauthorized();
    }

    if (!Auth.HasRole(http, "WorkRequester"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    if (!Auth.TryGetTenant(http, body.TenantId, out var tenantId))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    Ulid? projectId = null;
    if (body.ProjectId is not null)
    {
        if (!Ulid.TryParse(body.ProjectId, out var parsedProjectId))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["projectId"] = ["Project ID must be a ULID."] });
        }

        projectId = parsedProjectId;
    }

    var draft = new WorkItemDraft(tenantId ?? body.TenantId, body.Title, body.Objective, body.ExpectedOutcome, body.AcceptanceCriteria ?? [], actor.Id,
        body.Risk, body.Classification, projectId, body.Scope, body.Exclusions, body.Deadline, body.SourceSystemId);
    var result = await svc.CreateAsync(draft, http.Request.Headers["Idempotency-Key"].FirstOrDefault(), ct);
    if (!result.IsSuccess)
    {
        return Problems.From(result.Error!);
    }

    http.Response.Headers.ETag = Etag(result.Value!);
    return Results.Created($"/api/v1/work-items/{result.Value!.Id}", WorkItemDto.From(result.Value!));
});

api.MapGet("/work-items", async (string? tenantId, HttpContext http, WorkItemService svc, CancellationToken ct) =>
{
    if (Auth.Resolve(http) is null)
    {
        return Results.Unauthorized();
    }

    if (!Auth.HasRole(http, "WorkRequester", "Auditor", "ProjectManager"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    if (!Auth.TryGetTenant(http, tenantId, out var scopedTenant))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    return Results.Ok((await svc.ListAsync(scopedTenant, ct)).Select(WorkItemDto.From));
});

api.MapGet("/work-items/{id}", async (string id, HttpContext http, WorkItemService svc, CancellationToken ct) =>
{
    if (Auth.Resolve(http) is null)
    {
        return Results.Unauthorized();
    }

    if (!Auth.HasRole(http, "WorkRequester", "Auditor", "ProjectManager"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var item = Ulid.TryParse(id, out var uid) ? await svc.GetAsync(uid, ct) : null;
    if (item is null || !Auth.TryGetTenant(http, item.TenantId, out _))
    {
        return Results.Problem(statusCode: 404, title: "NotFound");
    }

    http.Response.Headers.ETag = Etag(item);
    return Results.Ok(WorkItemDto.From(item));
});

api.MapGet("/work-items/{id}/timeline", async (string id, HttpContext http, WorkItemService svc, CancellationToken ct) =>
{
    if (Auth.Resolve(http) is null)
    {
        return Results.Unauthorized();
    }

    if (!Auth.HasRole(http, "WorkRequester", "Auditor", "ProjectManager"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var item = Ulid.TryParse(id, out var uid) ? await svc.GetAsync(uid, ct) : null;
    return item is not null && Auth.TryGetTenant(http, item.TenantId, out _)
        ? Results.Ok(await svc.TimelineAsync(uid, ct))
        : Results.Problem(statusCode: 404, title: "NotFound");
});

api.MapPost("/work-items/{id}/submit", async (string id, HttpContext http, WorkItemService svc, CancellationToken ct) =>
{
    if (Auth.Resolve(http) is null)
    {
        return Results.Unauthorized();
    }

    return Auth.HasRole(http, "WorkRequester")
        ? await Act(id, http, svc, (uid, version, actor) => svc.SubmitAsync(uid, version, actor, ct))
        : Results.StatusCode(StatusCodes.Status403Forbidden);
});

api.MapPost("/work-items/{id}/cancel", async (string id, [FromBody] CancelRequest? body, HttpContext http, WorkItemService svc, CancellationToken ct) =>
{
    if (Auth.Resolve(http) is null)
    {
        return Results.Unauthorized();
    }

    return Auth.HasRole(http, "WorkRequester")
        ? await Act(id, http, svc, (uid, version, actor) => svc.CancelAsync(uid, version, actor, body?.Reason, ct))
        : Results.StatusCode(StatusCodes.Status403Forbidden);
});

api.MapPost("/work-items/{id}/resubmit", async (string id, HttpContext http, WorkItemService svc, CancellationToken ct) =>
{
    if (Auth.Resolve(http) is null)
    {
        return Results.Unauthorized();
    }

    return Auth.HasRole(http, "WorkRequester")
        ? await Act(id, http, svc, (uid, version, actor) => svc.TransitionAsync(uid, WorkItemTrigger.Resubmit, version, actor, null, ct))
        : Results.StatusCode(StatusCodes.Status403Forbidden);
});


api.MapGet("/autopilot", (HttpContext http, AutopilotService autopilot) =>
{
    if (Auth.Resolve(http) is null)
    {
        return Results.Unauthorized();
    }

    if (!Auth.HasRole(http, "ActionApprover", "PlanApprover", "Auditor"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    return Results.Ok(new { enabled = autopilot.Enabled });
});

api.MapPut("/autopilot", (AutopilotToggle body, HttpContext http, AutopilotService autopilot) =>
{
    if (Auth.Resolve(http) is not { } actor)
    {
        return Results.Unauthorized();
    }

    if (!Auth.HasRole(http, "ActionApprover", "PlanApprover"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    autopilot.Set(body.Enabled);
    return Results.Ok(new { enabled = autopilot.Enabled, setBy = actor.Id });
});
static IPlatformAgentRuntime CreateMafRuntime(IConfiguration configuration, string endpoint)
{
    var ai = configuration.GetSection("Ai");
    var model = ai["Model"] ?? throw new InvalidOperationException("Ai:Model must be configured when Ai:Endpoint is set.");
    var keyVariable = ai["ApiKeyEnvironmentVariable"] ?? "OPENAI_API_KEY";
    var apiKey = Environment.GetEnvironmentVariable(keyVariable);
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        throw new InvalidOperationException($"Set the '{keyVariable}' environment variable to use a live AI endpoint.");
    }

    var options = new OpenAI.OpenAIClientOptions
    {
        Endpoint = new Uri(endpoint),
        // Local inference servers under load can exceed the 100s client default; make the request timeout explicit.
        NetworkTimeout = TimeSpan.FromSeconds(ai.GetValue("TimeoutSeconds", 600)),
    };
    var chat = new OpenAI.Chat.ChatClient(model, new System.ClientModel.ApiKeyCredential(apiKey), options).AsIChatClient();
    var instructions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var child in ai.GetSection("AgentInstructions").GetChildren())
    {
        instructions[child.Key] = child.Value ?? string.Empty;
    }

    return new AgentPlatform.AgentRuntime.Maf.MafAgentRuntime(chat, model, definition => instructions.GetValueOrDefault(definition.Name, string.Empty));
}

PlatformEndpoints.Map(api);
OrchestrationEndpoints.Map(api);
ProjectOrchestrationEndpoints.Map(api);
ProjectEndpoints.Map(api);
StepFlowProxyEndpoints.Map(app);
await app.RunAsync();

static string Etag(WorkItem item) => $"\"{item.RowVersion}\"";

static void ConfigureOtlp(OpenTelemetry.Exporter.OtlpExporterOptions options, IConfiguration configuration)
{
    var endpoint = configuration["OpenTelemetry:Otlp:Endpoint"];
    if (!string.IsNullOrWhiteSpace(endpoint))
    {
        options.Endpoint = new Uri(endpoint);
    }
}

static async Task<IResult> Act(string id, HttpContext http, WorkItemService service, Func<Ulid, long, Actor, Task<Result<WorkItem>>> action)
{
    var actor = Auth.Resolve(http);
    if (actor is null)
    {
        return Results.Unauthorized();
    }

    if (!Ulid.TryParse(id, out var uid))
    {
        return Results.Problem(statusCode: 404, title: "NotFound");
    }

    var current = await service.GetAsync(uid, http.RequestAborted);
    if (current is null || !Auth.TryGetTenant(http, current.TenantId, out _))
    {
        return Results.Problem(statusCode: 404, title: "NotFound");
    }

    var ifMatch = http.Request.Headers.IfMatch.FirstOrDefault()?.Trim('"');
    if (!long.TryParse(ifMatch, out var version))
    {
        return Results.Problem(statusCode: 428, title: "PreconditionRequired", detail: "If-Match header with the current ETag is required.");
    }

    var result = await action(uid, version, actor);
    if (!result.IsSuccess)
    {
        return Problems.From(result.Error!);
    }

    http.Response.Headers.ETag = Etag(result.Value!);
    return Results.Ok(WorkItemDto.From(result.Value!));
}

/// <summary>Exposed for WebApplicationFactory-based tests.</summary>
public partial class Program
{
}

public sealed record CreateWorkItemRequest(
    string TenantId, string Title, string Objective, string ExpectedOutcome, IReadOnlyList<string>? AcceptanceCriteria,
    RiskLevel Risk = RiskLevel.Low, DataClassification Classification = DataClassification.Internal, string? ProjectId = null,
    string? Scope = null, string? Exclusions = null, DateTimeOffset? Deadline = null, string? SourceSystemId = null);

public sealed record CancelRequest(string? Reason);

public sealed record AutopilotToggle(bool Enabled);

internal sealed class UnconfiguredToolAdapter : IToolAdapter
{
    public Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No tool adapter is configured.");
}

public sealed record WorkItemDto(string Id, string Title, string State, long Version, string CorrelationId)
{
    public static WorkItemDto From(WorkItem i) => new(i.Id.ToString(), i.Title, i.State.ToString(), i.RowVersion, i.CorrelationId);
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
        return string.IsNullOrWhiteSpace(actorId) ? null : new Actor(actorId, ActorKind.Human);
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
