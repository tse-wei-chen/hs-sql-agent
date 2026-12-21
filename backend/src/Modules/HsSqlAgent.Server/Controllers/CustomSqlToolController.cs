using HsSqlAgent.Provider.Abstractions;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Admin.Service.Data;
using Admin.Service.Data.Entites;
using Admin.Service.Interfaces;
using Admin.Service.Models;
using Common.Interfaces;
using HsSqlCore.Compiler;
using HsSqlCore.Compiler.SqlParsing;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Models;
using HsSqlAgent.Server.Services;
using HsSqlAgent.Server.Tools;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SqlAgent.Service.Factories;

namespace HsSqlAgent.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class CustomSqlToolController : ControllerBase
{
    private readonly ICustomSqlToolService toolService;
    private readonly IAuditService auditService;
    private readonly ISqlCompileEvidenceObserver? compileEvidenceObserver;
    private readonly TypedDmlRuntime? typedDmlRuntime;

    // Preserve the existing CLR constructor for embedders.
    public CustomSqlToolController(
        ICustomSqlToolService toolService,
        IAuditService auditService,
        ISqlCompileEvidenceObserver? compileEvidenceObserver)
        : this(toolService, auditService, compileEvidenceObserver, null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public CustomSqlToolController(
        ICustomSqlToolService toolService,
        IAuditService auditService,
        ISqlCompileEvidenceObserver? compileEvidenceObserver = null,
        TypedDmlRuntime? typedDmlRuntime = null)
    {
        this.toolService = toolService;
        this.auditService = auditService;
        this.compileEvidenceObserver = compileEvidenceObserver;
        this.typedDmlRuntime = typedDmlRuntime;
    }

    [ManagementApiOperation]
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<CustomSqlTool>), StatusCodes.Status200OK)]
    [HasPermission("/runtime/custom-tools", "view")]
    public async Task<IActionResult> GetAllTools()
        => Ok(await toolService.GetAllToolsAsync());

    [ManagementApiOperation]
    [HttpGet("{id}")]
    [ProducesResponseType(typeof(CustomSqlTool), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [HasPermission("/runtime/custom-tools", "view")]
    public async Task<IActionResult> GetTool(int id)
    {
        var tool = await toolService.GetToolByIdAsync(id);
        return tool == null ? NotFound() : Ok(tool);
    }

    [ManagementApiOperation]
    [HttpGet("templates")]
    [ProducesResponseType(typeof(IReadOnlyList<CustomToolTemplateDefinition>), StatusCodes.Status200OK)]
    [HasPermission("/runtime/custom-tools", "view")]
    public IActionResult GetTemplates()
        => Ok(CustomToolTemplateDefinition.GetCatalog());

    [ManagementApiOperation]
    [HttpGet("{id:int}/export")]
    [ProducesResponseType(typeof(PortableCustomToolDefinition), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [HasPermission("/runtime/custom-tools", "view")]
    public async Task<IActionResult> Export(int id, [FromQuery] int? revisionId, CancellationToken cancellationToken)
    {
        var tool = await toolService.GetToolByIdAsync(id);
        if (tool == null) return NotFound();
        if (revisionId.HasValue)
        {
            var revision = (await toolService.GetRevisionsAsync(id, cancellationToken))
                .FirstOrDefault(x => x.Id == revisionId.Value);
            if (revision == null) return NotFound();
            tool = new CustomSqlTool
            {
                Name = revision.Name, Description = revision.Description, Type = revision.Type,
                SqlTemplate = revision.SqlTemplate, ParametersJson = revision.ParametersJson
            };
        }

        try
        {
            var definition = PortableCustomToolDefinition.FromTool(tool);
            Response.Headers.CacheControl = "no-store";
            return Ok(definition);
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException or ArgumentException)
        {
            return BadRequest(new { error = "The saved definition cannot be exported in portable format version 1." });
        }
    }

    [ManagementApiOperation]
    [HttpPost("import")]
    [RequestSizeLimit(2 * 1024 * 1024)]
    [ProducesResponseType(typeof(CustomSqlTool), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [HasPermission("/runtime/custom-tools", "create")]
    public async Task<IActionResult> Import(
        [FromBody] ImportCustomToolRequest request,
        [FromServices] ISecurityPolicyRuntimeState securityPolicyRuntimeState,
        [FromServices] IDbManagementService dbManagementService,
        CancellationToken cancellationToken)
    {
        if (request.DbManagementId <= 0 || request.Definition == null)
            return BadRequest(new { error = "A destination database and portable definition are required." });
        CustomSqlTool draft;
        try
        {
            draft = request.Definition.ToDraft(request.DbManagementId);
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException or ArgumentException)
        {
            return BadRequest(new { error = "Invalid or unsupported portable tool definition." });
        }
        var validationError = await ValidateDefinitionAsync(draft, securityPolicyRuntimeState.GetCurrent(),
            dbManagementService, compileEvidenceObserver, cancellationToken);
        if (validationError != null) return BadRequest(validationError);

        // Creating a new draft is the only mutation. No imported IDs, grants,
        // lifecycle state, execution, or publication are accepted.
        var created = await toolService.CreateToolAsync(draft);
        await auditService.WriteLogAsync("tool.custom.imported", created.Id.ToString(), "success",
            $"Name: {created.Name}; DB: {created.DbManagementId}");
        return CreatedAtAction(nameof(GetTool), new { id = created.Id }, created);
    }

    [ManagementApiOperation(ScopedGitOps = true)]
    [HttpPost("{id:int}/gitops/plan")]
    [RequestSizeLimit(2 * 1024 * 1024)]
    [ProducesResponseType(typeof(CustomToolGitOpsPlan), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [HasPermission("/runtime/custom-tools", "view")]
    public Task<IActionResult> PlanGitOps(
        int id, [FromBody] CustomToolGitOpsRequest request,
        [FromServices] IAdminContext context,
        [FromServices] ISecurityPolicyRuntimeState policy,
        [FromServices] IDbManagementService databases,
        CancellationToken cancellationToken)
        => ReconcileDraftAsync(id, request, context, policy, databases, false, cancellationToken);

    [ManagementApiOperation(ScopedGitOps = true)]
    [HttpPost("{id:int}/gitops/apply")]
    [RequestSizeLimit(2 * 1024 * 1024)]
    [ProducesResponseType(typeof(CustomToolGitOpsPlan), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [HasPermission("/runtime/custom-tools", "edit")]
    public Task<IActionResult> ApplyGitOps(
        int id, [FromBody] CustomToolGitOpsRequest request,
        [FromServices] IAdminContext context,
        [FromServices] ISecurityPolicyRuntimeState policy,
        [FromServices] IDbManagementService databases,
        CancellationToken cancellationToken)
        => ReconcileDraftAsync(id, request, context, policy, databases, true, cancellationToken);

    private async Task<IActionResult> ReconcileDraftAsync(
        int id, CustomToolGitOpsRequest request, IAdminContext context,
        ISecurityPolicyRuntimeState policy, IDbManagementService databases,
        bool apply, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (request.DbManagementId <= 0 || request.Definition == null ||
            (apply && (request.PlanToken == null || request.PlanToken.Length != 64)))
            return BadRequest(new { error = "An explicit destination, definition and (for apply) reviewed plan token are required." });

        var scoped = HttpContext.Items.TryGetValue(typeof(ValidManagementApiKey), out var authority)
            ? authority as ValidManagementApiKey : null;
        if (scoped != null && !scoped.DatabaseIds.Contains(request.DbManagementId))
            return StatusCode(StatusCodes.Status403Forbidden);

        var query = context.CustomSqlTools.AsNoTracking();
        if (scoped != null)
            query = query.Include(x => x.PublishedRevision);
        var current = await query.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        // Authorize the persisted resource before returning binding mismatch,
        // draft content, or even the published revision identifier.
        if (scoped != null &&
            (current is null || current.DbManagementId is not int currentDbId ||
             !scoped.DatabaseIds.Contains(currentDbId) ||
             (current.PublishedRevisionId.HasValue &&
              (current.PublishedRevision is not { } revision ||
               revision.CustomSqlToolId != current.Id ||
               !scoped.DatabaseIds.Contains(revision.DbManagementId)))))
            return StatusCode(StatusCodes.Status403Forbidden);
        if (current == null) return NotFound();
        if (current.DbManagementId != request.DbManagementId ||
            !string.Equals(current.Name, request.Definition.Name, StringComparison.Ordinal))
            return Conflict(new { error = "The existing tool name or database binding does not match the manifest." });

        PortableCustomToolDefinition before;
        PortableCustomToolDefinition desired;
        CustomSqlTool draft;
        try
        {
            before = PortableCustomToolDefinition.FromTool(current);
            desired = PortableCustomToolDefinition.FromTool(request.Definition.ToDraft(request.DbManagementId));
            draft = desired.ToDraft(request.DbManagementId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or ArgumentException)
        {
            return BadRequest(new { error = "The current or desired definition is not portable format version 1." });
        }

        var validationError = await ValidateDefinitionAsync(draft, policy.GetCurrent(), databases,
            compileEvidenceObserver, cancellationToken);
        if (validationError != null) return BadRequest(validationError);

        var beforeJson = JsonSerializer.Serialize(before);
        var desiredJson = JsonSerializer.Serialize(desired);
        // Include raw persisted fields as well as the desired definition. The
        // token is an optimistic concurrency fingerprint, not a credential.
        var token = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            current.Id, current.DbManagementId, current.Name, current.Description, current.Type,
            current.SqlTemplate, current.ParametersJson, current.Status, current.PublishedRevisionId,
            current.PublishedIdentity, current.CreatedAt, current.LastModifiedAt, Desired = desiredJson
        })));
        var plan = new CustomToolGitOpsPlan(id, request.DbManagementId,
            beforeJson == desiredJson ? "NoChange" : "UpdateDraft", token, before, desired,
            current.Status, current.PublishedRevisionId);
        if (!apply) return Ok(plan);
        if (!string.Equals(token, request.PlanToken, StringComparison.Ordinal))
            return Conflict(new { error = "The reviewed plan is stale or the desired definition changed. Plan again." });
        if (plan.Action == "NoChange") return Ok(plan);

        // A single conditional relational UPDATE closes the read/write gap;
        // no tracked entity update, revision pointer, grant or lifecycle write.
        var updated = await context.CustomSqlTools.Where(x =>
                x.Id == current.Id && x.DbManagementId == current.DbManagementId &&
                x.Name == current.Name && x.Description == current.Description &&
                x.Type == current.Type && x.SqlTemplate == current.SqlTemplate &&
                x.ParametersJson == current.ParametersJson && x.Status == current.Status &&
                x.PublishedRevisionId == current.PublishedRevisionId &&
                x.PublishedIdentity == current.PublishedIdentity &&
                x.CreatedAt == current.CreatedAt && x.LastModifiedAt == current.LastModifiedAt)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Description, draft.Description)
                .SetProperty(x => x.Type, draft.Type)
                .SetProperty(x => x.SqlTemplate, draft.SqlTemplate)
                .SetProperty(x => x.ParametersJson, draft.ParametersJson)
                .SetProperty(x => x.LastModifiedAt, (DateTime?)DateTime.UtcNow), cancellationToken);
        if (updated != 1)
            return Conflict(new { error = "The draft changed concurrently. Plan again." });

        await auditService.WriteLogAsync("tool.custom.gitops-applied", id.ToString(), "success",
            $"Name: {current.Name}; DB: {current.DbManagementId}", cancellationToken);
        return Ok(plan);
    }

    [ManagementApiOperation]
    [HttpPost]
    [ProducesResponseType(typeof(CustomSqlTool), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [HasPermission("/runtime/custom-tools", "create")]
    public async Task<IActionResult> CreateTool([FromBody] CustomSqlTool tool)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        if (tool.DbManagementId is null) return BadRequest(new { error = "A target database is required." });
        var validationError = ValidateDraft(tool);
        if (validationError != null) return BadRequest(validationError);

        var created = await toolService.CreateToolAsync(tool);
        await auditService.WriteLogAsync("tool.custom.created", created.Id.ToString(), "success", $"Name: {created.Name}");
        return CreatedAtAction(nameof(GetTool), new { id = created.Id }, created);
    }

    [ManagementApiOperation]
    [HttpPut("{id}")]
    [ProducesResponseType(typeof(CustomSqlTool), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [HasPermission("/runtime/custom-tools", "edit")]
    public async Task<IActionResult> UpdateTool(int id, [FromBody] CustomSqlTool tool)
    {
        if (id != tool.Id) return BadRequest("ID mismatch");
        if (!ModelState.IsValid) return BadRequest(ModelState);
        if (tool.DbManagementId is null) return BadRequest(new { error = "A target database is required." });
        if (await toolService.GetToolByIdAsync(id) == null) return NotFound();
        var validationError = ValidateDraft(tool);
        if (validationError != null) return BadRequest(validationError);

        var updated = await toolService.UpdateToolAsync(tool);
        await auditService.WriteLogAsync("tool.custom.updated", id.ToString(), "success", $"Name: {updated.Name}");
        return Ok(updated);
    }

    [ManagementApiOperation]
    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [HasPermission("/runtime/custom-tools", "delete")]
    public async Task<IActionResult> DeleteTool(int id)
    {
        var deleted = await toolService.DeleteToolAsync(id);
        if (!deleted) return NotFound();
        await auditService.WriteLogAsync("tool.custom.deleted", id.ToString(), "success");
        return NoContent();
    }

    [ManagementApiOperation]
    [HttpGet("{id}/revisions")]
    [ProducesResponseType(typeof(IReadOnlyList<CustomSqlToolRevision>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [HasPermission("/runtime/custom-tools", "view")]
    public async Task<IActionResult> GetRevisions(int id, CancellationToken cancellationToken)
        => await toolService.GetToolByIdAsync(id) == null
            ? NotFound()
            : Ok(await toolService.GetRevisionsAsync(id, cancellationToken));

    [ManagementApiOperation]
    [HttpGet("{id}/impact")]
    [ProducesResponseType(typeof(CustomSqlToolImpact), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [HasPermission("/runtime/custom-tools", "view")]
    public async Task<IActionResult> GetImpact(int id, CancellationToken cancellationToken)
    {
        var impact = await toolService.GetImpactAsync(id, cancellationToken);
        return impact == null ? NotFound() : Ok(impact);
    }

    [ManagementApiOperation]
    [HttpPost("{id}/publish")]
    [ProducesResponseType(typeof(CustomSqlTool), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [HasPermission("/runtime/custom-tools", "edit")]
    public async Task<IActionResult> Publish(
        int id,
        [FromServices] ISecurityPolicyRuntimeState securityPolicyRuntimeState,
        [FromServices] IDbManagementService dbManagementService,
        CancellationToken cancellationToken)
    {
        var tool = await toolService.GetToolByIdAsync(id);
        if (tool == null) return NotFound();
        var validationError = await ValidateDefinitionAsync(
            tool,
            securityPolicyRuntimeState.GetCurrent(),
            dbManagementService,
            compileEvidenceObserver,
            cancellationToken);
        if (validationError != null) return BadRequest(validationError);

        try
        {
            var published = await toolService.PublishAsync(id, CurrentActor(), cancellationToken);
            await auditService.WriteLogAsync("tool.custom.published", id.ToString(), "success",
                $"Name: {tool.Name}; DB: {tool.DbManagementId}");
            return Ok(published);
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message == "A database binding is required before publishing."
                ? "A database binding is required before publishing." : "Tool publication failed. Reload its current state." });
        }
        catch (DbUpdateException)
        {
            return Conflict(new { error = "Another tool with the same published database/name identity already exists." });
        }
    }

    [ManagementApiOperation]
    [HttpPost("{id}/disable")]
    [ProducesResponseType(typeof(CustomSqlTool), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [HasPermission("/runtime/custom-tools", "edit")]
    public async Task<IActionResult> Disable(int id, CancellationToken cancellationToken)
    {
        var disabled = await toolService.DisableAsync(id, cancellationToken);
        if (disabled == null) return NotFound();
        await auditService.WriteLogAsync("tool.custom.disabled", id.ToString(), "success", $"Name: {disabled.Name}");
        return Ok(disabled);
    }

    [ManagementApiOperation]
    [HttpPost("{id}/rollback/{revisionId}")]
    [ProducesResponseType(typeof(CustomSqlTool), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [HasPermission("/runtime/custom-tools", "edit")]
    public async Task<IActionResult> Rollback(
        int id,
        int revisionId,
        [FromServices] ISecurityPolicyRuntimeState securityPolicyRuntimeState,
        [FromServices] IDbManagementService dbManagementService,
        CancellationToken cancellationToken)
    {
        try
        {
            var current = await toolService.GetToolByIdAsync(id);
            if (current == null) return NotFound();
            var target = (await toolService.GetRevisionsAsync(id, cancellationToken))
                .FirstOrDefault(x => x.Id == revisionId);
            if (target == null) return NotFound(new { error = "The requested revision does not belong to this tool." });
            var validationError = await ValidateDefinitionAsync(new CustomSqlTool
            {
                Name = target.Name,
                SqlTemplate = target.SqlTemplate,
                Type = target.Type,
                ParametersJson = target.ParametersJson,
                DbManagementId = current.DbManagementId
            }, securityPolicyRuntimeState.GetCurrent(), dbManagementService, compileEvidenceObserver, cancellationToken);
            if (validationError != null) return BadRequest(validationError);

            var rolledBack = await toolService.RollbackAsync(id, revisionId, CurrentActor(), cancellationToken);
            if (rolledBack == null) return NotFound();
            await auditService.WriteLogAsync("tool.custom.rolled-back", id.ToString(), "success",
                $"Source revision: {revisionId}");
            return Ok(rolledBack);
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { error = "The requested revision does not belong to this tool." });
        }
        catch (InvalidOperationException)
        {
            return Conflict(new { error = "Tool rollback failed. Reload its current state." });
        }
        catch (DbUpdateException)
        {
            return Conflict(new { error = "Another tool with the same published database/name identity already exists." });
        }
    }

    private static async Task<object?> ValidateDefinitionAsync(
        CustomSqlTool tool,
        SecurityPolicyModel? policy,
        IDbManagementService dbManagementService,
        ISqlCompileEvidenceObserver? compileEvidenceObserver,
        CancellationToken cancellationToken)
    {
        var draftError = ValidateDraft(tool);
        if (draftError != null) return draftError;
        if (tool.DbManagementId is null)
            return new { error = "A target database is required for SQL validation." };

        var db = await dbManagementService.GetDbByIdAsync(tool.DbManagementId.Value, false, cancellationToken);
        if (db == null)
            return new { error = $"Database with ID {tool.DbManagementId} not found." };
        if (!Enum.TryParse<SqlAgentToolType>(db.SqlProvider, true, out var dbType))
            return new { error = $"Invalid SQL provider '{db.SqlProvider}'." };

        try
        {
            var sql = CustomToolSqlTemplate.RenderForValidation(tool.SqlTemplate, tool.ParametersJson);
            if (IsDml(tool))
            {
                var parsedBatch = SqlMutationBatch.Parse(sql, dbType);
                var validationContext = new SqlPlanValidationContext("custom-tool-definition-validation");
                var dmlPolicy = new DmlCompilationPolicy(
                    policy?.RequireWhereForUpdate ?? true,
                    policy?.RequireWhereForDelete ?? true,
                    policy?.AllowFullTableUpdate ?? false,
                    policy?.AllowFullTableDelete ?? false);

                foreach (var parsedDml in parsedBatch.Statements)
                {
                    TypedDmlRuntime.EnsureSupportedStatement(parsedDml.Syntax);
                    var command = SqlCoreFacade.CompileDml(
                        parsedDml,
                        dbType,
                        validationContext,
                        dmlPolicy,
                        targetProfile: null,
                        conflictTargetAssurance: null);
                    compileEvidenceObserver?.Observe(command.CompileEvidence);
                }
                return null;
            }

            var queryCommand = SqlCoreFacade.CompileQuery(
                sql,
                dbType,
                dbType,
                new SqlPlanValidationContext("custom-tool-definition-validation"),
                new SqlExecutionPlanPolicy(policy?.QueryMaxRows ?? 0));
            compileEvidenceObserver?.Observe(queryCommand.CompileEvidence);
            return null;
        }
        catch (Exception ex) when (ex is SqlParseException or ArgumentException or InvalidOperationException or JsonException or NotSupportedException or UnauthorizedAccessException)
        {
            compileEvidenceObserver?.Observe(ex);
            var classified = McpErrorResponsePolicy.Classify(ex, IsDml(tool) ? McpErrorSurface.Dml : McpErrorSurface.Query);
            var detail = SqlExplainModelMapper.SafeDiagnosticMessage(classified.Code, classified.Message);
            // These exact literals are compiler-owned policy diagnostics; no arbitrary exception text is returned.
            detail = ex.Message switch
            {
                "Security policy denies UPDATE without WHERE." => "Security policy denies UPDATE without WHERE.",
                "Security policy denies DELETE without WHERE." => "Security policy denies DELETE without WHERE.",
                "Security policy requires a selective mutation predicate; this WHERE expression is provably TRUE for every row. Explicit full-table authorization is required." =>
                    "Security policy requires a selective mutation predicate; this WHERE expression is provably TRUE for every row. Explicit full-table authorization is required.",
                _ => detail
            };
            return new { error = "SQL template validation failed.", detail, code = classified.Code, stage = classified.Stage };
        }
    }

    private static object? ValidateDraft(CustomSqlTool tool)
    {
        if (string.IsNullOrWhiteSpace(tool.Name)
            || !System.Text.RegularExpressions.Regex.IsMatch(tool.Name, @"^[A-Za-z][A-Za-z0-9_-]{0,99}$"))
            return new { error = "Tool name must start with a letter and contain only letters, numbers, underscores, or hyphens." };
        if (!string.Equals(tool.Type, "Query", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(tool.Type, "DML", StringComparison.OrdinalIgnoreCase))
            return new { error = "Type must be 'Query' or 'DML'." };
        if (string.IsNullOrWhiteSpace(tool.SqlTemplate))
            return new { error = "SqlTemplate must not be empty." };

        try
        {
            CustomToolSqlTemplate.ParseParameters(tool.ParametersJson);
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            return new { error = "Parameter schema validation failed.", detail = "Review the parameter names, types and JSON structure." };
        }
    }

    private static bool IsDml(CustomSqlTool tool)
        => string.Equals(tool.Type, "DML", StringComparison.OrdinalIgnoreCase);

    [HttpPost("test-execute")]
    [HasPermission("/runtime/custom-tools", "edit")]
    public async Task<IActionResult> TestExecute(
        [FromBody] CustomToolTestExecuteRequest request,
        [FromServices] ISqlProviderFactory providerFactory,
        [FromServices] ISqlConnectionStringFactory connectionStringFactory,
        [FromServices] IDbManagementService dbManagementService,
        [FromServices] ICryptoService cryptoService,
        [FromServices] IOptions<McpKeySettings> mcpKeySettings,
        [FromServices] ISecurityPolicyRuntimeState securityPolicyRuntimeState,
        [FromServices] ISqlExecutionConcurrencyLimiter sqlConcurrencyLimiter,
        [FromServices] ITypedQueryRuntime typedQueryRuntime,
        CancellationToken cancellationToken)
    {
        var tool = await toolService.GetToolByIdAsync(request.ToolId);
        if (tool == null) return NotFound(new { error = $"Custom tool {request.ToolId} was not found." });
        if (tool.DbManagementId is null) return BadRequest(new { error = "The custom tool is not bound to a database." });

        var isQuery = string.Equals(tool.Type, "Query", StringComparison.OrdinalIgnoreCase);
        var isDml = string.Equals(tool.Type, "DML", StringComparison.OrdinalIgnoreCase);
        if (!isQuery && !isDml)
            return BadRequest(new { error = "Type must be 'Query' or 'DML'." });

        var db = await dbManagementService.GetDbByIdAsync(tool.DbManagementId.Value, true, cancellationToken);
        if (db is not DbManagementPwdVM dbPwd)
            return NotFound(new { error = $"Database with ID {tool.DbManagementId} not found." });
        if (!Enum.TryParse<SqlAgentToolType>(dbPwd.SqlProvider, true, out var dbType))
            return BadRequest(new { error = $"Invalid SQL provider '{dbPwd.SqlProvider}'." });

        var definitionError = await ValidateDefinitionAsync(
            tool,
            securityPolicyRuntimeState.GetCurrent(),
            dbManagementService,
            compileEvidenceObserver,
            cancellationToken);
        if (definitionError != null) return BadRequest(definitionError);

        var password = cryptoService.DecryptText(dbPwd.PasswordHash, "db-password:" + dbPwd.SecretBindingId);
        var provider = providerFactory.GetProvider(dbType);
        var connectionString = connectionStringFactory.BuildConnectionString(dbType, new BuildDbConnectionModelBase
        {
            Host = dbPwd.Host,
            Port = dbPwd.Port,
            Username = dbPwd.Username,
            Password = password,
            Database = dbPwd.Database,
            ExtraSettings = dbPwd.ExtraSettings
        });
        var runtimePolicy = securityPolicyRuntimeState.GetCurrent();

        try
        {
            var sql = CustomToolSqlTemplate.Render(
                tool.SqlTemplate,
                tool.ParametersJson,
                request.Parameters ?? new Dictionary<string, object?>());
            await using var lease = await sqlConcurrencyLimiter.TryAcquireAsync(cancellationToken);
            if (lease is null)
                return StatusCode(
                    StatusCodes.Status429TooManyRequests,
                    new { success = false, error = "Maximum concurrent SQL operations reached." });

            using var leaseCancellation = new SqlExecutionLeaseCancellation(lease, cancellationToken);
            leaseCancellation.Token.ThrowIfCancellationRequested();

            string result;
            if (isQuery)
            {
                var execution = await typedQueryRuntime.ExecuteAsync(
                    provider,
                    connectionString,
                    sql,
                    dbType,
                    runtimePolicy,
                    allowedTables: null,
                    leaseCancellation.Token);
                leaseCancellation.Token.ThrowIfCancellationRequested();
                result = JsonSerializer.Serialize(execution.Rows);
            }
            else
            {
                var approvalContext = DmlApprovalExecutionContextResolver.FromAdmin(
                    User,
                    tool.DbManagementId.Value,
                    dbType,
                    dbPwd.Database);
                // Use the configured validation dependencies, without enrolling
                // this diagnostic request in the production approval store.
                var runtime = typedDmlRuntime ?? new TypedDmlRuntime(compileEvidenceObserver: compileEvidenceObserver);
                var session = await runtime.PreviewForInspectionAsync(
                    provider,
                    connectionString,
                    sql,
                    dbType,
                    runtimePolicy,
                    approvalContext,
                    leaseCancellation.Token);
                leaseCancellation.Token.ThrowIfCancellationRequested();

                if (session.Statements.Length == 1)
                {
                    var statement = session.Statements[0];
                    result = JsonSerializer.Serialize(new
                    {
                        operation = statement.Plan.Operation.ToString(),
                        table = statement.Plan.TableName,
                        affectedRows = statement.Preview.AffectedRows,
                        preview = statement.Preview.Rows,
                        committed = false
                    });
                }
                else
                {
                    result = JsonSerializer.Serialize(new
                    {
                        statementCount = session.Statements.Length,
                        totalAffectedRows = session.Challenge.AffectedRows,
                        statements = session.Statements.Select((statement, index) => new
                        {
                            index = index + 1,
                            operation = statement.Plan.Operation.ToString(),
                            table = statement.Plan.TableName,
                            affectedRows = statement.Preview.AffectedRows,
                            preview = statement.Preview.Rows
                        }).ToArray(),
                        committed = false
                    });
                }
            }

            leaseCancellation.Token.ThrowIfCancellationRequested();
            await auditService.WriteLogAsync(
                "tool.custom.test-executed",
                tool.Id.ToString(),
                "success",
                $"Type: {tool.Type}; DB: {tool.DbManagementId}; Commit: never",
                cancellationToken);
            return Ok(new { success = true, data = result });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failure = McpErrorResponsePolicy.Classify(ex, isDml ? McpErrorSurface.Dml : McpErrorSurface.Query);
            await McpErrorResponsePolicy.TryAuditFailureAsync(() => auditService.WriteLogAsync(
                "tool.custom.test-executed",
                tool.Id.ToString(),
                "failed",
                $"Type: {tool.Type}; DB: {tool.DbManagementId}; Error: {failure.Code}",
                cancellationToken));
            return Ok(new { success = false, error = failure.Message, code = failure.Code, retryable = !isDml && failure.Retryable });
        }
    }

    private string? CurrentActor()
        => User.FindFirstValue(JwtRegisteredClaimNames.Sub)
           ?? User.FindFirstValue(ClaimTypes.NameIdentifier)
           ?? User.Identity?.Name;
}
