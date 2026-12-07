using HsSqlAgent.Hosting;

var builder = WebApplication.CreateBuilder(args);

// The application's own services and authentication can be registered here.
// This runnable sample chooses HsSqlAgent's built-in identity instead.
builder.AddHsSqlAgentEmbeddedHost("/sql-agent", externalPathBase: "/gateway");

var app = builder.Build();
app.UsePathBase("/gateway");
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseHsSqlAgentEmbeddedHost();
app.MapControllers();

// The existing application retains its own endpoints.
app.MapGet("/host/health", () => Results.Ok(new { status = "ok" }));
await app.RunAsync();
