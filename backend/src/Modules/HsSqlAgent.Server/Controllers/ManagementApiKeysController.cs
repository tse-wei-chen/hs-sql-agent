using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Services;
using Microsoft.AspNetCore.Mvc;
using Admin.Service.Interfaces;

namespace HsSqlAgent.Server.Controllers;

/// <summary>Human-admin only. Management keys cannot issue, rotate or revoke other management keys.</summary>
[ApiController]
[Route("api/runtime/management-api-keys")]
public sealed class ManagementApiKeysController(
    IManagementApiKeyService keys, IAuditService audit) : ControllerBase
{
    // Reuse existing security.edit permission; do not introduce separate authentication/role seed requirements.
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<ManagementApiKeyView>), StatusCodes.Status200OK)]
    [HasPermission("/runtime/security", "edit")]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Ok(await keys.ListAsync(cancellationToken));

    [HttpGet("permissions")]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status200OK)]
    [HasPermission("/runtime/security", "edit")]
    public IActionResult Permissions() => Ok(ManagementApiKeyPermissions.Grantable);

    [HttpPost]
    [ProducesResponseType(typeof(IssuedManagementApiKey), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [HasPermission("/runtime/security", "edit")]
    public async Task<IActionResult> Issue([FromBody] ManagementApiKeyRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var result = await keys.IssueAsync(request, Actor(), cancellationToken);
            await audit.WriteLogAsync("management-api-key.issued", result.Key.Id.ToString(),
                "success", $"Prefix: {result.Key.KeyPrefix}", cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            var message = ex.Message switch
            {
                "Key name must have between 1 and 100 characters." => "Key name must have between 1 and 100 characters.",
                "Every selected database must exist." => "Every selected database must exist.",
                "Expiry must be in the future and within 365 days." => "Expiry must be in the future and within 365 days.",
                "At least one permission is required." => "At least one permission is required.",
                "Permissions must be explicitly selected from the Management API catalog." => "Permissions must be explicitly selected from the Management API catalog.",
                "Select either explicit global access or 1–100 database IDs, never both." => "Select either explicit global access or 1–100 database IDs, never both.",
                "Database-scoped keys support database and semantic reads and Custom Tool GitOps plan/apply permissions." => "Database-scoped keys support database and semantic reads and Custom Tool GitOps plan/apply permissions.",
                "MCP delegation requires an explicit bounded grant." => "MCP delegation requires an explicit bounded grant.",
                "Database-scoped permission is not supported by this grant." => "Database-scoped permission is not supported by this grant.",
                "Management grant exceeds its storage limit." => "Management grant exceeds its storage limit.",
                _ => "Management key request is invalid."
            };
            return BadRequest(new { error = message });
        }
    }

    [HttpPost("{id:int}/rotate")]
    [ProducesResponseType(typeof(IssuedManagementApiKey), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [HasPermission("/runtime/security", "edit")]
    public async Task<IActionResult> Rotate(int id, CancellationToken cancellationToken)
    {
        try
        {
            var result = await keys.RotateAsync(id, Actor(), cancellationToken);
            if (result is null) return NotFound();
            await audit.WriteLogAsync("management-api-key.rotated", id.ToString(), "success",
                $"Replacement key: {result.Key.Id}", cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            var message = ex.Message switch
            {
                "Only active keys can be rotated." => "Only active keys can be rotated.",
                "Management key requires explicit reissue with a valid resource scope." => "Management key requires explicit reissue with a valid resource scope.",
                "Management key changed concurrently. Reload its current state." => "Management key changed concurrently. Reload its current state.",
                _ => "Management key could not be rotated. Reload its current state."
            };
            return Conflict(new { error = message });
        }
    }

    [HttpPost("{id:int}/revoke")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [HasPermission("/runtime/security", "edit")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Revoke(int id, CancellationToken cancellationToken)
    {
        try
        {
            if (!await keys.RevokeAsync(id, Actor(), cancellationToken)) return NotFound();
            await audit.WriteLogAsync("management-api-key.revoked", id.ToString(), "success",
                cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (InvalidOperationException)
        {
            return Conflict(new { error = "Management key could not be revoked. Reload its current state." });
        }
    }

    private string? Actor() => User.FindFirstValue(JwtRegisteredClaimNames.Sub)
        ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
}
