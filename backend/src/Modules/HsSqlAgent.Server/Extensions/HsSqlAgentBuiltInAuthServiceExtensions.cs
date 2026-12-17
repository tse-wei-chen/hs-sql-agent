using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using System.Text;
using Auth.Service.Interfaces;
using Auth.Service.Data;
using Microsoft.EntityFrameworkCore;
using Auth.Service.Models;
using Auth.Service.Services;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Background;
using HsSqlAgent.Server.Filters;
using HsSqlAgent.Server.Models;
using HsSqlAgent.Server.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace HsSqlAgent.Server.Extensions;

public static class HsSqlAgentBuiltInAuthServiceExtensions
{
    public static HsSqlAgentRegistrationBuilder AddHsSqlAgentBuiltInAuth(
        this HsSqlAgentRegistrationBuilder builder,
        Action<HsSqlAgentBuiltInAuthOptions>? configure = null)
    {
        if (builder.IsRegistered("host-authorization"))
        {
            throw new InvalidOperationException(
                "HsSqlAgent built-in authentication and host authorization are mutually exclusive authorization modes.");
        }

        builder.AddHsSqlAgentAdminStore();
        builder.ThrowIfAlreadyConfigured("built-in-auth", configure);
        if (builder.IsRegistered("built-in-auth")) return builder;

        var options = builder.GetOrCreateOptions(() => builder.LegacyOptions is { } legacy
            ? HsSqlAgentBuiltInAuthOptions.FromLegacy(legacy)
            : new HsSqlAgentBuiltInAuthOptions());
        configure?.Invoke(options);
        if (options.BrowserSessionIdleMinutes is < 1 or > 1440 ||
            options.BrowserSessionAbsoluteHours is < 1 or > 24 ||
            options.BrowserRememberMeDays is < 1 or > 30)
            throw new InvalidOperationException("Browser session expiry settings must be within 1–1440 idle minutes, 1–24 absolute hours and 1–30 Remember Me days.");
        if (builder.MountPrefix.Length != 0)
        {
            if (options.EnterpriseIdentity.OidcEnabled)
            {
                var callback = builder.PublicMountPrefix + "/sso-callback";
                if (options.EnterpriseIdentity.FrontendCallbackUrl is not "/sso-callback" &&
                    !string.Equals(options.EnterpriseIdentity.FrontendCallbackUrl, callback, StringComparison.Ordinal))
                    throw new InvalidOperationException("Mounted OIDC requires its local public sso-callback route.");
                options.EnterpriseIdentity.FrontendCallbackUrl = callback;
            }
            if (!string.IsNullOrWhiteSpace(options.PasswordReset.SmtpHost) &&
                (!Uri.TryCreate(options.PasswordReset.BaseUrl, UriKind.Absolute, out var resetUrl) ||
                 resetUrl.Scheme is not ("http" or "https") ||
                 resetUrl.UserInfo.Length != 0 || resetUrl.Fragment.Length != 0 ||
                 !string.Equals(resetUrl.AbsolutePath, builder.PublicMountPrefix + "/reset-password", StringComparison.Ordinal)))
                throw new InvalidOperationException("Configure the externally reachable prefixed password reset URL before enabling SMTP.");
        }
        ConfigurePasswordReset(new PasswordResetSettings());
        if (options.EnterpriseIdentity.OidcEnabled)
            AuthOutboundTransportPolicy.ValidateAuthority(options.EnterpriseIdentity.Authority,
                options.EnterpriseIdentity.RequireHttpsMetadata);

        var adminStore = builder.GetRequiredOptions<HsSqlAgentAdminStoreOptions>();
        var services = builder.Services;
        if (string.IsNullOrWhiteSpace(options.Jwt.SecretKey) || Encoding.UTF8.GetByteCount(options.Jwt.SecretKey) < 32)
            throw new InvalidOperationException("BuiltInAuth Jwt SecretKey must be at least 32 bytes.");
        var secretConflict = SigningSecretPolicy.FindConflict(
            builder.GetRequiredOptions<HsSqlAgentRuntimeOptions>().SecretProtection,
            options.Jwt.SecretKey,
            builder.IsRegistered("mcp") ? builder.GetRequiredOptions<McpOptions>().HmacSecretKey : null);
        if (secretConflict is not null) throw new InvalidOperationException(secretConflict);

        var identityProtection = options.EnterpriseIdentity;
        Lazy<IDataProtectionProvider>? isolatedDataProtectionProvider = null;
        var hasKeyPath = !string.IsNullOrWhiteSpace(identityProtection.DataProtectionKeyPath);
        var hasCertificate = !string.IsNullOrWhiteSpace(identityProtection.DataProtectionCertificate.Path);
        if ((!hasKeyPath && (hasCertificate || identityProtection.DataProtectionPreviousCertificates.Count != 0)) ||
            (!hasCertificate && identityProtection.DataProtectionPreviousCertificates.Count != 0) ||
            (hasKeyPath && string.IsNullOrWhiteSpace(identityProtection.DataProtectionApplicationName)))
            throw new InvalidOperationException("Data Protection certificates require a persistent key path, active certificate and application name.");
        if (hasKeyPath)
        {
            var keyPath = Path.GetFullPath(identityProtection.DataProtectionKeyPath, AppContext.BaseDirectory);
            // Keep registration side-effect free; authenticate using a single isolated provider.
            isolatedDataProtectionProvider = new Lazy<IDataProtectionProvider>(() =>
            {
                var certificate = hasCertificate ? LoadProtectionCertificate(identityProtection.DataProtectionCertificate) : null;
                var previous = identityProtection.DataProtectionPreviousCertificates.Select(LoadProtectionCertificate).ToArray();
                return DataProtectionProvider.Create(Directory.CreateDirectory(keyPath), dataProtection =>
                {
                    dataProtection.SetApplicationName(identityProtection.DataProtectionApplicationName);
                    if (certificate is not null)
                    {
                        dataProtection.ProtectKeysWithCertificate(certificate);
                        dataProtection.UnprotectKeysWithAnyCertificate([certificate, .. previous]);
                    }
                });
            });
        }

        if (options.EnterpriseIdentity.OidcEnabled &&
            (string.IsNullOrWhiteSpace(options.EnterpriseIdentity.Authority) ||
             string.IsNullOrWhiteSpace(options.EnterpriseIdentity.ClientId)))
            throw new InvalidOperationException("OIDC Authority and ClientId are required when OIDC is enabled.");

        if (!builder.TryRegister("built-in-auth")) return builder;

        services.AddAuthDatabase(adminStore.Provider, adminStore.ConnectionString);
        services.AddDataProtection();
        services.AddScoped<IMemberService, MemberService>();
        services.AddScoped<IRoleService, RoleService>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IEnterpriseIdentityService, EnterpriseIdentityService>();
        if (isolatedDataProtectionProvider is null)
            services.AddScoped<IMfaService, MfaService>();
        else
            services.AddScoped<IMfaService>(sp => new MfaService(
                sp.GetRequiredService<IAuthContext>(),
                isolatedDataProtectionProvider.Value,
                sp.GetRequiredService<IOptions<EnterpriseIdentitySettings>>(),
                sp.GetService<IAuthRuntimeStateCache>(),
                identityProtection.AllowLegacyMfaProtection ? sp.GetRequiredService<IDataProtectionProvider>() : null));
        services.AddScoped<IPasswordResetService, PasswordResetService>();
        services.AddScoped<ITokenRevocationService, TokenRevocationService>();
        services.AddSingleton<IAuthRuntimeStateCache, AuthRuntimeStateCache>();

        services.Configure<JwtSettings>(jwt =>
        {
            jwt.SecretKey = options.Jwt.SecretKey;
            jwt.Issuer = options.Jwt.Issuer;
            jwt.Audience = options.Jwt.Audience;
            jwt.AccessTokenExpirationMinutes = options.Jwt.AccessTokenExpirationMinutes;
            jwt.RefreshTokenExpirationDays = options.Jwt.RefreshTokenExpirationDays;
            jwt.BearerSessionNotBeforeUtc = options.Jwt.BearerSessionNotBeforeUtc;
            jwt.SignInLockoutThreshold = options.Jwt.SignInLockoutThreshold;
            jwt.SignInLockoutMinutes = options.Jwt.SignInLockoutMinutes;
        });
        void ConfigurePasswordReset(PasswordResetSettings reset)
        {
            reset.RequireSecureTransport = options.PasswordReset.RequireSecureTransport;
            reset.BaseUrl = options.PasswordReset.BaseUrl;
            reset.ExpirationMinutes = options.PasswordReset.ExpirationMinutes;
            reset.SmtpHost = options.PasswordReset.SmtpHost;
            reset.SmtpPort = options.PasswordReset.SmtpPort;
            reset.SmtpEnableSsl = options.PasswordReset.SmtpEnableSsl;
            reset.SmtpUsername = options.PasswordReset.SmtpUsername;
            reset.SmtpPassword = options.PasswordReset.SmtpPassword;
            reset.SmtpFrom = options.PasswordReset.SmtpFrom;
            reset.ValidateTransport();
        }
        services.Configure<PasswordResetSettings>(ConfigurePasswordReset);
        services.Configure<EnterpriseIdentitySettings>(identity =>
        {
            var source = options.EnterpriseIdentity;
            identity.OidcEnabled = source.OidcEnabled;
            identity.Authority = source.Authority;
            identity.ClientId = source.ClientId;
            identity.ClientSecret = source.ClientSecret;
            identity.RequireHttpsMetadata = source.RequireHttpsMetadata;
            identity.EmailClaim = source.EmailClaim;
            identity.NameClaim = source.NameClaim;
            identity.RoleClaim = source.RoleClaim;
            identity.EmailVerifiedClaim = source.EmailVerifiedClaim;
            identity.RequireVerifiedEmail = source.RequireVerifiedEmail;
            identity.Scopes = [.. source.Scopes];
            identity.RoleMappings = new(source.RoleMappings, StringComparer.OrdinalIgnoreCase);
            identity.DefaultRoleNames = [.. source.DefaultRoleNames];
            identity.AutoProvision = source.AutoProvision;
            identity.FrontendCallbackUrl = source.FrontendCallbackUrl;
            identity.LoginCodeExpirationMinutes = source.LoginCodeExpirationMinutes;
            identity.RequireMfaForRoles = [.. source.RequireMfaForRoles];
            identity.TotpIssuer = source.TotpIssuer;
        });

        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Jwt.SecretKey));
        var authentication = services.AddAuthentication()
            .AddJwtBearer(HsSqlAgentAuthenticationSchemes.Bearer, jwt =>
            {
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateIssuerSigningKey = true,
                    ValidateLifetime = true,
                    ValidIssuer = options.Jwt.Issuer,
                    ValidAudience = options.Jwt.Audience,
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    IssuerSigningKey = signingKey,
                    ClockSkew = TimeSpan.Zero
                };
                jwt.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async context =>
                    {
                        var mount = context.Principal?.FindFirst(BrowserAdminAuthentication.MountClaim);
                        if (mount is null) return; // Existing explicit Bearer API.
                        if (!BrowserAdminAuthentication.IsBrowserAccessRequest(context.Request) ||
                            mount.Value != builder.PublicMountPrefix)
                        {
                            context.HttpContext.Items[BrowserAdminAuthentication.RequestRejected] = true;
                            context.Fail("Browser access request rejected.");
                            return;
                        }
                        if (context.Principal?.FindFirst(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Typ)?.Value != "access" ||
                            !await BrowserAdminAuthentication.ValidateLiveSessionAsync(context.HttpContext, context.Principal,
                                builder.PublicMountPrefix, options))
                            context.Fail("Browser access session is no longer valid.");
                    },
                    OnChallenge = async context =>
                    {
                        var rejected = context.HttpContext.Items.ContainsKey(BrowserAdminAuthentication.RequestRejected);
                        if (!rejected && context.Request.Headers[HostAdminUi.Header] != "1") return;
                        context.HandleResponse();
                        var status = rejected ? 403 : 401;
                        context.Response.StatusCode = status;
                        if (!rejected) context.Response.Headers.WWWAuthenticate = "Bearer";
                        var code = rejected ? "csrf_rejected" : context.AuthenticateFailure is SecurityTokenExpiredException
                            ? "access_token_expired"
                            : context.Request.Headers.ContainsKey("Authorization") ? "access_token_invalid" : "access_token_missing";
                        var problem = new Microsoft.AspNetCore.Mvc.ProblemDetails
                        {
                            Status = status, Title = rejected ? "Browser request rejected." : "Access token is required or invalid.",
                            Type = "urn:hs-sql-agent:auth:" + code
                        };
                        problem.Extensions["code"] = code;
                        problem.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
                        await context.Response.WriteAsJsonAsync(problem, options: (System.Text.Json.JsonSerializerOptions?)null,
                            contentType: "application/problem+json", cancellationToken: context.HttpContext.RequestAborted);
                    },
                    OnForbidden = async context =>
                    {
                        if (context.Request.Headers[HostAdminUi.Header] != "1") return;
                        var problem = new Microsoft.AspNetCore.Mvc.ProblemDetails
                        {
                            Status = 403, Title = "Permission denied.", Type = "urn:hs-sql-agent:auth:permission_denied"
                        };
                        problem.Extensions["code"] = "permission_denied";
                        problem.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
                        await context.Response.WriteAsJsonAsync(problem, options: (System.Text.Json.JsonSerializerOptions?)null,
                            contentType: "application/problem+json", cancellationToken: context.HttpContext.RequestAborted);
                    }
                };
            })
            .AddCookie(HsSqlAgentAuthenticationSchemes.BrowserSession, cookie =>
            {
                // No JWT is stored in the browser ticket. Only a protected identity
                // and session reference; the persisted session remains authoritative.
                cookie.Cookie.Name = BrowserAdminAuthentication.CookieName(builder.PublicMountPrefix);
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                cookie.Cookie.SameSite = SameSiteMode.Strict;
                cookie.Cookie.Path = builder.PublicMountPrefix + "/api/auth/browser";
                cookie.SlidingExpiration = false;
                cookie.ExpireTimeSpan = TimeSpan.FromHours(options.BrowserSessionAbsoluteHours);
                if (isolatedDataProtectionProvider is not null)
                    cookie.DataProtectionProvider = isolatedDataProtectionProvider.Value;
                cookie.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                cookie.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
                cookie.Events.OnValidatePrincipal = async context =>
                {
                    var user = context.Principal;
                    // Only the rotation endpoint passes a previous ID to the
                    // token service, so it can detect reuse and revoke the family.
                    // Profile/logout/account-switch require the current cookie.
                    var rotating = HttpMethods.IsPost(context.Request.Method) &&
                        context.Request.Path.Equals(builder.MountPrefix + "/api/auth/browser/refresh", StringComparison.OrdinalIgnoreCase);
                    if (!BrowserAdminAuthentication.IsAllowed(context.Request) ||
                        user?.FindFirst(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Typ)?.Value != "refresh" ||
                        user.FindFirst(BrowserAdminAuthentication.RefreshIdClaim)?.Value is not { Length: > 0 } refreshId ||
                        !await BrowserAdminAuthentication.ValidateLiveSessionAsync(context.HttpContext, user,
                            builder.PublicMountPrefix, options, rotating ? null : refreshId))
                        context.RejectPrincipal();
                };
            })
            .AddCookie(HsSqlAgentAuthenticationSchemes.BrowserMfaChallenge, cookie =>
            {
                cookie.Cookie.Name = BrowserAdminAuthentication.MfaCookieName(builder.PublicMountPrefix);
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                cookie.Cookie.SameSite = SameSiteMode.Strict;
                cookie.Cookie.Path = builder.PublicMountPrefix + "/api/auth/browser";
                cookie.SlidingExpiration = false;
                cookie.ExpireTimeSpan = TimeSpan.FromMinutes(5);
                if (isolatedDataProtectionProvider is not null)
                    cookie.DataProtectionProvider = isolatedDataProtectionProvider.Value;
                cookie.Events.OnValidatePrincipal = async context =>
                {
                    var user = context.Principal;
                    if (!BrowserAdminAuthentication.IsAllowed(context.Request) ||
                        user?.FindFirst(BrowserAdminAuthentication.MountClaim)?.Value != builder.PublicMountPrefix ||
                        user?.FindFirst("typ")?.Value != "mfa" ||
                        !int.TryParse(user?.FindFirst("sub")?.Value, out var memberId) ||
                        !int.TryParse(user?.FindFirst(AuthService.SecurityVersionClaim)?.Value, out var version) ||
                        user?.FindFirst("jti")?.Value is not { Length: > 0 } jti)
                    {
                        context.RejectPrincipal();
                        return;
                    }
                    var db = context.HttpContext.RequestServices.GetRequiredService<IAuthContext>();
                    var ct = context.HttpContext.RequestAborted;
                    // Consult the durable blacklist, not a negative cache entry:
                    // the unique Jti index also fences concurrent consumption.
                    if (!await db.Members.AsNoTracking().AnyAsync(member =>
                        member.Id == memberId && member.IsActive && member.MfaEnabled &&
                        member.SecurityVersion == version, ct) ||
                        await db.TokenBlacklistEntries.AsNoTracking().AnyAsync(entry => entry.Jti == jti, ct))
                        context.RejectPrincipal();
                };
            })
            .AddCookie(HsSqlAgentAuthenticationSchemes.ExternalCookie, cookie =>
            {
                cookie.Cookie.Name = "hs-sql-agent.external";
                cookie.Cookie.HttpOnly = true;
                if (builder.MountPrefix.Length != 0)
                    cookie.Cookie.Path = builder.PublicMountPrefix + "/api/auth/oidc";
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                cookie.ExpireTimeSpan = TimeSpan.FromMinutes(10);
                if (isolatedDataProtectionProvider is not null)
                    cookie.DataProtectionProvider = isolatedDataProtectionProvider.Value;
            });

        if (options.EnterpriseIdentity.OidcEnabled)
        {
            authentication.AddOpenIdConnect(HsSqlAgentAuthenticationSchemes.Oidc, oidc =>
            {
                var source = options.EnterpriseIdentity;
                oidc.SignInScheme = HsSqlAgentAuthenticationSchemes.ExternalCookie;
                oidc.Authority = source.Authority;
                oidc.ClientId = source.ClientId;
                oidc.ClientSecret = source.ClientSecret;
                oidc.RequireHttpsMetadata = source.RequireHttpsMetadata;
                if (source.RequireHttpsMetadata)
                {
                    oidc.BackchannelHttpHandler = new OidcHttpsBackchannelHandler();
                    oidc.Events.OnRedirectToIdentityProvider = context =>
                    {
                        AuthOutboundTransportPolicy.RequireHttpsEndpoint(context.ProtocolMessage.IssuerAddress);
                        return Task.CompletedTask;
                    };
                    oidc.Events.OnRedirectToIdentityProviderForSignOut = context =>
                    {
                        if (!string.IsNullOrEmpty(context.ProtocolMessage.IssuerAddress))
                            AuthOutboundTransportPolicy.RequireHttpsEndpoint(context.ProtocolMessage.IssuerAddress);
                        return Task.CompletedTask;
                    };
                }
                oidc.ResponseType = "code";
                oidc.UsePkce = true;
                oidc.SaveTokens = false;
                oidc.CallbackPath = builder.MountPrefix + HsSqlAgentHttpPaths.OidcSignInCallback;
                if (builder.MountPrefix.Length != 0)
                {
                    // Authentication middleware may dispatch the remote handler before
                    // the modular API pipeline. Check its external path contract here too.
                    oidc.Events.OnMessageReceived = context =>
                    {
                        if (!string.Equals(context.Request.PathBase.Value ?? string.Empty,
                                builder.ExternalPathBase, StringComparison.Ordinal))
                            context.Fail("OIDC callback PathBase does not match the configured mount.");
                        return Task.CompletedTask;
                    };
                }
                oidc.Scope.Clear();
                foreach (var scope in source.Scopes) oidc.Scope.Add(scope);
                if (isolatedDataProtectionProvider is not null)
                {
                    oidc.DataProtectionProvider = isolatedDataProtectionProvider.Value;
                    oidc.StateDataFormat = new PropertiesDataFormat(
                        isolatedDataProtectionProvider.Value.CreateProtector("HsSqlAgent.Server", "OidcState", "v1"));
                }
            });
        }

        services.AddAuthorization();

        services.RemoveAll<IHsSqlAgentPermissionAuthorizer>();
        services.AddScoped<PermissionAuthorizationHandler>();
        services.AddScoped<IHsSqlAgentPermissionAuthorizer>(sp => sp.GetRequiredService<PermissionAuthorizationHandler>());
        services.AddScoped<HsSqlAgentBuiltInAuthStateFilter>();
        services.AddHostedService<TokenBlacklistCleanupService>();

        return builder;
    }

    private static X509Certificate2 LoadProtectionCertificate(DataProtectionCertificateOptions options)
    {
        try
        {
            var path = Path.GetFullPath(options.Path, AppContext.BaseDirectory);
#if NET9_0_OR_GREATER
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, options.Password, X509KeyStorageFlags.EphemeralKeySet);
#else
            var certificate = new X509Certificate2(path, options.Password, X509KeyStorageFlags.EphemeralKeySet);
#endif
            using var rsa = certificate.GetRSAPrivateKey();
            if (rsa is null)
            {
                certificate.Dispose();
                throw new CryptographicException("An RSA private key is required.");
            }
            return certificate;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Do not include certificate paths, passwords or native exception text.
            throw new InvalidOperationException("The configured Data Protection certificate could not be loaded.");
        }
    }

}
