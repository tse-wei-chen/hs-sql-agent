using HsSqlAgent.Hosting;
using Microsoft.Extensions.Configuration.EnvironmentVariables;

if (args.Length > 0 && args[0] == "config")
{
    if (args.Length < 2 || args[1] is not ("validate" or "doctor"))
    {
        Console.Error.WriteLine("Usage: ToolBox.dll config validate|doctor [configuration overrides]");
        return 2;
    }

    try
    {
        var diagnosticBuilder = CreateHostBuilder(args[2..]);
        // No raw framework diagnostics or exporters: the command prints only
        // its own redacted results, and never builds or starts the host.
        diagnosticBuilder.Logging.ClearProviders();
        return await ConfigurationCommand.RunAsync(diagnosticBuilder, args[1] == "doctor");
    }
    catch (Exception)
    {
        Console.Error.WriteLine("FAIL Configuration sources: check JSON syntax, file access and configuration arguments.");
        return 1;
    }
}

var builder = CreateHostBuilder(args);
builder.AddHsSqlAgentStandardHost();

// The standalone process owns its lifetime. Embedded hosts do not inherit
// these endpoints or shutdown settings from the Hosting package.
builder.Services.AddSingleton<DeploymentReadiness>();
builder.Services.AddHostedService<DeploymentReadiness>(services => services.GetRequiredService<DeploymentReadiness>());
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(45));

builder.WebHost.UseUrls(builder.Configuration["urls"]
    ?? builder.Configuration["ASPNETCORE_URLS"]
    ?? "http://localhost:8080");

builder.Logging.AddConsole(consoleLogOptions =>
{
    consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
});

var app = builder.Build();
app.UseHsSqlAgentStandardHost();
app.MapGet("/health/live", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.StatusCode(StatusCodes.Status200OK);
}).AllowAnonymous();
app.MapGet("/health/ready", (HttpContext context, DeploymentReadiness readiness) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.StatusCode(readiness.IsReady ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();
await app.RunAsync();
return 0;

static WebApplicationBuilder CreateHostBuilder(string[] arguments)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = arguments,
        ContentRootPath = Environment.GetEnvironmentVariable("HSSQLAGENT_CONTENT_ROOT") ?? AppContext.BaseDirectory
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

    return builder;
}
