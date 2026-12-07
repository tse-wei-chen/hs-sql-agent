using HsSqlAgent.Hosting;
using Microsoft.Extensions.Configuration.EnvironmentVariables;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

// CreateBuilder already loads appsettings.json, environment-specific JSON,
// development user secrets, environment variables and command-line arguments.
// Do not append duplicate providers after command-line configuration.
// Docker/Kubernetes can mount configuration-key-named files as read-only
// secrets. Insert the native provider before the app environment and CLI.
const string secretsDirectory = "/run/secrets";
if (Directory.Exists(secretsDirectory))
{
    var sources = builder.Configuration.Sources;
    var environmentIndex = sources.ToList().FindLastIndex(source =>
        source is EnvironmentVariablesConfigurationSource env && string.IsNullOrEmpty(env.Prefix));
    if (environmentIndex < 0)
        throw new InvalidOperationException("Cannot locate the default application environment configuration provider.");
    var secretSource = new ConfigurationBuilder()
        .AddKeyPerFile(secretsDirectory, optional: false)
        .Sources.Single();
    sources.Insert(environmentIndex, secretSource);
}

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
