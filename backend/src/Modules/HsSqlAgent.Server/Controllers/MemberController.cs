using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Admin.Service.Interfaces;
using Auth.Service.Interfaces;
using Auth.Service.Models;
using HsSqlAgent.Server.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HsSqlAgent.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class MemberController(
    ILogger<MemberController> logger,
    IMemberService memberService,
    IAuthService authService,
    IAuditService auditService) : ControllerBase
{
    [HttpPost]
    [HasPermission("/auth/user", "create")]
    public async Task<IActionResult> CreateMemberAsync([FromBody] CreateMemberRequest request)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        try
        {
            var memberId = await memberService.CreateMemberAsync(request);
            await auditService.WriteLogAsync("admin.users.create", request.Email, "success");
            return Ok(new { id = memberId });
        }
        catch (InvalidOperationException ex)
        {
            var message = ex.Message == "Member email already exists."
                ? "Member email already exists." : "Create user failed.";
            logger.LogWarning("Create user failed.");
            await auditService.WriteLogAsync("admin.users.create", request.Email, "failed", message);
            return BadRequest(message);
        }
        catch (ArgumentException ex)
        {
            var message = ex.Message == "One or more roles do not exist."
                ? "One or more roles do not exist." : "Invalid create user request.";
            logger.LogWarning("Invalid create user request.");
            await auditService.WriteLogAsync("admin.users.create", request.Email, "failed", message);
            return BadRequest(message);
        }
    }

    [HttpGet]
    [HasPermission("/auth/user", "view")]
    public async Task<IActionResult> GetUsersAsync([FromQuery] MemberQuery query, CancellationToken cancellationToken)
    {
        var users = await memberService.GetMembersAsync(query, cancellationToken);
        return Ok(users);
    }

    [HttpPut("{id:int}/roles")]
    [HasPermission("/auth/user", "edit")]
    public async Task<IActionResult> UpdateUserRolesAsync(
        int id,
        [FromBody] UpdateMemberRolesRequest request,
        CancellationToken cancellationToken)
    {
        var currentUserId = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (currentUserId == id.ToString())
        {
            await auditService.WriteLogAsync("admin.users.roles.update", id.ToString(), "failed", "Cannot change your own roles.");
            return BadRequest("Cannot change your own roles.");
        }

        try
        {
            var result = await memberService.UpdateMemberRolesAsync(id, request, cancellationToken);
            await auditService.WriteLogAsync("admin.users.roles.update", id.ToString(), "success");
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            var message = ex.Message switch
            {
                "Member not found." => "Member not found.",
                "At least one active SuperUser must remain." => "At least one active SuperUser must remain.",
                _ => "Update user roles failed."
            };
            logger.LogWarning("Update user roles failed.");
            await auditService.WriteLogAsync("admin.users.roles.update", id.ToString(), "failed", message);
            return message == "Member not found." ? NotFound(message) : BadRequest(message);
        }
        catch (ArgumentException ex)
        {
            var message = ex.Message == "One or more roles do not exist."
                ? "One or more roles do not exist." : "Invalid user roles request.";
            logger.LogWarning("Invalid user roles request.");
            await auditService.WriteLogAsync("admin.users.roles.update", id.ToString(), "failed", message, cancellationToken);
            return BadRequest(message);
        }
    }

    [HttpPut("{id:int}/status")]
    [HasPermission("/auth/user", "edit")]
    public async Task<IActionResult> UpdateUserStatusAsync(
        int id,
        [FromBody] UpdateMemberStatusRequest request,
        CancellationToken cancellationToken)
    {
        var currentUserId = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (currentUserId == id.ToString() && !request.IsActive)
            return BadRequest("Cannot disable yourself.");

        try
        {
            var result = await memberService.UpdateMemberStatusAsync(id, request, cancellationToken);
            await auditService.WriteLogAsync(
                "admin.users.status.update",
                id.ToString(),
                "success",
                request.IsActive ? "Account enabled" : "Account disabled",
                cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            var message = ex.Message switch
            {
                "Member not found." => "Member not found.",
                "At least one active SuperUser must remain." => "At least one active SuperUser must remain.",
                _ => "Update user status failed."
            };
            logger.LogWarning("Update user status failed.");
            await auditService.WriteLogAsync("admin.users.status.update", id.ToString(), "failed", message, cancellationToken);
            return BadRequest(message);
        }
    }

    [HttpDelete("{id:int}")]
    [HasPermission("/auth/user", "delete")]
    public async Task<IActionResult> DeleteUserAsync(int id, CancellationToken cancellationToken)
    {
        var currentUserId = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (currentUserId == id.ToString())
        {
            await auditService.WriteLogAsync("admin.users.delete", id.ToString(), "failed", "Cannot delete yourself.");
            return BadRequest("Cannot delete yourself.");
        }

        try
        {
            await memberService.DeleteMemberAsync(id, cancellationToken);
            await auditService.WriteLogAsync("admin.users.delete", id.ToString(), "success");
            return NoContent();
        }
        catch (InvalidOperationException ex)
        {
            var message = ex.Message switch
            {
                "Member not found." => "Member not found.",
                "At least one active SuperUser must remain." => "At least one active SuperUser must remain.",
                _ => "Delete user failed."
            };
            logger.LogWarning("Delete user failed.");
            await auditService.WriteLogAsync("admin.users.delete", id.ToString(), "failed", message);
            return message == "Member not found." ? NotFound(message) : BadRequest(message);
        }
    }

    [HttpDelete("{id:int}/sessions")]
    [HasPermission("/auth/user", "edit")]
    public async Task<IActionResult> RevokeUserSessionsAsync(int id, CancellationToken cancellationToken)
    {
        await authService.RevokeAllSessionsAsync(id, null, "Revoked by administrator.", cancellationToken);
        await auditService.WriteLogAsync("admin.users.sessions.revoke", id.ToString(), "success", cancellationToken: cancellationToken);
        return NoContent();
    }

    [HttpPut("{id:int}/password-change-required")]
    [HasPermission("/auth/user", "edit")]
    public async Task<IActionResult> SetPasswordChangeRequiredAsync(
        int id,
        RequirePasswordResetRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            await memberService.SetPasswordChangeRequiredAsync(id, request.Required, cancellationToken);
            await auditService.WriteLogAsync("admin.users.password-reset.require", id.ToString(), "success", cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (InvalidOperationException)
        {
            return NotFound("Member not found.");
        }
    }
}
