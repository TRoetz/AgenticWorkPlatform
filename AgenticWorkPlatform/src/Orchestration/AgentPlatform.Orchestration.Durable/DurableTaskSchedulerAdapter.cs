using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.AzureManaged;
using Microsoft.Extensions.DependencyInjection;

namespace AgentPlatform.Orchestration.Durable;

/// <summary>Production scheduler boundary. The local replay journal remains available for deterministic tests.</summary>
public interface IDurableTaskSchedulerAdapter
{
    Task<string> StartAsync(string orchestrationName, object? input, string? instanceId, CancellationToken cancellationToken);

    Task RaiseEventAsync(string instanceId, string eventName, object? payload, CancellationToken cancellationToken);
}

public sealed class DurableTaskSchedulerAdapter : IDurableTaskSchedulerAdapter
{
    private readonly DurableTaskClient _client;

    public DurableTaskSchedulerAdapter(DurableTaskClient client) => _client = client ?? throw new ArgumentNullException(nameof(client));

    public Task<string> StartAsync(string orchestrationName, object? input, string? instanceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orchestrationName);
        var options = string.IsNullOrWhiteSpace(instanceId) ? null : new Microsoft.DurableTask.StartOrchestrationOptions { InstanceId = instanceId };
        return _client.ScheduleNewOrchestrationInstanceAsync(orchestrationName, input, options, cancellationToken);
    }

    public Task RaiseEventAsync(string instanceId, string eventName, object? payload, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        return _client.RaiseEventAsync(instanceId, eventName, payload, cancellationToken);
    }

}

public static class DurableTaskSchedulerServiceCollectionExtensions
{
    public static IServiceCollection AddDurableTaskSchedulerAdapter(this IServiceCollection services, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddDurableTaskClient(builder => builder.UseDurableTaskScheduler(connectionString));
        services.AddSingleton<IDurableTaskSchedulerAdapter, DurableTaskSchedulerAdapter>();
        return services;
    }
}
