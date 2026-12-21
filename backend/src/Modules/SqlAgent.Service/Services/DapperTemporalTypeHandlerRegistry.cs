using System.Data;
using System.Globalization;
using System.Reflection;
using Dapper;

namespace SqlAgent.Service.Services;

/// <summary>
/// Registers provider-neutral temporal AST values with Dapper. Provider-specific ADO.NET parameter
/// types are recognized by their runtime contract instead of compile-time driver references so the
/// application runtime does not pull every database driver into its own assembly graph.
/// </summary>
internal static class DapperTemporalTypeHandlerRegistry
{
    private const string FirebirdParameterType = "FirebirdSql.Data.FirebirdClient.FbParameter";
    private const string FirebirdZonedDateTimeType = "FirebirdSql.Data.Types.FbZonedDateTime";
    private const string MySqlParameterType = "MySql.Data.MySqlClient.MySqlParameter";
    private const string NpgsqlParameterType = "Npgsql.NpgsqlParameter";
    private const string OracleParameterType = "Oracle.ManagedDataAccess.Client.OracleParameter";

    private static int _registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0)
            return;

        SqlMapper.AddTypeHandler(new DateHandler());
        SqlMapper.AddTypeHandler(new TimeHandler());
        SqlMapper.AddTypeHandler(new LocalDateTimeHandler());
        SqlMapper.AddTypeHandler(new OffsetDateTimeHandler());
    }

    internal static void ConfigureDateParameter(IDbDataParameter parameter, S.ScalarValue.Date? value)
    {
        parameter.DbType = DbType.Date;
        parameter.Value = value is null
            ? DBNull.Value
            : value.Item.ToDateTime(TimeOnly.MinValue);
    }

    internal static void ConfigureTimeParameter(IDbDataParameter parameter, S.ScalarValue.Time? value)
    {
        if (IsProviderParameter(parameter, OracleParameterType))
        {
            throw new NotSupportedException(
                "Oracle has no standalone TIME data type; use a DATE or TIMESTAMP value with an explicit date.");
        }

        parameter.DbType = DbType.Time;
        parameter.Value = value is null ? DBNull.Value : value.Item.ToTimeSpan();
    }

    internal static void ConfigureLocalDateTimeParameter(
        IDbDataParameter parameter,
        S.ScalarValue.LocalDateTime? value)
    {
        if (IsProviderParameter(parameter, FirebirdParameterType))
        {
            SetProviderEnum(parameter, "FbDbType", "TimeStamp");
            parameter.Value = value is null
                ? DBNull.Value
                : DateTime.SpecifyKind(value.Item, DateTimeKind.Unspecified);
            return;
        }

        if (IsProviderParameter(parameter, MySqlParameterType))
        {
            SetProviderEnum(parameter, "MySqlDbType", "DateTime");
            parameter.Value = value is null
                ? DBNull.Value
                : DateTime.SpecifyKind(value.Item, DateTimeKind.Unspecified);
            return;
        }

        if (IsProviderParameter(parameter, OracleParameterType))
        {
            SetProviderEnum(parameter, "OracleDbType", "TimeStamp");
            parameter.Value = value is null
                ? DBNull.Value
                : DateTime.SpecifyKind(value.Item, DateTimeKind.Unspecified);
            return;
        }

        parameter.DbType = DbType.DateTime2;
        parameter.Value = value is null
            ? DBNull.Value
            : DateTime.SpecifyKind(value.Item, DateTimeKind.Unspecified);
    }

    internal static void ConfigureOffsetDateTimeParameter(
        IDbDataParameter parameter,
        S.ScalarValue.OffsetDateTime? value)
    {
        if (IsProviderParameter(parameter, FirebirdParameterType))
        {
            SetProviderEnum(parameter, "FbDbType", "TimeStampTZ");
            parameter.Value = value is null
                ? DBNull.Value
                : CreateFirebirdZonedDateTime(parameter, value.Item);
            return;
        }

        if (IsProviderParameter(parameter, MySqlParameterType))
        {
            throw new NotSupportedException(
                "MySQL has no native timestamp type that preserves a UTC offset; " +
                "use a UTC local timestamp or store the offset separately.");
        }

        if (IsProviderParameter(parameter, NpgsqlParameterType))
        {
            // PostgreSQL timestamptz stores an instant, not the original offset.
            // Npgsql requires DateTimeOffset values to have Offset == 00:00.
            SetProviderEnum(parameter, "NpgsqlDbType", "TimestampTz");
            parameter.Value = value is null
                ? DBNull.Value
                : value.Item.ToUniversalTime();
            return;
        }

        if (IsProviderParameter(parameter, OracleParameterType))
        {
            SetProviderEnum(parameter, "OracleDbType", "TimeStampTZ");
            parameter.Value = value is null ? DBNull.Value : value.Item;
            return;
        }

        parameter.DbType = DbType.DateTimeOffset;
        parameter.Value = value is null ? DBNull.Value : value.Item;
    }

    private sealed class DateHandler : SqlMapper.TypeHandler<S.ScalarValue.Date>
    {
        public override void SetValue(IDbDataParameter parameter, S.ScalarValue.Date? value) =>
            ConfigureDateParameter(parameter, value);

        public override S.ScalarValue.Date Parse(object value) => value switch
        {
            DateOnly date => (S.ScalarValue.Date)S.ScalarValue.NewDate(date),
            DateTime dateTime => (S.ScalarValue.Date)S.ScalarValue.NewDate(DateOnly.FromDateTime(dateTime)),
            _ => (S.ScalarValue.Date)S.ScalarValue.NewDate(DateOnly.Parse(
                Convert.ToString(value, CultureInfo.InvariantCulture)!,
                CultureInfo.InvariantCulture))
        };
    }

    private sealed class TimeHandler : SqlMapper.TypeHandler<S.ScalarValue.Time>
    {
        public override void SetValue(IDbDataParameter parameter, S.ScalarValue.Time? value) =>
            ConfigureTimeParameter(parameter, value);

        public override S.ScalarValue.Time Parse(object value) => value switch
        {
            TimeOnly time => (S.ScalarValue.Time)S.ScalarValue.NewTime(time),
            TimeSpan duration => (S.ScalarValue.Time)S.ScalarValue.NewTime(TimeOnly.FromTimeSpan(duration)),
            DateTime dateTime => (S.ScalarValue.Time)S.ScalarValue.NewTime(TimeOnly.FromDateTime(dateTime)),
            _ => (S.ScalarValue.Time)S.ScalarValue.NewTime(TimeOnly.Parse(
                Convert.ToString(value, CultureInfo.InvariantCulture)!,
                CultureInfo.InvariantCulture))
        };
    }

    private sealed class LocalDateTimeHandler : SqlMapper.TypeHandler<S.ScalarValue.LocalDateTime>
    {
        public override void SetValue(IDbDataParameter parameter, S.ScalarValue.LocalDateTime? value) =>
            ConfigureLocalDateTimeParameter(parameter, value);

        public override S.ScalarValue.LocalDateTime Parse(object value) => value switch
        {
            DateTime dateTime => (S.ScalarValue.LocalDateTime)S.ScalarValue.NewLocalDateTime(dateTime),
            _ => (S.ScalarValue.LocalDateTime)S.ScalarValue.NewLocalDateTime(DateTime.Parse(
                Convert.ToString(value, CultureInfo.InvariantCulture)!,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None))
        };
    }

    private sealed class OffsetDateTimeHandler : SqlMapper.TypeHandler<S.ScalarValue.OffsetDateTime>
    {
        public override void SetValue(IDbDataParameter parameter, S.ScalarValue.OffsetDateTime? value) =>
            ConfigureOffsetDateTimeParameter(parameter, value);

        public override S.ScalarValue.OffsetDateTime Parse(object value) => value switch
        {
            DateTimeOffset dateTimeOffset => (S.ScalarValue.OffsetDateTime)S.ScalarValue.NewOffsetDateTime(dateTimeOffset),
            _ => (S.ScalarValue.OffsetDateTime)S.ScalarValue.NewOffsetDateTime(DateTimeOffset.Parse(
                Convert.ToString(value, CultureInfo.InvariantCulture)!,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None))
        };
    }

    internal static bool IsProviderParameter(IDbDataParameter parameter, string expectedFullName)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedFullName);

        for (var type = parameter.GetType(); type is not null; type = type.BaseType)
        {
            if (string.Equals(type.FullName, expectedFullName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal static void SetProviderEnum(object parameter, string propertyName, string enumName)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        var property = parameter.GetType().GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException(
                $"Provider parameter type '{parameter.GetType().FullName}' does not expose '{propertyName}'.");
        if (!property.CanWrite || !property.PropertyType.IsEnum)
        {
            throw new InvalidOperationException(
                $"Provider parameter property '{parameter.GetType().FullName}.{propertyName}' is not a writable enum.");
        }

        property.SetValue(parameter, Enum.Parse(property.PropertyType, enumName, ignoreCase: false));
    }

    internal static object CreateFirebirdZonedDateTime(
        IDbDataParameter parameter,
        DateTimeOffset value)
    {
        var type = parameter.GetType().Assembly.GetType(
            FirebirdZonedDateTimeType,
            throwOnError: true,
            ignoreCase: false)!;
        return Activator.CreateInstance(
                   type,
                   value.UtcDateTime,
                   "UTC")
               ?? throw new InvalidOperationException(
                   "Firebird zoned timestamp value could not be constructed.");
    }
}
