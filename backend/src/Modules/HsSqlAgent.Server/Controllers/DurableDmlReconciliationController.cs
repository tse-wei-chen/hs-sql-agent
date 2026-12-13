using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HsSqlAgent.Server.Controllers;

/// <summary>
/// Operator-only confirmation of already-consumed, uncertain approvals.
/// No endpoint here can execute SQL or turn an approval back into Pending.
/// Management API keys cannot acquire /runtime/security.edit.
/// </summary>
[ApiController]
[Route("api/runtime/dml-approvals/reconciliation")]
public sealed class DurableDmlReconciliationController(
    DurableDmlReconciliationService reconciliation,
    DurableDmlWitnessVerificationService witnessInspection) : ControllerBase
{
    [HttpGet]
    [HasPermission("/runtime/security", "edit")]
    [ProducesResponseType(typeof(IReadOnlyList<DurableDmlReconciliationItem>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100)
            return BadRequest(new { error = "Limit must be between 1 and 100." });
        Response.Headers.CacheControl = "no-store";
        return Ok(await reconciliation.ListAsync(limit, cancellationToken));
    }

    [HttpGet("{requestId}/witness")]
    [HasPermission("/runtime/security", "edit")]
    [ProducesResponseType(typeof(DmlTargetCommitWitnessInspection), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> InspectWitness(
        string requestId, CancellationToken cancellationToken)
    {
        // Witness lookup is read-only but can reach a target DB using privileged
        // server credentials. Restrict to a human Security editor as well as
        // the permission attribute (management keys are not grantable).
        if (User.FindFirst("hsa_actor_type")?.Value == "management-api-key")
            return Forbid();
        try
        {
            Response.Headers.CacheControl = "no-store";
            var result = await witnessInspection.InspectAsync(requestId, cancellationToken);
            return result is null ? NotFound() : Ok(result);
        }
        catch (ArgumentException) { return BadRequest(new { error = "Approval witness inspection request is invalid." }); }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message == "Only uncertain consumed approvals support independent witness inspection."
                ? "Only uncertain consumed approvals support independent witness inspection."
                : "Witness inspection could not be completed. Reload the approval state." });
        }
    }

    [HttpPost("{requestId}/resolve")]
    [HasPermission("/runtime/security", "edit")]
    [ProducesResponseType(typeof(DurableDmlReconciliationItem), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Resolve(
        string requestId,
        [FromBody] DurableDmlReconciliationRequest request,
        CancellationToken cancellationToken)
    {
        var actor = User.FindFirstValue(JwtRegisteredClaimNames.Sub)
            ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actor)
            || User.FindFirst("hsa_actor_type")?.Value == "management-api-key")
            return Forbid();

        try
        {
            var result = await reconciliation.ReconcileAsync(
                requestId, request, actor, cancellationToken);
            if (result is null) return NotFound();
            Response.Headers.CacheControl = "no-store";
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            var message = ex.Message switch
            {
                "An evidence reference (up to 256 characters) and a note (up to 700 characters) are required." => "An evidence reference (up to 256 characters) and a note (up to 700 characters) are required.",
                "ExpectedUpdatedAt is required." => "ExpectedUpdatedAt is required.",
                "ExpectedUpdatedAt must carry an explicit UTC marker or offset, not a timezone-ambiguous local timestamp." => "ExpectedUpdatedAt must carry an explicit UTC marker or offset, not a timezone-ambiguous local timestamp.",
                "Only terminal uncertain approvals can be resolved. Executing requires independently proven worker quiescence." => "Only terminal uncertain approvals can be resolved. Executing requires independently proven worker quiescence.",
                "Resolution must be committed, not_committed or indeterminate." => "Resolution must be committed, not_committed or indeterminate.",
                "The reconciliation attestation is too long." => "The reconciliation attestation is too long.",
                _ => "Approval reconciliation request is invalid."
            };
            return BadRequest(new { error = message });
        }
        catch (DbUpdateConcurrencyException) { return Conflict(new { error = "Approval was changed by another operation. Reload and review before retrying reconciliation." }); }
        catch (InvalidOperationException ex)
        {
            var message = ex.Message switch
            {
                "Approval state changed since inspection; reload before reconciling." => "Approval state changed since inspection; reload before reconciling.",
                "Only terminal uncertain approvals can be reconciled; Executing requires a separate worker-fencing proof." => "Only terminal uncertain approvals can be reconciled; Executing requires a separate worker-fencing proof.",
                "The target database COMMIT is already confirmed. This approval cannot be attested as not committed or indeterminate." => "The target database COMMIT is already confirmed. This approval cannot be attested as not committed or indeterminate.",
                "An independently matching target COMMIT witness exists. This approval cannot be attested as not committed or indeterminate." => "An independently matching target COMMIT witness exists. This approval cannot be attested as not committed or indeterminate.",
                "Approval state changed during witness inspection. Reload before reconciling." => "Approval state changed during witness inspection. Reload before reconciling.",
                _ => "Approval reconciliation could not be completed. Reload and review the approval before retrying reconciliation."
            };
            return Conflict(new { error = message });
        }
    }
}
