var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var api = app.MapGroup("/api/v1");
api.MapPost("/work-items/{id}/submit", (string id) => Results.Ok(id));
api.MapPost("/work-items/{id}/cancel", (string id, [Microsoft.AspNetCore.Mvc.ModelBinding.FromBody] CancelBody? body) => Results.Ok(id));
app.MapFallback(async context =>
{
    if (context.Request.Path.StartsWithSegments("/api")) { context.Response.StatusCode = 404; return; }
    context.Response.StatusCode = 200;
});
app.Run();
record CancelBody(string? Reason);
