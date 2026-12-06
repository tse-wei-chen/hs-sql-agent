using HsSqlAgent.Server.Extensions;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public sealed class MountedAdminShellTests
{
    private const string Shell = """
        <!DOCTYPE html><html><head><meta name="hs-sql-agent-base" content="/">
        <link rel="stylesheet" href="/_nuxt/app.css"><link rel="icon" href="/favicon.svg">
        </head><body><script type="module" src="/_nuxt/app.js"></script>
        <script>window.__NUXT__={};window.__NUXT__.config={public:{},app:{baseURL:"/",buildAssetsDir:"/_nuxt/",cdnURL:""}}</script>
        </body></html>
        """;

    [Fact]
    public void Relocate_UpdatesOnlyShellBaseAndAssetReferences()
    {
        var html = MountedAdminShell.Relocate(Shell, "/sql-agent");
        Assert.Contains("content=\"/sql-agent/\"", html);
        Assert.Contains("href=\"/sql-agent/_nuxt/app.css\"", html);
        Assert.Contains("href=\"/sql-agent/favicon.svg\"", html);
        Assert.Contains("src=\"/sql-agent/_nuxt/app.js\"", html);
        Assert.Contains("baseURL:\"/sql-agent/\"", html);
        Assert.Contains("buildAssetsDir:\"/_nuxt/\"", html);
    }

    [Fact]
    public void Relocate_RejectsMissingOrAmbiguousContract()
    {
        Assert.Throws<InvalidOperationException>(() => MountedAdminShell.Relocate("<html></html>", "/sql-agent"));
        Assert.Throws<InvalidOperationException>(() => MountedAdminShell.Relocate(Shell + Shell, "/sql-agent"));
        Assert.Throws<InvalidOperationException>(() => MountedAdminShell.Relocate(Shell.Replace("baseURL:\"/\"", "baseURL:\"/other/\""), "/sql-agent"));
    }

    [Fact]
    public void Relocate_RejectsNonLiteralPrefix()
    {
        Assert.Throws<ArgumentException>(() => MountedAdminShell.Relocate(Shell, "/x\""));
    }
}
