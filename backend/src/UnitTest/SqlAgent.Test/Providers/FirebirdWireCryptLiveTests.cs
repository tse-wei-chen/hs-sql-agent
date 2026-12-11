using System.Data;
using FirebirdSql.Data.FirebirdClient;
using HsSqlAgent.SqlCore.Models;
using Testcontainers.FirebirdSql;
using Xunit;

namespace SqlAgent.Test.Providers;

// Two distinct server policies, each started once and shared by the suite.
// The incompatible server is isolated; no production configuration changes.
public sealed class FirebirdWireCryptFixture : IAsyncLifetime
{
    private readonly FirebirdSqlContainer _required = Build("Required");
    private readonly FirebirdSqlContainer _disabled = Build("Disabled");

    private static FirebirdSqlContainer Build(string wireCrypt) =>
        new FirebirdSqlBuilder("firebirdsql/firebird:5.0.4-bookworm")
            .WithEnvironment("FIREBIRD_CONF_WireCrypt", wireCrypt)
            .Build();

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartBoundedAsync(_required, "Required", ct);
        await StartBoundedAsync(_disabled, "Disabled", ct);
    }

    private static async Task StartBoundedAsync(FirebirdSqlContainer container, string policy, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        Console.WriteLine($"Starting Firebird WireCrypt={policy} fixture.");
        try
        {
            await container.StartAsync(deadline.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"Firebird WireCrypt={policy} fixture did not become ready within the startup deadline.", ex);
        }
        Console.WriteLine($"Firebird WireCrypt={policy} fixture ready.");
    }

    internal FbConnection CreateConnection(bool serverRequiresEncryption, bool clientRequiresEncryption)
    {
        var container = serverRequiresEncryption ? _required : _disabled;
        var endpoint = new FbConnectionStringBuilder(container.GetConnectionString());
        var model = new BuildDbConnectionModelBase
        {
            Host = endpoint.DataSource,
            Port = endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Username = endpoint.UserID,
            Password = endpoint.Password,
            Database = endpoint.Database,
            ExtraSettings = """{"WireCrypt":"Required"}"""
        };
        var provider = new FirebirdProvider();
        var settings = new FbConnectionStringBuilder(provider.BuildConnectionString(model))
        {
            Pooling = false,
            ConnectionTimeout = 10
        };
        // Only the healthy plaintext control explicitly relaxes the client.
        // The production Required connection is never overridden.
        if (!clientRequiresEncryption)
            settings.WireCrypt = FbWireCrypt.Disabled;
        return (FbConnection)provider.CreateConnection(settings.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _disabled.DisposeAsync();
        }
        finally
        {
            await _required.DisposeAsync();
        }
    }
}

[CollectionDefinition("Firebird WireCrypt", DisableParallelization = true)]
public sealed class FirebirdWireCryptCollection { }

[Collection("Firebird WireCrypt")]
public sealed class FirebirdWireCryptLiveTests(FirebirdWireCryptFixture fixture)
    : IClassFixture<FirebirdWireCryptFixture>
{
    [Fact]
    public async Task Required_NegotiatesEncryptedAttachment()
    {
        await AssertWireStateAsync(serverRequiresEncryption: true, clientRequiresEncryption: true, expected: true);
    }

    [Fact]
    public async Task Required_RejectsServerWithEncryptionDisabled()
    {
        // Same host, credentials and database must be reachable with an
        // explicitly unencrypted control, not merely a generic failed open.
        await AssertWireStateAsync(serverRequiresEncryption: false, clientRequiresEncryption: false, expected: false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var connection = fixture.CreateConnection(serverRequiresEncryption: false, clientRequiresEncryption: true);
        var error = await Assert.ThrowsAsync<FbException>(() => connection.OpenAsync(ct));
        // isc_wirecrypt_incompatible: not a login, DNS or timeout failure.
        Assert.True(error.ErrorCode == 335545064 ||
            error.Errors.Cast<FbError>().Any(item => item.Number == 335545064), error.ToString());
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    private async Task AssertWireStateAsync(bool serverRequiresEncryption, bool clientRequiresEncryption, bool expected)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var connection = fixture.CreateConnection(serverRequiresEncryption, clientRequiresEncryption);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT MON$WIRE_ENCRYPTED, MON$WIRE_CRYPT_PLUGIN FROM MON$ATTACHMENTS WHERE MON$ATTACHMENT_ID = CURRENT_CONNECTION";
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(expected, reader.GetBoolean(0));
        if (expected)
            Assert.False(string.IsNullOrWhiteSpace(reader.GetString(1)));
        else
            Assert.True(reader.IsDBNull(1) || string.IsNullOrWhiteSpace(reader.GetString(1)));
        Assert.False(await reader.ReadAsync(ct));
    }
}
