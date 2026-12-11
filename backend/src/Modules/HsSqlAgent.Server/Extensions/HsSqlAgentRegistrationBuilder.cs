using System.Text.RegularExpressions;
using HsSqlAgent.Server.Models;

namespace HsSqlAgent.Server.Extensions;

/// <summary>
/// Composes HsSqlAgent server capabilities without forcing every integration concern onto the host.
/// </summary>
public sealed class HsSqlAgentRegistrationBuilder
{
    private readonly HsSqlAgentRegistrationState _state;

    internal HsSqlAgentRegistrationBuilder(IServiceCollection services, HsSqlAgentRegistrationState state)
    {
        Services = services;
        _state = state;
    }

    public IServiceCollection Services { get; }

    /// <summary>
    /// Legacy aggregate options, populated only when AddHsSqlAgentCore(...) is called with the old aggregate shape.
    /// New modular registrations do not allocate this object.
    /// </summary>
    public HsSqlAgentServiceOptions? LegacyOptions => _state.LegacyOptions;

    /// <summary>
    /// Selects one non-root, application-relative prefix for modular Admin API and MCP.
    /// Set it before adding either surface or built-in identity. Prefixed packaged
    /// Admin UI uses built-in local identity or explicit host UI opt-in.
    /// </summary>
    public HsSqlAgentRegistrationBuilder WithMountPath(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        if (!Regex.IsMatch(prefix, @"\A(?:/[a-zA-Z0-9][a-zA-Z0-9_-]*)+\z"))
            throw new ArgumentException("Mount path must contain slash-separated literal segments without a trailing slash.", nameof(prefix));
        if (_state.MountPrefix.Length != 0 || IsRegistered("admin-api") || IsRegistered("mcp") || IsRegistered("built-in-auth"))
            throw new InvalidOperationException("Configure the HsSqlAgent mount path once, before Admin API, MCP or identity registration.");
        _state.MountPrefix = prefix;
        return this;
    }

    /// <summary>
    /// Declares the external ASP.NET Core PathBase expected before the internal
    /// mount. Configure host-owned path-base/forwarding middleware before routing
    /// and authentication; this method does not trust or process proxy headers.
    /// </summary>
    public HsSqlAgentRegistrationBuilder WithExternalPathBase(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        if (!Regex.IsMatch(prefix, @"\A(?:/[a-zA-Z0-9][a-zA-Z0-9_-]*)+\z"))
            throw new ArgumentException("External PathBase must contain slash-separated literal segments without a trailing slash.", nameof(prefix));
        if (_state.MountPrefix.Length == 0 || _state.ExternalPathBase.Length != 0 ||
            IsRegistered("admin-api") || IsRegistered("mcp") || IsRegistered("built-in-auth") || IsRegistered("host-admin-ui"))
            throw new InvalidOperationException("Configure the external PathBase once, after WithMountPath and before registering HTTP surfaces or identity.");
        _state.ExternalPathBase = prefix;
        return this;
    }

    /// <summary>
    /// Allows unencrypted HTTP only for the intentionally local deployment profile
    /// (localhost or 127.0.0.1 Host). The host must bind or publish the listener
    /// exclusively to loopback; this is not a substitute for network isolation.
    /// Applies independently of the selected identity mode.
    /// </summary>
    public HsSqlAgentRegistrationBuilder WithLoopbackHttp()
    {
        _state.AllowLoopbackHttp = true;
        return this;
    }

    internal string MountPrefix => _state.MountPrefix;
    internal string ExternalPathBase => _state.ExternalPathBase;
    internal string PublicMountPrefix => _state.ExternalPathBase + _state.MountPrefix;

    internal bool IsRegistered(string feature) => _state.RegisteredFeatures.Contains(feature);

    internal bool TryRegister(string feature)
    {
        if (!_state.RegisteredFeatures.Add(feature)) return false;
        Services.AddSingleton(new HsSqlAgentRegisteredFeature(feature));
        return true;
    }

    internal TOptions GetOrCreateOptions<TOptions>(Func<TOptions> factory)
        where TOptions : class
    {
        if (_state.CapabilityOptions.TryGetValue(typeof(TOptions), out var existing))
            return (TOptions)existing;

        var options = factory();
        _state.CapabilityOptions.Add(typeof(TOptions), options);
        Services.AddSingleton(options);
        return options;
    }

    internal TOptions GetRequiredOptions<TOptions>()
        where TOptions : class
        => _state.CapabilityOptions.TryGetValue(typeof(TOptions), out var options)
            ? (TOptions)options
            : throw new InvalidOperationException($"HsSqlAgent capability options {typeof(TOptions).Name} have not been registered.");

    internal void ThrowIfAlreadyConfigured(string feature, Delegate? configure)
    {
        if (configure is not null && IsRegistered(feature))
        {
            throw new InvalidOperationException(
                $"HsSqlAgent capability '{feature}' is already registered. Configure it on the first AddHsSqlAgent* call.");
        }
    }
}

/// <summary>
/// Registration is scoped to the host's IServiceCollection, not to a temporary
/// fluent builder. Independent NuGet modules can safely compose capabilities
/// without duplicating service descriptors or bypassing authorization modes.
/// </summary>
internal sealed class HsSqlAgentRegistrationState(HsSqlAgentServiceOptions? legacyOptions)
{
    internal HsSqlAgentServiceOptions? LegacyOptions { get; } = legacyOptions;
    internal bool AllowLoopbackHttp { get; set; }
    internal string MountPrefix { get; set; } = string.Empty;
    internal string ExternalPathBase { get; set; } = string.Empty;
    internal HashSet<string> RegisteredFeatures { get; } = new(StringComparer.Ordinal);
    internal Dictionary<Type, object> CapabilityOptions { get; } = [];
}

internal sealed record HsSqlAgentRegisteredFeature(string Name);
