using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public sealed class HostAdminUiTests
{
    [Fact]
    public void HostUi_RequiresExplicitPrefixedHostAuthorization()
    {
        var root = new ServiceCollection().AddHsSqlAgentCore();
        Assert.Throws<InvalidOperationException>(() => root.AddHsSqlAgentHostAdminUi());
        var prefixed = new ServiceCollection().AddHsSqlAgentCore().WithMountPath("/sql-agent");
        Assert.Throws<InvalidOperationException>(() => prefixed.AddHsSqlAgentHostAdminUi());
        prefixed.AddHsSqlAgentHostAuthorization("Host.Policy").AddHsSqlAgentHostAdminUi();
        var count = prefixed.Services.Count;
        prefixed.AddHsSqlAgentHostAdminUi();
        Assert.Equal(count, prefixed.Services.Count);
    }

    [Theory]
    [InlineData("https://example.test", "1", true)]
    [InlineData("https://other.test", "1", false)]
    [InlineData("null", "1", false)]
    [InlineData("", "1", false)]
    [InlineData("https://example.test", "", false)]
    public void HostUiMutation_RequiresSameOriginAndExplicitHeader(string origin, string marker, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Method = "POST";
        context.Request.Headers.Origin = origin;
        context.Request.Headers["X-HsSqlAgent-Ui"] = marker;
        Assert.Equal(expected, HostAdminUi.IsBrowserRequest(context.Request, requireOrigin: true));
    }

    [Fact]
    public async Task Session_ProjectsOnlyIndividualGrantedRuntimePermissions()
    {
        var context = new DefaultHttpContext();
        var granted = await HostAdminUi.ResolvePermissionsAsync(context, new ReaderPolicy(), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "/runtime/db-management.view" }, granted);
    }

    private sealed class ReaderPolicy : IHsSqlAgentPermissionAuthorizer
    {
        public string? AuthenticationScheme => null;
        public ValueTask<bool> AuthorizeAsync(HttpContext context, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(permissions.Count == 1 &&
                (permissions.Contains("/runtime/db-management.view") || permissions.Contains("/auth/user.view")));
    }
}
