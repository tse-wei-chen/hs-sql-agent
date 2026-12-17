using System.Data.Common;
using HsSqlAgent.SqlCore.Enums;
using HsSqlAgent.Provider.Abstractions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class DmlTargetUniqueKeyErrorsTests
{
    [Theory]
    [InlineData(1555, true)]
    [InlineData(2067, true)]
    [InlineData(787, false)]
    [InlineData(275, false)]
    public void SqliteConstraintCodes_OnlyRecognizePhysicalUniqueErrors(int extendedCode, bool expected)
    {
        var error = new SqliteException("constraint violation", 19, extendedCode);
        Assert.Equal(expected, ProviderUniqueKeyErrors.IsUniqueViolation(SqlAgentToolType.Sqlite, error));
        Assert.False(ProviderUniqueKeyErrors.IsUniqueViolation(SqlAgentToolType.Postgres, error));
    }

    private sealed class GenericDatabaseFailure(int code, string? sqlState = null)
        : DbException("Injected non-unique database error", code)
    {
        public override string? SqlState => sqlState;
    }

    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.MsSqlServer)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void UnknownErrorProvider_MustNeverPassReadiness(SqlAgentToolType dialect)
    {
        // A generic DbException with borrowed vendor code / SQLSTATE is not
        // proof of a physical unique index from the intended ADO provider.
        Assert.False(ProviderUniqueKeyErrors.IsUniqueViolation(
            dialect, new GenericDatabaseFailure(335544665, "23505")));
        Assert.False(ProviderUniqueKeyErrors.IsUniqueViolation(
            dialect, new GenericDatabaseFailure(1062, "23000")));
        Assert.False(ProviderUniqueKeyErrors.IsUniqueViolation(
            dialect, new GenericDatabaseFailure(1, "23505")));
        Assert.False(ProviderUniqueKeyErrors.IsUniqueViolation(
            dialect, new GenericDatabaseFailure(2601)));
    }
}
