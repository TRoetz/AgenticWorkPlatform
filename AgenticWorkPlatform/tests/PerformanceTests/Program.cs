using System.Diagnostics;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;

var count = int.TryParse(args.FirstOrDefault(), out var requested) && requested > 0 ? Math.Min(requested, 1_000_000) : 10_000;
var service = new WorkItemService(new InMemoryWorkItemRepository(), new SystemClock());
var stopwatch = Stopwatch.StartNew();
for (var index = 0; index < count; index++)
{
    var draft = new WorkItemDraft("performance", $"Work item {index}", "Measure in-memory creation", "Created item",
        ["A created item is returned"], "performance-runner");
    var created = await service.CreateAsync(draft, null, CancellationToken.None).ConfigureAwait(false);
    if (!created.IsSuccess)
    {
        throw new InvalidOperationException(created.Error!.Message);
    }
}

stopwatch.Stop();
var elapsedSeconds = Math.Max(stopwatch.Elapsed.TotalSeconds, 0.000001);
Console.WriteLine($"InMemoryWorkItemService.CreateAsync: {count:N0} items in {stopwatch.Elapsed.TotalMilliseconds:N0} ms ({count / elapsedSeconds:N0} ops/sec)");
