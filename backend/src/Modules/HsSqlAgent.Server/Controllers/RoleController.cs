using Admin.Service.Interfaces;
using Auth.Service.Interfaces;
using Auth.Service.Models;
using HsSqlAgent.Server.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HsSqlAgent.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class RoleController(ILogger<RoleController> logger, IRoleService roleService, IAuditService auditService) : ControllerBase
{
    [HttpGet]
    [HasPermission("/auth/role", "view")]
    public async Task<IActionResult> GetRolesAsync()
        => Ok(await roleService.GetRolesAsync());

    [HttpPost]
    [HasPermission("/auth/role", "create")]
    public async Task<IActionResult> CreateRoleAsync([FromBody] RolePayload request)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        try
        {
            var result = await roleService.UpsertRoleAsync(null, request);
            await auditService.WriteLogAsync("role.create", request.Name, "success");
            return Ok(result);
        }
        catch (Exception ex)
        {
            var message = ex is InvalidOperationException ? ex.Message switch
            {
                "Cannot modify the built-in SuperUser role." => "Cannot modify the built-in SuperUser role.",
                "Role not found." => "Role not found.",
                "Role name already exists." => "Role name already exists.",
                _ => "Create role failed."
            } : "Create role failed.";
            logger.LogWarning("Create role failed.");
            await auditService.WriteLogAsync("role.create", request.Name, "failed", message);
            return BadRequest(message);
        }
    }

    [HttpPut("{id:int}")]
    [HasPermission("/auth/role", "edit")]
    public async Task<IActionResult> UpdateRoleAsync(int id, [FromBody] RolePayload request)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        try
        {
            var result = await roleService.UpsertRoleAsync(id, request);
            await auditService.WriteLogAsync("role.update", request.Name, "success");
            return Ok(result);
        }
        catch (Exception ex)
        {
            var message = ex is InvalidOperationException ? ex.Message switch
            {
                "Cannot modify the built-in SuperUser role." => "Cannot modify the built-in SuperUser role.",
                "Role not found." => "Role not found.",
                "Role name already exists." => "Role name already exists.",
                _ => "Update role failed."
            } : "Update role failed.";
            logger.LogWarning("Update role failed.");
            await auditService.WriteLogAsync("role.update", request.Name, "failed", message);
            return BadRequest(message);
        }
    }

    [HttpDelete("{id:int}")]
    [HasPermission("/auth/role", "delete")]
    public async Task<IActionResult> RemoveRoleAsync(int id, [FromQuery] bool force = false)
    {
        try
        {
            await roleService.RemoveRoleAsync(id, force);
            await auditService.WriteLogAsync("role.remove", id.ToString(), "success");
            return NoContent();
        }
        catch (Exception ex)
        {
            var message = ex is InvalidOperationException ? ex.Message switch
            {
                "Role Not Found" => "Role Not Found",
                "Cannot delete the built-in SuperUser role." => "Cannot delete the built-in SuperUser role.",
                _ => "Remove role failed. Review dependencies before retrying."
            } : "Remove role failed. Review dependencies before retrying.";
            logger.LogWarning("Remove role failed.");
            await auditService.WriteLogAsync("role.remove", id.ToString(), "failed", message);
            return BadRequest(message);
        }
    }

    [HttpGet("{id:int}/dependencies")]
    [HasPermission("/auth/role", "view")]
    public async Task<IActionResult> GetRoleDependenciesAsync(int id)
    {
        try { return Ok(await roleService.GetRoleDependenciesAsync(id)); }
        catch (InvalidOperationException) { return NotFound("Role Not Found"); }
    }

    [HttpGet("permission-action-templates")]
    [HasPermission("/auth/role", "view")]
    public async Task<IActionResult> GetPermissionActionTemplatesAsync()
        => Ok(await roleService.GetPermissionActionTemplatesAsync());
}
