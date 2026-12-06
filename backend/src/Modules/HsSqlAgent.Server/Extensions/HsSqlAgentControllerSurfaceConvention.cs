using HsSqlAgent.Server.Controllers;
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

            controller.Filters.Add(new ServiceFilterAttribute(typeof(HsSqlAgentValidationFilter)));
            controller.Filters.Add(new ServiceFilterAttribute(typeof(HsSqlAgentExceptionFilter)));
        }
    }
}
