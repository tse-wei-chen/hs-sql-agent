using HsSqlAgent.Provider.Abstractions;
using SqlAgent.Service.Core.Execution;
using SqlAgent.Service.Factories;
using System.Linq;
using System.Reflection;
using HsSqlCore.Compiler;
using HsSqlCore.Compiler.Core.Compilation;
using HsSqlCore.Compiler.Core.Pipeline;
using HsSqlCore.Compiler.Models;
using Xunit;

namespace SqlAgent.Test.Services;

public class SqlCoreNullabilityContractTests
{
    private static readonly NullabilityInfoContext Nullability = new();

    [Fact]
    public void ConnectionDtos_PreserveV11010OptionalConnectionFields()
    {
        foreach (var propertyName in new[]
                 {
                     nameof(BuildDbConnectionModelBase.Host),
                     nameof(BuildDbConnectionModelBase.Port),
                     nameof(BuildDbConnectionModelBase.Username),
                     nameof(BuildDbConnectionModelBase.Password),
                     nameof(BuildDbConnectionModelBase.Database),
                     nameof(BuildDbConnectionModelBase.ExtraSettings)
                 })
        {
            var property = typeof(BuildDbConnectionModelBase).GetProperty(propertyName)!;
            Assert.Equal(NullabilityState.Nullable, Nullability.Create(property).WriteState);
        }

        var provider = typeof(BuildDbConnectionModel).GetProperty(nameof(BuildDbConnectionModel.Provider))!;
        Assert.Equal(NullabilityState.NotNull, Nullability.Create(provider).WriteState);
    }

    [Fact]
    public void Document_OptionalSourceProfile_IsNullable()
    {
        var profile = typeof(SqlDocument).GetProperty(nameof(SqlDocument.SourceProfile))!;
        Assert.Equal(NullabilityState.Nullable, Nullability.Create(profile).ReadState);
        Assert.False(profile.CanWrite);
    }

    [Fact]
    public void ParsedSyntax_RequiredMembersAreNonNullable()
    {
        foreach (var property in new[]
        {
            typeof(SqlDocument).GetProperty(nameof(SqlDocument.Syntax))!,
            typeof(S.SelectItem).GetProperty(nameof(S.SelectItem.Expression))!,
            typeof(S.Identifier).GetProperty(nameof(S.Identifier.Parts))!
        })
        {
            Assert.Equal(NullabilityState.NotNull, Nullability.Create(property).ReadState);
            Assert.False(property.CanWrite);
        }
    }

    [Fact]
    public void SqlNullValues_AreNullableButCompilerResultsAreNot()
    {
        var parameterValue = typeof(SqlParameterValue).GetProperty(nameof(SqlParameterValue.Value))!;
        Assert.Equal(NullabilityState.Nullable, Nullability.Create(parameterValue).ReadState);

        var rows = typeof(QueryExecutionResult).GetProperty(nameof(QueryExecutionResult.Rows))!;
        var rowsInfo = Nullability.Create(rows);
        Assert.Equal(NullabilityState.NotNull, rowsInfo.ReadState);
        var dictionary = Assert.Single(rowsInfo.GenericTypeArguments);
        Assert.Equal(NullabilityState.NotNull, dictionary.ReadState);
        Assert.Equal(NullabilityState.Nullable, dictionary.GenericTypeArguments[1].ReadState);

        var compile = typeof(SqlCoreFacade)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method =>
                method.Name == nameof(SqlCoreFacade.CompileQuery)
                && method.GetParameters() is var p
                && p.Length == 5
                && p[0].ParameterType == typeof(string)
                && p[3].ParameterType == typeof(SqlPlanValidationContext));
        Assert.Equal(NullabilityState.NotNull, Nullability.Create(compile.ReturnParameter).ReadState);

        var tryCompile = typeof(SqlCoreFacade)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method =>
                method.Name == nameof(SqlCoreFacade.TryCompileQuery)
                && method.GetParameters().Length == 5);
        var tryReturn = Nullability.Create(tryCompile.ReturnParameter);
        Assert.Equal(NullabilityState.NotNull, tryReturn.ReadState);
        Assert.Equal(NullabilityState.NotNull, Assert.Single(tryReturn.GenericTypeArguments).ReadState);
    }
}
