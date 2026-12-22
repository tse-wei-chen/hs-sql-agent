using HsSqlCore.Compiler;
using System.Collections.Immutable;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreCaseNativeSafetyTests
{
    [Fact]
    public void Compile_MalformedSearchedCaseWithoutBranches_FailsClosed()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery("SELECT CASE ELSE 'fallback' END", SqlAgentToolType.Postgres));
        Assert.Contains("Expected expression", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
