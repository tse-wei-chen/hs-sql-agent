using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Admin.Service.Interfaces;
using Auth.Service.Interfaces;
using Auth.Service.Data;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using Microsoft.EntityFrameworkCore;
using Auth.Service.Models;
using Auth.Service.Services;
using HsSqlAgent.Server.Attributes;
using HsSqlAgent.Server.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace HsSqlAgent.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController(
    ILogger<AuthController> logger,
    IAuthService authService,
    IMemberService memberService,
    IPasswordResetService passwordResetService,
    IEnterpriseIdentityService enterpriseIdentityService,
    IMfaService mfaService,
    IOptions<EnterpriseIdentitySettings> enterpriseIdentitySettings,
    IAuditService auditService,
    ITokenRevocationService tokenRevocationService) : ControllerBase
{
    [HttpGet("first-run")]
    [AllowAnonymous]
    public async Task<IActionResult> CheckFirstRunAsync()
        => Ok(await authService.IsFirstRunAsync());

    [HttpPost("sign-in")]
    [AllowAnonymous]
    public async Task<IActionResult> SignIn([FromBody] SignInRequest request)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        try
        {
            var result = await authService.SignInAsync(
                request,
                ipAddress: HttpContext.Connection.RemoteIpAddress?.ToString(),
                userAgent: Request.Headers.UserAgent.ToString());
            await auditService.WriteLogAsync("admin.signin", request.Email, "success");
            return Ok(result);
        }
        catch (UnauthorizedAccessException)
        {
            logger.LogWarning("Sign-in failed for user");
            await auditService.WriteLogAsync("admin.signin", request.Email, "failed", "Invalid credentials");
            return StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (ArgumentException)
        {
            const string message = "Invalid sign-in request.";
            logger.LogWarning(message);
            await auditService.WriteLogAsync("admin.signin", request.Email, "failed", message);
            return BadRequest(message);
        }
    }

    [HttpPost("sign-up")]
    [AllowAnonymous]
    public async Task<IActionResult> SignUp([FromBody] SignUpRequest request)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        try
        {
            var result = await authService.SignUpFirstAdminAsync(
                request,
                ipAddress: HttpContext.Connection.RemoteIpAddress?.ToString(),
                userAgent: Request.Headers.UserAgent.ToString());
            await auditService.WriteLogAsync("admin.signup", request.Email, "success");
            return Ok(result);
        }
        catch (ArgumentException)
        {
            const string message = "Invalid sign-up request.";
            logger.LogWarning(message);
            await auditService.WriteLogAsync("admin.signup", request.Email, "failed", message);
            return BadRequest(message);
        }
        catch (InvalidOperationException)
        {
            const string message = "Sign-up cannot be completed in the current state.";
            logger.LogWarning(message);
            await auditService.WriteLogAsync("admin.signup", request.Email, "failed", message);
            return BadRequest(message);
        }
    }

    // Explicit browser-only surface; the existing Bearer API is unchanged.
    // The cookie is a refresh credential, never a business API access credential.
    [HttpPost("browser/sign-in")]
    [AllowAnonymous]
    public async Task<IActionResult> BrowserSignIn([FromBody] SignInRequest request,
        [FromServices] IAuthContext context, [FromQuery] bool rememberMe = false,
        CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsBrowserSessionRequest(requireOrigin: true)) return BrowserAuthProblem(403, "csrf_rejected", "Browser request rejected.");

        return await CompleteBrowserAuthenticationAsync(await SignIn(request), context, rememberMe, cancellationToken);
    }

    [HttpPost("browser/sign-up")]
    [AllowAnonymous]
    public async Task<IActionResult> BrowserSignUp([FromBody] SignUpRequest request,
        [FromServices] IAuthContext context, [FromQuery] bool rememberMe = false,
        CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsBrowserSessionRequest(requireOrigin: true)) return BrowserAuthProblem(403, "csrf_rejected", "Browser request rejected.");
        return await CompleteBrowserAuthenticationAsync(await SignUp(request), context, rememberMe, cancellationToken);
    }

    [HttpPost("browser/oidc/exchange")]
    [AllowAnonymous]
    public async Task<IActionResult> BrowserExchangeOidcCodeAsync([FromBody] ExternalCodeRequest request,
        [FromServices] IAuthContext context, [FromQuery] bool rememberMe = false,
        CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsBrowserSessionRequest(requireOrigin: true)) return BrowserAuthProblem(403, "csrf_rejected", "Browser request rejected.");
        return await CompleteBrowserAuthenticationAsync(await ExchangeOidcCodeAsync(request, cancellationToken),
            context, rememberMe, cancellationToken);
    }

    [HttpPost("browser/mfa/verify")]
    [AllowAnonymous]
    public async Task<IActionResult> BrowserVerifyMfaAsync([FromBody] MfaCodeRequest request,
        [FromServices] IAuthContext context, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsBrowserSessionRequest(requireOrigin: true)) return BrowserAuthProblem(403, "csrf_rejected", "Browser request rejected.");
        var challenge = await HttpContext.AuthenticateAsync(HsSqlAgentAuthenticationSchemes.BrowserMfaChallenge);
        if (!challenge.Succeeded || challenge.Principal is null) return Unauthorized();
        HttpContext.User = challenge.Principal;
        var response = await VerifyMfaChallengeAsync(request, cancellationToken);
        if (response is not OkObjectResult { Value: AuthResult result }) return response;
        await HttpContext.SignOutAsync(HsSqlAgentAuthenticationSchemes.BrowserMfaChallenge);
        var rememberMe = challenge.Properties?.Items.TryGetValue(BrowserAdminAuthentication.RememberProperty, out var remember) == true &&
            remember == "true";
        await RevokePreviousBrowserSessionAsync(cancellationToken);
        return await IssueBrowserSessionAsync(result, context, rememberMe, cancellationToken);
    }

    private async Task<IActionResult> CompleteBrowserAuthenticationAsync(IActionResult response,
        IAuthContext context, bool rememberMe, CancellationToken cancellationToken)
    {
        if (response is not OkObjectResult { Value: AuthResult result }) return response;
        if ((result.RequiresMfa && string.IsNullOrWhiteSpace(result.MfaToken)) ||
            (!result.RequiresMfa && (string.IsNullOrEmpty(result.AccessToken) || string.IsNullOrEmpty(result.RefreshToken))))
            return Unauthorized();

        // An explicit successful login/account switch cannot leave the old
        // account's session active while a new identity is awaiting MFA.
        await RevokePreviousBrowserSessionAsync(cancellationToken);
        if (Request.Cookies.ContainsKey(BrowserAdminAuthentication.MfaCookieName(BrowserAdminAuthentication.PublicPrefix(HttpContext))))
        {
            var previous = await HttpContext.AuthenticateAsync(HsSqlAgentAuthenticationSchemes.BrowserMfaChallenge);
            if (previous.Succeeded && previous.Principal?.FindFirstValue(JwtRegisteredClaimNames.Jti) is { Length: > 0 } jti &&
                long.TryParse(previous.Principal.FindFirstValue(JwtRegisteredClaimNames.Exp), out var exp))
                await tokenRevocationService.RevokeAsync(jti, DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime, cancellationToken);
            await HttpContext.SignOutAsync(HsSqlAgentAuthenticationSchemes.BrowserMfaChallenge);
        }

        if (result.RequiresMfa)
        {
            var token = new JwtSecurityTokenHandler().ReadJwtToken(result.MfaToken!);
            var claims = token.Claims.Append(new Claim(BrowserAdminAuthentication.MountClaim,
                BrowserAdminAuthentication.PublicPrefix(HttpContext)));
            var properties = new AuthenticationProperties
            {
                IsPersistent = false,
                AllowRefresh = false,
                ExpiresUtc = new DateTimeOffset(token.ValidTo, TimeSpan.Zero)
            };
            properties.Items[BrowserAdminAuthentication.RememberProperty] = rememberMe ? "true" : "false";
            await HttpContext.SignInAsync(HsSqlAgentAuthenticationSchemes.BrowserMfaChallenge,
                new ClaimsPrincipal(new ClaimsIdentity(claims, HsSqlAgentAuthenticationSchemes.BrowserMfaChallenge)), properties);
            return Ok(new { requiresMfa = true });
        }
        return await IssueBrowserSessionAsync(result, context, rememberMe, cancellationToken);
    }

    private async Task RevokePreviousBrowserSessionAsync(CancellationToken cancellationToken)
    {
        BrowserAdminAuthentication.ClearLegacyCookie(HttpContext);
        if (!Request.Cookies.ContainsKey(BrowserAdminAuthentication.CookieName(BrowserAdminAuthentication.PublicPrefix(HttpContext))))
            return;
        var previous = await HttpContext.AuthenticateAsync(HsSqlAgentAuthenticationSchemes.BrowserSession);
        if (previous.Succeeded &&
            int.TryParse(previous.Principal?.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId) &&
            Guid.TryParse(previous.Principal?.FindFirstValue(AuthService.SessionIdClaim), out var sessionId))
            await authService.RevokeSessionAsync(memberId, sessionId, "Browser identity replaced.", cancellationToken);
        await HttpContext.SignOutAsync(HsSqlAgentAuthenticationSchemes.BrowserSession);
    }

    private async Task<IActionResult> IssueBrowserSessionAsync(AuthResult result, IAuthContext context,
        bool rememberMe, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(result.AccessToken) || string.IsNullOrEmpty(result.RefreshToken))
            return Unauthorized();

        // The protected refresh ticket carries only a session reference and refresh ID.
        // Neither JWT is returned during the initial browser sign-in.
        var jwt = new JwtSecurityTokenHandler();
        var access = jwt.ReadJwtToken(result.AccessToken);
        var refresh = jwt.ReadJwtToken(result.RefreshToken);
        var claims = BrowserRefreshClaims(refresh);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, HsSqlAgentAuthenticationSchemes.BrowserSession));
        if (!int.TryParse(principal.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId) ||
            !int.TryParse(principal.FindFirstValue(AuthService.SecurityVersionClaim), out var securityVersion) ||
            !Guid.TryParse(principal.FindFirstValue(AuthService.SessionIdClaim), out var sessionId))
            return Unauthorized();

        var now = DateTime.UtcNow;
        var options = HttpContext.RequestServices.GetRequiredService<HsSqlAgentBuiltInAuthOptions>();
        var requestedExpiry = now.Add(rememberMe ? TimeSpan.FromDays(options.BrowserRememberMeDays) :
            TimeSpan.FromHours(options.BrowserSessionAbsoluteHours));
        var expiry = requestedExpiry < refresh.ValidTo ? requestedExpiry : refresh.ValidTo;
        if (expiry <= now) return Unauthorized();
        // Keep the durable row's maximum lifetime aligned with the browser ticket.
        // Do not change the refresh hash or issue a new schema/migration.
        var updated = await context.AuthSessions.Where(session =>
            session.Id == sessionId && session.MemberId == memberId &&
            session.RevokedAt == null && session.ExpiresAt > now &&
            session.Member.IsActive && session.Member.SecurityVersion == securityVersion)
            .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.ExpiresAt,
                session => session.ExpiresAt < expiry ? session.ExpiresAt : expiry), cancellationToken);
        if (updated != 1) return Unauthorized();

        await HttpContext.SignInAsync(HsSqlAgentAuthenticationSchemes.BrowserSession, principal,
            new AuthenticationProperties
            {
                IsPersistent = rememberMe,
                AllowRefresh = false,
                ExpiresUtc = new DateTimeOffset(expiry, TimeSpan.Zero)
            });
        return Ok(new
        {
            result.UserName, result.Email, result.Roles, result.Permissions,
            requiresMfa = false,
            requiresPasswordChange = access.Claims.Any(claim => claim.Type == AuthService.PasswordChangeRequiredClaim && claim.Value == "true"),
            result.RequiresMfaEnrollment
        });
    }

    private IEnumerable<Claim> BrowserRefreshClaims(JwtSecurityToken refresh) =>
        refresh.Claims.Where(claim =>
            claim.Type is JwtRegisteredClaimNames.Sub or JwtRegisteredClaimNames.Typ or
                JwtRegisteredClaimNames.Email or JwtRegisteredClaimNames.UniqueName or ClaimTypes.Role or "role_id" or
                AuthService.SessionIdClaim or AuthService.SecurityVersionClaim or
                AuthService.PasswordChangeRequiredClaim or AuthService.MfaEnrollmentRequiredClaim)
            .Append(new Claim(BrowserAdminAuthentication.RefreshIdClaim, refresh.Id))
            .Append(new Claim(BrowserAdminAuthentication.MountClaim, BrowserAdminAuthentication.PublicPrefix(HttpContext)));

    private ObjectResult BrowserAuthProblem(int status, string code, string title)
    {
        var problem = new ProblemDetails { Status = status, Title = title, Type = "urn:hs-sql-agent:auth:" + code };
        problem.Extensions["code"] = code;
        problem.Extensions["traceId"] = HttpContext.TraceIdentifier;
        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }

    private async Task<IActionResult> RejectBrowserRefreshAsync()
    {
        // HttpOnly credentials can only be removed by the server. Do not
        // clear cookies for CSRF rejection or transient server failures.
        await HttpContext.SignOutAsync(HsSqlAgentAuthenticationSchemes.BrowserSession);
        return BrowserAuthProblem(401, "refresh_token_invalid", "Browser refresh credential is no longer valid.");
    }

    [HttpPost("browser/refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> BrowserRefreshAsync(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsBrowserSessionRequest(requireOrigin: true))
            return BrowserAuthProblem(403, "csrf_rejected", "Browser request rejected.");

        BrowserAdminAuthentication.ClearLegacyCookie(HttpContext);
        var ticket = await HttpContext.AuthenticateAsync(HsSqlAgentAuthenticationSchemes.BrowserSession);
        var principal = ticket.Principal;
        if (!ticket.Succeeded || principal is null ||
            principal.FindFirstValue(JwtRegisteredClaimNames.Sub) is not { Length: > 0 } id ||
            !int.TryParse(principal.FindFirstValue(AuthService.SecurityVersionClaim), out var securityVersion) ||
            !Guid.TryParse(principal.FindFirstValue(AuthService.SessionIdClaim), out var sessionId) ||
            principal.FindFirstValue(BrowserAdminAuthentication.RefreshIdClaim) is not { Length: > 0 } refreshId ||
            ticket.Properties?.ExpiresUtc is not { } expires)
            return await RejectBrowserRefreshAsync();

        AuthResult result;
        try
        {
            result = await authService.RefreshBrowserTokenAsync(id, securityVersion, sessionId, refreshId,
                BrowserAdminAuthentication.PublicPrefix(HttpContext), cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return await RejectBrowserRefreshAsync();
        }
        catch (NotSupportedException)
        {
            return BrowserAuthProblem(501, "browser_refresh_not_supported", "The configured authentication service does not support browser refresh.");
        }

        var jwt = new JwtSecurityTokenHandler();
        var access = jwt.ReadJwtToken(result.AccessToken!);
        var refresh = jwt.ReadJwtToken(result.RefreshToken!);
        await HttpContext.SignInAsync(HsSqlAgentAuthenticationSchemes.BrowserSession,
            new ClaimsPrincipal(new ClaimsIdentity(BrowserRefreshClaims(refresh), HsSqlAgentAuthenticationSchemes.BrowserSession)),
            new AuthenticationProperties
            {
                IsPersistent = ticket.Properties!.IsPersistent,
                AllowRefresh = false,
                ExpiresUtc = expires
            });
        return Ok(new
        {
            result.AccessToken,
            userId = int.Parse(id, System.Globalization.CultureInfo.InvariantCulture),
            sessionId,
            result.UserName, result.Email, result.Roles, result.Permissions,
            requiresMfa = false,
            requiresPasswordChange = access.Claims.Any(claim => claim.Type == AuthService.PasswordChangeRequiredClaim && claim.Value == "true"),
            result.RequiresMfaEnrollment
        });
    }

    [HttpGet("browser/session")]
    [BrowserSessionAuthorize]
    public async Task<IActionResult> BrowserSessionAsync([FromServices] IAuthContext context, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsBrowserSessionRequest(requireOrigin: false)) return StatusCode(StatusCodes.Status403Forbidden);
        if (!TryGetSessionIdentity(out var memberId, out _)) return Unauthorized();
        var account = await memberService.GetAccountAsync(memberId, cancellationToken);
        var roleIds = User.FindAll("role_id").Select(claim => int.TryParse(claim.Value, out var id) ? id : 0)
            .Where(id => id > 0).Distinct().ToArray();
        var permissions = await AuthService.GetPermissionGrantsAsync(context, roleIds, cancellationToken);
        return Ok(new
        {
            userName = account.Username,
            email = account.Mail,
            roles = User.FindAll(ClaimTypes.Role).Select(claim => claim.Value).ToArray(),
            permissions,
            requiresMfa = false,
            requiresPasswordChange = User.FindFirstValue(AuthService.PasswordChangeRequiredClaim) == "true",
            requiresMfaEnrollment = User.FindFirstValue(AuthService.MfaEnrollmentRequiredClaim) == "true"
        });
    }

    [HttpPost("browser/sign-out")]
    [AllowAnonymous]
    public async Task<IActionResult> BrowserSignOutAsync(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsBrowserSessionRequest(requireOrigin: true)) return BrowserAuthProblem(403, "csrf_rejected", "Browser request rejected.");
        BrowserAdminAuthentication.ClearLegacyCookie(HttpContext);
        var ticket = await HttpContext.AuthenticateAsync(HsSqlAgentAuthenticationSchemes.BrowserSession);
        if (!ticket.Succeeded || ticket.Principal is null)
            return await RejectBrowserRefreshAsync();
        HttpContext.User = ticket.Principal;
        if (!TryGetSessionIdentity(out var memberId, out var sessionId))
            return await RejectBrowserRefreshAsync();
        await authService.RevokeSessionAsync(memberId, sessionId, "Browser session signed out.", cancellationToken);
        await HttpContext.SignOutAsync(HsSqlAgentAuthenticationSchemes.BrowserSession);
        await auditService.WriteLogAsync("admin.signout", memberId.ToString(), "success", cancellationToken: cancellationToken);
        return NoContent();
    }

    private bool IsBrowserSessionRequest(bool requireOrigin) =>
        BrowserAdminAuthentication.IsBrowserRequest(Request, requireOrigin);

    [RefreshAuthorize]
    [HttpPost("refresh-token")]
    public async Task<IActionResult> RefreshTokenAsync(CancellationToken cancellationToken)
    {
        if (User.FindFirstValue(JwtRegisteredClaimNames.Sub) is var id && string.IsNullOrWhiteSpace(id))
            return Unauthorized("User ID is required.");
        if (!int.TryParse(User.FindFirstValue(AuthService.SecurityVersionClaim), out var securityVersion))
            return Unauthorized("Security version is required.");
        if (!Guid.TryParse(User.FindFirstValue(AuthService.SessionIdClaim), out var sessionId))
            return Unauthorized("Session ID is required.");
        var refreshTokenId = User.FindFirstValue(JwtRegisteredClaimNames.Jti);
        if (string.IsNullOrWhiteSpace(refreshTokenId))
            return Unauthorized("Refresh token ID is required.");
        try
        {
            var result = await authService.RefreshTokenAsync(id, securityVersion, sessionId, refreshTokenId, cancellationToken);
            return Ok(result);
        }
        catch (UnauthorizedAccessException)
        {
            const string message = "Session is no longer valid.";
            logger.LogWarning("Token refresh failed");
            await auditService.WriteLogAsync(
                "admin.sessions.refresh-rejected",
                id,
                "failed",
                message,
                cancellationToken);
            return Unauthorized(new { code = "session_invalid", message });
        }
        catch (ArgumentException)
        {
            logger.LogWarning("Invalid token refresh request.");
            return BadRequest("Invalid token refresh request.");
        }
    }

    [AccessAuthorize]
    [HttpPost("sign-out")]
    public async Task<IActionResult> SignOutAsync([FromBody] SignOutRequest? request)
    {
        var memberIdClaim = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        var sessionIdClaim = User.FindFirstValue(AuthService.SessionIdClaim);
        if (int.TryParse(memberIdClaim, out var memberId) && Guid.TryParse(sessionIdClaim, out var sessionId))
            await authService.RevokeSessionAsync(memberId, sessionId, "User signed out.");

        var accessJti = User.FindFirstValue(JwtRegisteredClaimNames.Jti);

        if (!string.IsNullOrWhiteSpace(accessJti))
        {
            var expClaim = User.FindFirstValue(JwtRegisteredClaimNames.Exp);
            if (long.TryParse(expClaim, out var expUnix))
            {
                var expDate = DateTimeOffset.FromUnixTimeSeconds(expUnix).UtcDateTime;
                await tokenRevocationService.RevokeAsync(accessJti, expDate);
            }
        }

        if (!string.IsNullOrWhiteSpace(request?.RefreshToken))
        {
            try
            {
                var handler = new JwtSecurityTokenHandler();
                var refreshToken = handler.ReadJwtToken(request.RefreshToken);
                var refreshJti = refreshToken.Claims
                    .FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.Jti)?.Value;

                if (!string.IsNullOrWhiteSpace(refreshJti))
                {
                    await tokenRevocationService.RevokeAsync(refreshJti, refreshToken.ValidTo);
                }
            }
            catch (ArgumentException)
            {
                logger.LogWarning("Invalid refresh token provided during sign-out.");
            }
        }

        await auditService.WriteLogAsync("admin.signout", User.FindFirstValue(JwtRegisteredClaimNames.Email) ?? "unknown", "success");
        return Ok();
    }

    [AccessAuthorize]
    [HttpGet("sessions")]
    public async Task<IActionResult> GetSessionsAsync(CancellationToken cancellationToken)
    {
        if (!TryGetSessionIdentity(out var memberId, out var sessionId)) return Unauthorized();
        return Ok(await authService.GetSessionsAsync(memberId, sessionId, cancellationToken));
    }

    [AccessAuthorize]
    [HttpDelete("sessions/{sessionId:guid}")]
    public async Task<IActionResult> RevokeSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        if (!TryGetSessionIdentity(out var memberId, out _)) return Unauthorized();
        try
        {
            await authService.RevokeSessionAsync(memberId, sessionId, "Revoked by user.", cancellationToken);
            await auditService.WriteLogAsync("admin.sessions.revoke", sessionId.ToString(), "success", cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (InvalidOperationException)
        {
            return NotFound("Session not found.");
        }
    }

    [AccessAuthorize]
    [HttpDelete("sessions")]
    public async Task<IActionResult> RevokeOtherSessionsAsync(CancellationToken cancellationToken)
    {
        if (!TryGetSessionIdentity(out var memberId, out var sessionId)) return Unauthorized();
        await authService.RevokeAllSessionsAsync(memberId, sessionId, "Other sessions revoked by user.", cancellationToken);
        await auditService.WriteLogAsync("admin.sessions.revoke-others", memberId.ToString(), "success", cancellationToken: cancellationToken);
        return NoContent();
    }

    private bool TryGetSessionIdentity(out int memberId, out Guid sessionId)
    {
        var hasMember = int.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out memberId);
        var hasSession = Guid.TryParse(User.FindFirstValue(AuthService.SessionIdClaim), out sessionId);
        return hasMember && hasSession;
    }

    [AllowAnonymous]
    [HttpGet("oidc/status")]
    public IActionResult GetOidcStatus()
        => Ok(new { enabled = enterpriseIdentitySettings.Value.OidcEnabled });

    [AllowAnonymous]
    [HttpGet("oidc/login")]
    public IActionResult OidcLogin()
    {
        if (!enterpriseIdentitySettings.Value.OidcEnabled) return NotFound("OIDC is not enabled.");
        return Challenge(new AuthenticationProperties
        {
            RedirectUri = Url.RouteUrl("HsSqlAgent.OidcCallback") ?? throw new InvalidOperationException("OIDC callback route is not mapped.")
        }, HsSqlAgentAuthenticationSchemes.Oidc);
    }

    [ExternalLoginAuthorize]
    [HttpGet("oidc/callback", Name = "HsSqlAgent.OidcCallback")]
    public async Task<IActionResult> OidcCallbackAsync(CancellationToken cancellationToken)
    {
        var settings = enterpriseIdentitySettings.Value;
        var subject = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        var email = User.FindFirstValue(settings.EmailClaim) ?? User.FindFirstValue(ClaimTypes.Email);
        var name = User.FindFirstValue(settings.NameClaim) ?? User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email))
            return Unauthorized("OIDC provider did not return required subject and email claims.");
        if (settings.RequireVerifiedEmail &&
            !string.Equals(User.FindFirstValue(settings.EmailVerifiedClaim), "true", StringComparison.OrdinalIgnoreCase))
            return Unauthorized("OIDC provider did not verify the email address.");
        var externalRoles = User.FindAll(settings.RoleClaim).Concat(User.FindAll(ClaimTypes.Role))
            .Select(x => x.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var code = await enterpriseIdentityService.CreateExternalLoginCodeAsync(
            "oidc", subject, email, name, externalRoles, cancellationToken);
        await HttpContext.SignOutAsync(HsSqlAgentAuthenticationSchemes.ExternalCookie);
        var separator = settings.FrontendCallbackUrl.Contains('?') ? '&' : '?';
        return Redirect($"{settings.FrontendCallbackUrl}{separator}code={Uri.EscapeDataString(code)}");
    }

    [AllowAnonymous]
    [HttpPost("oidc/exchange")]
    public async Task<IActionResult> ExchangeOidcCodeAsync(ExternalCodeRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var result = await enterpriseIdentityService.ExchangeExternalLoginCodeAsync(
                request.Code,
                cancellationToken,
                HttpContext.Connection.RemoteIpAddress?.ToString(),
                Request.Headers.UserAgent.ToString());
            await auditService.WriteLogAsync("admin.signin.oidc", result.Email ?? "external", "success", cancellationToken: cancellationToken);
            return Ok(result);
        }
        catch (UnauthorizedAccessException)
        {
            logger.LogWarning("OIDC exchange failed.");
            return Unauthorized(new { code = "external_login_invalid", message = "External login code is invalid or expired." });
        }
    }

    [AccessAuthorize]
    [HttpGet("mfa/status")]
    public async Task<IActionResult> GetMfaStatusAsync(CancellationToken cancellationToken)
    {
        if (!int.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId)) return Unauthorized();
        return Ok(await mfaService.GetStatusAsync(memberId, cancellationToken));
    }

    [AccessAuthorize]
    [HttpPost("mfa/setup")]
    public async Task<IActionResult> BeginMfaSetupAsync(CancellationToken cancellationToken)
    {
        if (!int.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId)) return Unauthorized();
        try { return Ok(await mfaService.BeginSetupAsync(memberId, cancellationToken)); }
        catch (InvalidOperationException) { return BadRequest("MFA setup could not be started."); }
    }

    [AccessAuthorize]
    [HttpPost("mfa/confirm")]
    public async Task<IActionResult> ConfirmMfaSetupAsync(MfaCodeRequest request, CancellationToken cancellationToken)
    {
        if (!int.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId)) return Unauthorized();
        try
        {
            var recoveryCodes = await mfaService.ConfirmSetupAsync(memberId, request.Code, cancellationToken);
            await auditService.WriteLogAsync("admin.account.mfa.enable", memberId.ToString(), "success", cancellationToken: cancellationToken);
            return Ok(new { recoveryCodes });
        }
        catch (ArgumentException) { return BadRequest("Invalid authenticator code."); }
    }

    [AccessAuthorize]
    [HttpPost("mfa/disable")]
    public async Task<IActionResult> DisableMfaAsync(MfaCodeRequest request, CancellationToken cancellationToken)
    {
        if (!int.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId)) return Unauthorized();
        try
        {
            await mfaService.DisableAsync(memberId, request.Code, cancellationToken);
            await auditService.WriteLogAsync("admin.account.mfa.disable", memberId.ToString(), "success", cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (ArgumentException) { return BadRequest("Invalid authenticator or recovery code."); }
    }

    [MfaChallengeAuthorize]
    [HttpPost("mfa/verify")]
    public async Task<IActionResult> VerifyMfaChallengeAsync(MfaCodeRequest request, CancellationToken cancellationToken)
    {
        if (!int.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId) ||
            !int.TryParse(User.FindFirstValue(AuthService.SecurityVersionClaim), out var securityVersion)) return Unauthorized();
        if (!await mfaService.VerifyAsync(memberId, request.Code, cancellationToken))
            return Unauthorized(new { code = "mfa_invalid", message = "Invalid authenticator or recovery code." });
        var challengeJti = User.FindFirstValue(JwtRegisteredClaimNames.Jti);
        var challengeExp = User.FindFirstValue(JwtRegisteredClaimNames.Exp);
        if (string.IsNullOrWhiteSpace(challengeJti) || !long.TryParse(challengeExp, out var challengeExpUnix)) return Unauthorized();
        await tokenRevocationService.RevokeAsync(
            challengeJti,
            DateTimeOffset.FromUnixTimeSeconds(challengeExpUnix).UtcDateTime,
            cancellationToken);
        var result = await authService.CompleteMfaSignInAsync(
            memberId,
            securityVersion,
            cancellationToken,
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            Request.Headers.UserAgent.ToString());
        await auditService.WriteLogAsync("admin.signin.mfa", memberId.ToString(), "success", cancellationToken: cancellationToken);
        return Ok(result);
    }

    [AllowAnonymous]
    [HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await passwordResetService.RequestAsync(request, cancellationToken);
        }
        catch (Exception)
        {
            logger.LogWarning("Password reset delivery failed.");
        }
        return Accepted(new { message = "If the account exists, password reset instructions will be sent." });
    }

    [AllowAnonymous]
    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPasswordAsync(ResetPasswordRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await passwordResetService.ResetAsync(request, cancellationToken);
            await auditService.WriteLogAsync("admin.account.password.reset", "password-reset", "success", cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (ArgumentException)
        {
            return BadRequest("Password reset token is invalid or expired.");
        }
    }

    [AccessAuthorize]
    [HttpGet("account")]
    public async Task<IActionResult> GetAccountAsync(CancellationToken cancellationToken)
    {
        if (!int.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId)) return Unauthorized();
        return Ok(await memberService.GetAccountAsync(memberId, cancellationToken));
    }

    [AccessAuthorize]
    [HttpPut("account")]
    public async Task<IActionResult> UpdateAccountAsync(UpdateAccountRequest request, CancellationToken cancellationToken)
    {
        if (!int.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId)) return Unauthorized();
        try
        {
            var result = await memberService.UpdateAccountAsync(memberId, request, cancellationToken);
            await auditService.WriteLogAsync("admin.account.update", memberId.ToString(), "success", cancellationToken: cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException)
        {
            return BadRequest("Account could not be updated. Check whether the email is already in use.");
        }
    }

    [AccessAuthorize]
    [HttpPut("account/password")]
    public async Task<IActionResult> ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        if (!int.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId)) return Unauthorized();
        try
        {
            await memberService.ChangePasswordAsync(memberId, request, cancellationToken);
            await auditService.WriteLogAsync("admin.account.password.change", memberId.ToString(), "success", cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (UnauthorizedAccessException)
        {
            return BadRequest("Current password is incorrect.");
        }
        catch (ArgumentException)
        {
            return BadRequest("New password does not meet the password change requirements.");
        }
    }
}
