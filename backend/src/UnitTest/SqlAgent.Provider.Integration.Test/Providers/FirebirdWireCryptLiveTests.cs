using HsSqlAgent.Provider.Abstractions;
using System.Data;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FirebirdSql.Data.FirebirdClient;
using HsSqlCore.Compiler.Models;
using Xunit;

namespace SqlAgent.Test.Providers;

// Two distinct server policies, each started once and shared by the suite.
// The incompatible server is isolated; no production configuration changes.
public sealed class FirebirdWireCryptFixture : IAsyncLifetime
{
    private readonly IContainer _required = Build("Required");
    private readonly IContainer _disabled = Build("Disabled");

    private const string Database = "/var/lib/firebird/data/wirecrypt.fdb";
    private const string Username = "tls_user";
    private const string Password = "FixtureOnly_Wire2026!";

    // The generic module's image health check did not reach ready with this
    // image/policy. Wait for the native listener; the tests themselves must
    // still establish real authenticated attachments and query wire state.
    private static IContainer Build(string wireCrypt) =>
        new ContainerBuilder("firebirdsql/firebird:5.0.4-bookworm")
            .WithEnvironment("FIREBIRD_DATABASE", Database)
            .WithEnvironment("FIREBIRD_USER", Username)
            .WithEnvironment("FIREBIRD_PASSWORD", Password)
            .WithEnvironment("FIREBIRD_CONF_WireCrypt", wireCrypt)
            .WithPortBinding(3050, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(3050))
            .WithOutputConsumer(Consume.RedirectStdoutAndStderrToConsole())
            .Build();

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartBoundedAsync(_required, "Required", ct);
        await StartBoundedAsync(_disabled, "Disabled", ct);
    }

    private static async Task StartBoundedAsync(IContainer container, string policy, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        Console.WriteLine($"Starting Firebird WireCrypt={policy} fixture.");
        try
        {
            await container.StartAsync(deadline.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            (ex is TimeoutException || ex is OperationCanceledException && deadline.IsCancellationRequested))
        {
            throw new TimeoutException($"Firebird WireCrypt={policy} fixture did not become ready within the startup deadline.", ex);
        }
        Console.WriteLine($"Firebird WireCrypt={policy} fixture ready.");
    }

    internal FbConnection CreateConnection(bool serverRequiresEncryption, bool clientRequiresEncryption)
    {
        var container = serverRequiresEncryption ? _required : _disabled;
        var model = new BuildDbConnectionModelBase
        {
            Host = container.Hostname,
            Port = container.GetMappedPublicPort(3050).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Username = Username,
            Password = Password,
            Database = Database,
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
