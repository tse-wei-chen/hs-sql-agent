using HsSqlAgent.Hosting;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

// CreateBuilder already loads appsettings.json, environment-specific JSON,
// development user secrets, environment variables and command-line arguments.
// Do not append duplicate providers after command-line configuration.
builder.AddHsSqlAgentStandardHost();

builder.WebHost.UseUrls(builder.Configuration["urls"]
    ?? builder.Configuration["ASPNETCORE_URLS"] // legacy appsettings alias
    ?? "http://localhost:8080");

builder.Logging.AddConsole(consoleLogOptions =>
{
    consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
});

var app = builder.Build();

app.UseHsSqlAgentStandardHost();

await app.RunAsync();
