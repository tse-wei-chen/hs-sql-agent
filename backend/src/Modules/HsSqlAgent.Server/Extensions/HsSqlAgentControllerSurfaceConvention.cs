using HsSqlAgent.Server.Controllers;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;
using HsSqlAgent.Server.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;

namespace HsSqlAgent.Server.Extensions;

internal sealed class HsSqlAgentControllerSurfaceConvention(HsSqlAgentRegistrationBuilder registration)
    : IApplicationModelConvention
{
    private static readonly Type ServerAssemblyMarker = typeof(AuthController);

    public void Apply(ApplicationModel application)
    {
        for (var index = application.Controllers.Count - 1; index >= 0; index--)
        {
            var controller = application.Controllers[index];
            var controllerType = controller.ControllerType.AsType();
            if (controllerType.Assembly != ServerAssemblyMarker.Assembly)
                continue;

            if (!registration.IsRegistered("built-in-auth") &&
                (controllerType == typeof(AuthController) ||
                 controllerType == typeof(MemberController) ||
                 controllerType == typeof(RoleController)))
            {
                application.Controllers.RemoveAt(index);
                continue;
            }

            foreach (var action in controller.Actions)
            {
                if (!action.Attributes.OfType<ManagementApiOperationAttribute>().Any())
                {
                    // Machine credentials are explicit. A human-only action
                    // must not accept them even if its canonical grant is shared.
                    action.Filters.Add(new HumanOnlyOperationFilter());
                    continue;
                }

                var operation = action.Attributes.OfType<ManagementApiOperationAttribute>().Single();
                if (operation.ScopedGitOps &&
                    (controllerType != typeof(CustomSqlToolController) ||
                     (action.ActionMethod.Name != nameof(CustomSqlToolController.PlanGitOps) &&
                      action.ActionMethod.Name != nameof(CustomSqlToolController.ApplyGitOps))))
                    throw new InvalidOperationException("Scoped GitOps is reserved for the draft reconciliation actions.");

                if (operation.ScopedMcpDelegation &&
                    (controllerType != typeof(RuntimeAdminController) ||
                     (action.ActionMethod.Name != nameof(RuntimeAdminController.IssueKey) &&
                      action.ActionMethod.Name != nameof(RuntimeAdminController.UpdateKey) &&
                      action.ActionMethod.Name != nameof(RuntimeAdminController.RotateKey))))
                    throw new InvalidOperationException("Scoped MCP delegation is reserved for guarded credential actions.");

                var permissions = action.Attributes.OfType<HasPermissionAttribute>()
                    .Select(attribute => attribute.Permission).ToArray();
                if (permissions.Length == 0 ||
                    permissions.Any(permission => !ManagementApiKeyPermissions.IsGrantable(permission)) ||
                    action.Attributes.OfType<IAllowAnonymous>().Any() ||
                    controller.Attributes.OfType<IAllowAnonymous>().Any())
                    throw new InvalidOperationException("Management operations require explicit grantable permissions and cannot be anonymous.");
            }

            if (registration.MountPrefix.Length != 0)
            {
                // Only HsSqlAgent-owned controllers are relocated. Absolute action
                // routes would escape the controller prefix; reject rather than leak.
                foreach (var action in controller.Actions)
                    foreach (var selector in action.Selectors)
                        if (selector.AttributeRouteModel?.Template is { } template &&
                            (template.StartsWith('/') || template.StartsWith("~/", StringComparison.Ordinal)))
                            throw new InvalidOperationException("Absolute HsSqlAgent action routes cannot escape the mount path.");

                foreach (var selector in controller.Selectors)
                {
                    var route = selector.AttributeRouteModel;
                    if (route?.Template is not { } template ||
                        !template.StartsWith("api/", StringComparison.Ordinal))
                        throw new InvalidOperationException("Mounted HsSqlAgent controllers require an explicit relative api route.");
                    // The mounted external cookie has a case-sensitive /api/auth/oidc path.
                    // Keep generated Auth links compatible with that path without changing
                    // the standalone controller's existing OpenAPI route contract.
                    if (controllerType == typeof(AuthController) && template == "api/[controller]")
                        template = "api/auth";
                    route.Template = registration.MountPrefix[1..] + "/" + template;
                }
            }

            if (registration.IsRegistered("built-in-auth"))
            {
                controller.Filters.Add(new ServiceFilterAttribute(typeof(HsSqlAgentBuiltInAuthStateFilter))
                {
                    Order = int.MinValue + 100
                });
            }

            controller.Filters.Add(new AdminNoStoreFilter());
            controller.Filters.Add(new ServiceFilterAttribute(typeof(HsSqlAgentValidationFilter)));
            controller.Filters.Add(new ServiceFilterAttribute(typeof(HsSqlAgentExceptionFilter)));
        }
    }

    // Run before identity and permission filters so authorization failures,
    // validation failures and successful credential responses are noncacheable.
    // The convention only attaches this to HsSqlAgent-owned controllers.
    private sealed class AdminNoStoreFilter : IAuthorizationFilter, IOrderedFilter
    {
        public int Order => int.MinValue;

        public void OnAuthorization(AuthorizationFilterContext context)
        {
            var response = context.HttpContext.Response;
            response.Headers.CacheControl = "no-store";
            response.OnStarting(() =>
            {
                response.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
            if (!HsSqlAgentTransport.IsAllowed(context.HttpContext.Request))
                context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
        }
    }

    private sealed class HumanOnlyOperationFilter : IAuthorizationFilter, IOrderedFilter
    {
        public int Order => int.MinValue + 90;

        public void OnAuthorization(AuthorizationFilterContext context)
        {
            if (context.HttpContext.Request.Headers.ContainsKey("X-API-Key"))
                context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
        }
    }
}
