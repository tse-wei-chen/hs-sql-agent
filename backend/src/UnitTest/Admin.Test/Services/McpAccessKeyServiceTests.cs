using System.Security.Cryptography;
using System.Text;
using Admin.Service.Data;
using Admin.Service.Data.Entites;
using Admin.Service.Interfaces;
using Admin.Service.Models;
using Admin.Service.Services;
using Common.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Moq.EntityFrameworkCore;
using Xunit;

namespace Admin.Test.Services;

public class McpAccessKeyServiceTests
{
    private readonly Mock<IAdminContext> _contextMock;
    private readonly Mock<IOptions<McpKeySettings>> _settingsMock;
    private readonly Mock<ICryptoService> _cryptoServiceMock;
    private readonly Mock<ICacheService> _cacheMock;
    private readonly Mock<ISecurityPolicyRuntimeState> _securityPolicyRuntimeStateMock;
    private readonly McpAccessKeyService _service;
    private readonly string _testHmacSecret = "12345678901234567890123456789012";

    public McpAccessKeyServiceTests()
    {
        _contextMock = new Mock<IAdminContext>();

        _settingsMock = new Mock<IOptions<McpKeySettings>>();
        _settingsMock.Setup(s => s.Value).Returns(new McpKeySettings { HmacSecretKey = _testHmacSecret });

        _cryptoServiceMock = new Mock<ICryptoService>();
        _cryptoServiceMock.Setup(c => c.EncryptText(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string? plain, byte[] key) => plain != null ? $"ENCRYPTED_{plain}" : null);
        _cryptoServiceMock.Setup(c => c.DecryptText(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string? cipher, byte[] key) => cipher?.Replace("ENCRYPTED_", ""));
        _cacheMock = new Mock<ICacheService>();
        _securityPolicyRuntimeStateMock = new Mock<ISecurityPolicyRuntimeState>();
        _securityPolicyRuntimeStateMock.Setup(x => x.GetCurrent()).Returns(new SecurityPolicyModel
        {
            KeyPermitLimit = 120,
            KeyWindowSeconds = 60
        });

        // Default empty DbSet to prevent null reference errors
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey>());
        _contextMock.Setup(c => c.DbManagement).ReturnsDbSet(new List<DbManagement>());
        _contextMock.Setup(c => c.CustomSqlTools).ReturnsDbSet(new List<CustomSqlTool>());

        _service = new McpAccessKeyService(
            _contextMock.Object,
            _settingsMock.Object,
            _cryptoServiceMock.Object,
            _cacheMock.Object,
            _securityPolicyRuntimeStateMock.Object);
    }

    #region IssueKeyAsync Tests


    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" , , ")]
    public async Task IssueKeyAsync_UnspecifiedOrEmptyTools_GrantsOnlyFourReadOnlyBuiltIns(string? allowedTools)
    {
        var result = await _service.IssueKeyAsync(
            new IssueMcpAccessKeyModel
            {
                Name = "least-privilege-key",
                DbManagementId = 7,
                AllowedTools = allowedTools
            }, "tester", TestContext.Current.CancellationToken);

        Assert.Equal("get_schemas,get_tables,get_columns,execute_query_sql", result.AllowedTools);
        Assert.DoesNotContain("execute_dml_sql", result.AllowedTools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("execute_ddl_sql", result.AllowedTools, StringComparison.OrdinalIgnoreCase);
        _contextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }


    [Fact]
    public async Task IssueKeyAsync_ShouldRejectDraftCustomTool()
    {
        _contextMock.Setup(c => c.CustomSqlTools).ReturnsDbSet(new List<CustomSqlTool>
        {
            new() { Id = 1, Name = "draft_report", Status = CustomSqlToolStatuses.Draft, DbManagementId = 7 }
        });

        var error = await Assert.ThrowsAsync<ArgumentException>(() => _service.IssueKeyAsync(
            new IssueMcpAccessKeyModel
            {
                Name = "draft-key",
                DbManagementId = 7,
                AllowedTools = "draft_report"
            },
            "admin",
            TestContext.Current.CancellationToken));

        Assert.Contains("not currently published", error.Message);
        _contextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task IssueKeyAsync_ShouldAcceptPublishedRevisionNameForSelectedDatabase()
    {
        var revision = new CustomSqlToolRevision
        {
            Id = 11,
            CustomSqlToolId = 1,
            DbManagementId = 7,
            Name = "published_report"
        };
        _contextMock.Setup(c => c.CustomSqlTools).ReturnsDbSet(new List<CustomSqlTool>
        {
            new()
            {
                Id = 1,
                Name = "unpublished_draft_name",
                Status = CustomSqlToolStatuses.Published,
                PublishedRevisionId = revision.Id,
                PublishedRevision = revision
            }
        });

        var result = await _service.IssueKeyAsync(
            new IssueMcpAccessKeyModel
            {
                Name = "published-key",
                DbManagementId = 7,
                AllowedTools = "published_report"
            },
            "admin",
            TestContext.Current.CancellationToken);

        Assert.Equal("published_report", result.AllowedTools);
    }

    [Fact]
    public async Task IssueKeyAsync_ShouldThrowArgumentException_WhenNameIsMissing()
    {
        // Arrange
        var request = new IssueMcpAccessKeyModel { Name = "" };

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _service.IssueKeyAsync(request, "tester", TestContext.Current.CancellationToken));
        Assert.Contains("Key name is required", ex.Message);
    }


    [Fact]
    public async Task IssueKeyAsync_ShouldThrowArgumentException_WhenCorsOriginIsInvalid()
    {
        // Arrange
        var request = new IssueMcpAccessKeyModel { Name = "Test", CorsAllowedOrigins = "not-a-valid-url" };

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _service.IssueKeyAsync(request, "tester", TestContext.Current.CancellationToken));
        Assert.Contains("Invalid CORS origin", ex.Message);
    }

    [Fact]
    public async Task IssueKeyAsync_ShouldNormalizeCorsOriginsAndIssueKey_WhenRequestIsValid()
    {
        // Arrange
        var request = new IssueMcpAccessKeyModel
        {
            Name = "   Test Key   ",
            DbManagementId = 1,
            CorsAllowedOrigins = "http://localhost:3000, HTTPS://API.EXAMPLE.COM/; http://localhost:3000  "
        };

        var mockDbSet = new Mock<Microsoft.EntityFrameworkCore.DbSet<McpAccessKey>>();
        _contextMock.Setup(c => c.McpAccessKeys).Returns(mockDbSet.Object);

        // Act
        var result = await _service.IssueKeyAsync(request, "tester", TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(result);
        Assert.Equal("Test Key", result.Name);
        Assert.Equal("http://localhost:3000,https://api.example.com", result.CorsAllowedOrigins);
        Assert.NotNull(result.PlaintextKey);

        mockDbSet.Verify(m => m.Add(It.Is<McpAccessKey>(e =>
            e.Name == "Test Key" &&
            e.CorsAllowedOrigins == "http://localhost:3000,https://api.example.com" &&
            e.DbManagementId == 1 &&
            e.CreatedBy == "tester" &&
            e.IsActive == true
        )), Times.Once);

        _contextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task IssueKeyAsync_ShouldPersistExplicitCustomRateLimit()
    {
        var request = new IssueMcpAccessKeyModel
        {
            Name = "Custom quota",
            RateLimitMode = McpKeyRateLimitMode.Custom,
            PermitLimitOverride = 500,
            WindowSecondsOverride = 30
        };
        var mockDbSet = new Mock<Microsoft.EntityFrameworkCore.DbSet<McpAccessKey>>();
        _contextMock.Setup(c => c.McpAccessKeys).Returns(mockDbSet.Object);

        var result = await _service.IssueKeyAsync(request, "tester", TestContext.Current.CancellationToken);

        Assert.Equal(McpKeyRateLimitMode.Custom, result.RateLimitMode);
        Assert.Equal(500, result.PermitLimitOverride);
        Assert.Equal(30, result.WindowSecondsOverride);
        mockDbSet.Verify(x => x.Add(It.Is<McpAccessKey>(key =>
            key.RateLimitMode == McpKeyRateLimitMode.Custom &&
            key.PermitLimitOverride == 500 &&
            key.WindowSecondsOverride == 30)), Times.Once);
    }

    [Fact]
    public async Task IssueKeyAsync_ShouldRejectIncompleteCustomRateLimit()
    {
        var request = new IssueMcpAccessKeyModel
        {
            Name = "Broken quota",
            RateLimitMode = McpKeyRateLimitMode.Custom,
            PermitLimitOverride = 10
        };

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => _service.IssueKeyAsync(request, "tester", TestContext.Current.CancellationToken));

        Assert.Contains("WindowSecondsOverride", exception.Message);
    }

    #endregion

    #region ListKeysAsync Tests

    [Fact]
    public async Task ListKeysAsync_ShouldReportEffectiveStatusAndDatabase()
    {
        var keys = new List<McpAccessKey>
        {
            new()
            {
                Id = 1,
                Name = "usable",
                KeyPrefix = "usable01",
                IsActive = true,
                DbManagementId = 10,
                CreatedAt = DateTime.UtcNow
            },
            new()
            {
                Id = 2,
                Name = "expired",
                KeyPrefix = "expired1",
                IsActive = true,
                DbManagementId = 10,
                ExpiresAt = DateTime.UtcNow.AddMinutes(-1),
                CreatedAt = DateTime.UtcNow.AddMinutes(-1)
            }
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(keys);
        _contextMock.Setup(c => c.DbManagement).ReturnsDbSet(new List<DbManagement>
        {
            new() { Id = 10, Name = "Orders", SqlProvider = "PostgreSQL" }
        });

        var result = await _service.ListKeysAsync(TestContext.Current.CancellationToken);

        var usable = Assert.Single(result, x => x.Id == 1);
        Assert.True(usable.IsActive);
        Assert.False(usable.IsExpired);
        Assert.Equal("Orders", usable.DbManagementName);
        Assert.Equal("PostgreSQL", usable.SqlProvider);
        Assert.Equal(McpKeyRateLimitMode.Inherit, usable.RateLimitMode);
        Assert.Equal(120, usable.EffectivePermitLimit);
        Assert.Equal(60, usable.EffectiveWindowSeconds);

        var expired = Assert.Single(result, x => x.Id == 2);
        Assert.False(expired.IsActive);
        Assert.True(expired.IsExpired);
    }

    [Fact]
    public async Task ListKeysAsync_ShouldKeepMissingDatabaseIdVisible()
    {
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey>
        {
            new()
            {
                Id = 1,
                Name = "orphan",
                KeyPrefix = "orphan01",
                IsActive = false,
                DbManagementId = 99,
                CreatedAt = DateTime.UtcNow
            }
        });

        var item = Assert.Single(await _service.ListKeysAsync(TestContext.Current.CancellationToken));

        Assert.Equal(99, item.DbManagementId);
        Assert.Null(item.DbManagementName);
    }

    [Fact]
    public async Task ListKeysAsync_ShouldFlagActiveKeysExpiringWithinSevenDays()
    {
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey>
        {
            new()
            {
                Id = 1, Name = "soon", KeyPrefix = "soon-key", IsActive = true,
                ExpiresAt = DateTime.UtcNow.AddDays(3), CreatedAt = DateTime.UtcNow
            },
            new()
            {
                Id = 2, Name = "later", KeyPrefix = "laterkey", IsActive = true,
                ExpiresAt = DateTime.UtcNow.AddDays(10), CreatedAt = DateTime.UtcNow
            }
        });

        var result = await _service.ListKeysAsync(TestContext.Current.CancellationToken);

        Assert.True(Assert.Single(result, x => x.Id == 1).IsExpiringSoon);
        Assert.False(Assert.Single(result, x => x.Id == 2).IsExpiringSoon);
    }

    #endregion

    #region Lifecycle Tests


    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task UpdateKeyAsync_BlankSelection_CannotTurnLimitedKeyIntoUnrestrictedKey(string? allowedTools)
    {
        var key = new McpAccessKey
        {
            Id = 3,
            Name = "limited",
            KeyPrefix = "12345678",
            KeyHash = GenerateTestHash("12345678-secret"),
            IsActive = true,
            AllowedTools = "get_tables"
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey> { key });

        var result = await _service.UpdateKeyAsync(3,
            new UpdateMcpAccessKeyRequest { Name = "limited", AllowedTools = allowedTools },
            "tester", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("get_schemas,get_tables,get_columns,execute_query_sql", key.AllowedTools);
        Assert.Equal(key.AllowedTools, result.AllowedTools);
    }

    [Fact]
    public async Task RotateKeyAsync_LegacyUnrestrictedKey_PreservesHistoricalGrantExplicitly()
    {
        var key = new McpAccessKey
        {
            Id = 7,
            Name = "legacy",
            KeyPrefix = "12345678",
            KeyHash = GenerateTestHash("12345678-secret"),
            IsActive = true,
            AllowedTools = null
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey> { key });

        var result = await _service.RotateKeyAsync(
            7, new RotateMcpAccessKeyRequest { GracePeriodMinutes = 0 },
            "tester", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Null(result.AllowedTools);
    }

    [Fact]
    public async Task CloneKeyAsync_LegacyUnrestrictedKey_PreservesHistoricalGrantExplicitly()
    {
        var key = new McpAccessKey
        {
            Id = 7,
            Name = "legacy",
            KeyPrefix = "12345678",
            KeyHash = GenerateTestHash("12345678-secret"),
            IsActive = true,
            AllowedTools = null
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey> { key });

        var result = await _service.CloneKeyAsync(
            7, new CloneMcpAccessKeyRequest { Name = "legacy-copy" },
            "tester", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Null(result.AllowedTools);
    }



    [Fact]
    public async Task UpdateKeyAsync_ShouldUpdateConfigurationAndInvalidateValidationCache()
    {
        var key = new McpAccessKey
        {
            Id = 1,
            Name = "old",
            KeyPrefix = "12345678",
            KeyHash = GenerateTestHash("12345678-secret"),
            IsActive = true
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey> { key });

        var result = await _service.UpdateKeyAsync(
            1,
            new UpdateMcpAccessKeyRequest
            {
                Name = "new",
                ExpiresAt = DateTime.UtcNow.AddDays(30),
                AllowedTools = "get_tables,get_columns",
                CorsAllowedOrigins = "HTTPS://APP.EXAMPLE.COM/",
                DbManagementId = 5,
                TableWhitelist = "public.users"
            },
            "tester",
            TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("new", key.Name);
        Assert.Equal("https://app.example.com", key.CorsAllowedOrigins);
        Assert.Equal(5, key.DbManagementId);

        var validationCacheKey = McpAccessKeyCacheKeys.ForStoredHash(key.KeyHash);
        _cacheMock.Verify(c => c.SetAsync(
            validationCacheKey,
            It.Is<McpAccessKeyValidationResult>(cached =>
                !cached.IsValid &&
                cached.Reason == "Key configuration is changing."),
            It.IsAny<TimeSpan?>(),
            CancellationToken.None), Times.Once);
        _cacheMock.Verify(c => c.RemoveAsync(
            validationCacheKey,
            CancellationToken.None), Times.Once);
        _cacheMock.Verify(c => c.SetAsync(
            McpAccessKeyCacheKeys.ForChangedKeyId(key.Id),
            true,
            It.IsAny<TimeSpan?>(),
            CancellationToken.None), Times.Once);

    }


    [Fact]
    public async Task RotateKeyAsync_ShouldIssueReplacementAndImmediatelyRevokeOldKey()
    {
        var key = new McpAccessKey
        {
            Id = 1,
            Name = "production",
            KeyPrefix = "12345678",
            KeyHash = GenerateTestHash("12345678-secret"),
            IsActive = true,
            AllowedTools = "get_tables",
            DbManagementId = 5
        };
        var keys = new List<McpAccessKey> { key };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(keys);

        var result = await _service.RotateKeyAsync(
            1,
            new RotateMcpAccessKeyRequest
            {
                GracePeriodMinutes = 0,
                ExpiresAt = DateTime.UtcNow.AddDays(30)
            },
            "tester",
            TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.NotEmpty(result.PlaintextKey);
        Assert.Equal("get_tables", result.AllowedTools);
        Assert.False(key.IsActive);
        Assert.NotNull(key.RevokedAt);

        var validationCacheKey = McpAccessKeyCacheKeys.ForStoredHash(key.KeyHash);
        _cacheMock.Verify(c => c.SetAsync(
            validationCacheKey,
            It.Is<McpAccessKeyValidationResult>(cached =>
                !cached.IsValid &&
                cached.Reason == "Key revoked."),
            It.Is<TimeSpan?>(expiry => expiry.HasValue && expiry.Value > TimeSpan.FromMinutes(5)),
            CancellationToken.None), Times.Once);
        _cacheMock.Verify(c => c.RemoveAsync(
            validationCacheKey,
            CancellationToken.None), Times.Never);
        _cacheMock.Verify(c => c.SetAsync(
            McpAccessKeyCacheKeys.ForRevokedKeyId(key.Id),
            true,
            It.IsAny<TimeSpan?>(),
            CancellationToken.None), Times.Once);

    }


    [Fact]
    public async Task RotateKeyAsync_ShouldKeepOldKeyActiveOnlyForGracePeriod()
    {
        var key = new McpAccessKey
        {
            Id = 1,
            Name = "production",
            KeyPrefix = "12345678",
            KeyHash = GenerateTestHash("12345678-secret"),
            IsActive = true
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey> { key });
        var before = DateTime.UtcNow.AddMinutes(14);

        await _service.RotateKeyAsync(
            1,
            new RotateMcpAccessKeyRequest { GracePeriodMinutes = 15 },
            "tester",
            TestContext.Current.CancellationToken);

        Assert.True(key.IsActive);
        Assert.Null(key.RevokedAt);
        Assert.True(key.ExpiresAt >= before && key.ExpiresAt <= DateTime.UtcNow.AddMinutes(16));

        var validationCacheKey = McpAccessKeyCacheKeys.ForStoredHash(key.KeyHash);
        _cacheMock.Verify(c => c.SetAsync(
            validationCacheKey,
            It.Is<McpAccessKeyValidationResult>(cached =>
                !cached.IsValid &&
                cached.Reason == "Key configuration is changing."),
            It.IsAny<TimeSpan?>(),
            CancellationToken.None), Times.Once);
        _cacheMock.Verify(c => c.RemoveAsync(
            validationCacheKey,
            CancellationToken.None), Times.Once);
        _cacheMock.Verify(c => c.SetAsync(
            McpAccessKeyCacheKeys.ForChangedKeyId(key.Id),
            true,
            It.IsAny<TimeSpan?>(),
            CancellationToken.None), Times.Once);

    }

    [Fact]
    public async Task CloneKeyAsync_ShouldCopyConfigurationAndReturnOneTimeSecret()
    {
        var source = new McpAccessKey
        {
            Id = 1,
            Name = "source",
            KeyPrefix = "12345678",
            KeyHash = GenerateTestHash("12345678-secret"),
            IsActive = false,
            AllowedTools = "get_tables",
            CorsAllowedOrigins = "https://app.example.com",
            DbManagementId = 5,
            TableWhitelist = "public.users",
            RateLimitMode = McpKeyRateLimitMode.Unlimited
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey> { source });

        var result = await _service.CloneKeyAsync(
            1,
            new CloneMcpAccessKeyRequest
            {
                Name = "copy",
                ExpiresAt = DateTime.UtcNow.AddDays(7)
            },
            "tester",
            TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("copy", result.Name);
        Assert.Equal("get_tables", result.AllowedTools);
        Assert.Equal("https://app.example.com", result.CorsAllowedOrigins);
        Assert.Equal(5, result.DbManagementId);
        Assert.Equal("public.users", result.TableWhitelist);
        Assert.Equal(McpKeyRateLimitMode.Unlimited, result.RateLimitMode);
        Assert.NotEmpty(result.PlaintextKey);
    }

    #endregion

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 15)]
    [InlineData(true, 15)]
    public async Task RotateKeyAsync_StaleRedemptionCannotPersistAnotherReplacement(bool revokeWinner, int graceMinutes)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options;
        await using var winner = new AdminContext(options);
        await winner.Database.EnsureCreatedAsync(ct);
        McpAccessKeyService Service(AdminContext db) => new(db, _settingsMock.Object,
            _cryptoServiceMock.Object, _cacheMock.Object, _securityPolicyRuntimeStateMock.Object);
        var first = Service(winner);
        // Earlier expiry than grace: rotation must mutate the predecessor even when expiry is unchanged.
        var issued = await first.IssueKeyAsync(new IssueMcpAccessKeyModel
        {
            Name = "race", ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        }, "setup", ct);
        await using var loser = new AdminContext(options);
        await loser.McpAccessKeys.SingleAsync(x => x.Id == issued.Id, ct);
        var second = Service(loser);
        if (revokeWinner)
            Assert.True(await first.RevokeKeyAsync(issued.Id, "winner", ct));
        else
            Assert.NotNull(await first.RotateKeyAsync(issued.Id,
                new RotateMcpAccessKeyRequest { GracePeriodMinutes = graceMinutes }, "winner", ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => second.RotateKeyAsync(issued.Id,
            new RotateMcpAccessKeyRequest { GracePeriodMinutes = graceMinutes }, "loser", ct));
        await using var verified = new AdminContext(options);
        Assert.Equal(revokeWinner ? 1 : 2, await verified.McpAccessKeys.CountAsync(ct));
    }

    [Fact]
    public async Task RotateKeyAsync_GracePredecessorCannotRotateAgainOrExtendItsGrant()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options;
        await using var context = new AdminContext(options);
        await context.Database.EnsureCreatedAsync(ct);
        var service = new McpAccessKeyService(context, _settingsMock.Object, _cryptoServiceMock.Object,
            _cacheMock.Object, _securityPolicyRuntimeStateMock.Object);
        var original = await service.IssueKeyAsync(new IssueMcpAccessKeyModel { Name = "grace" }, "setup", ct);
        var replacement = Assert.IsType<McpAccessKeyIssueResult>(await service.RotateKeyAsync(original.Id,
            new RotateMcpAccessKeyRequest { GracePeriodMinutes = 15 }, "admin", ct));
        Assert.True((await service.ValidateAsync(original.PlaintextKey, ct)).IsValid);
        Assert.True((await service.ValidateAsync(replacement.PlaintextKey, ct)).IsValid);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RotateKeyAsync(original.Id,
            new RotateMcpAccessKeyRequest { GracePeriodMinutes = 30 }, "admin", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateKeyAsync(original.Id,
            new UpdateMcpAccessKeyRequest { Name = "extended", ExpiresAt = DateTime.UtcNow.AddDays(1) }, "admin", ct));
        Assert.True(await service.RevokeKeyAsync(original.Id, "admin", ct));
        Assert.False((await service.ValidateAsync(original.PlaintextKey, ct)).IsValid);
        Assert.True((await service.ValidateAsync(replacement.PlaintextKey, ct)).IsValid);
    }

    [Fact]
    public async Task ValidateAsync_UsesCommittedGrantAndBoundDestinationAndRejectsMissingDatabase()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options;
        await using var writer = new AdminContext(options);
        await writer.Database.EnsureCreatedAsync(ct);
        var database = new DbManagement { Name = "target", SqlProvider = "Postgres", Host = "old.example.test" };
        writer.DbManagement.Add(database);
        await writer.SaveChangesAsync(ct);
        McpAccessKeyService Service(AdminContext db) => new(db, _settingsMock.Object,
            _cryptoServiceMock.Object, _cacheMock.Object, _securityPolicyRuntimeStateMock.Object);
        var service = Service(writer);
        var key = await service.IssueKeyAsync(new IssueMcpAccessKeyModel
        {
            Name = "bound", DbManagementId = database.Id, AllowedTools = "get_tables,execute_dml_sql"
        }, "setup", ct);
        await using var reader = new AdminContext(options);
        var validator = Service(reader);
        var initial = await validator.ValidateAsync(key.PlaintextKey, ct);
        Assert.True(initial.IsValid);
        Assert.Contains("execute_dml_sql", initial.AllowedTools);
        Assert.Equal("old.example.test", initial.DatabaseConfiguration?.Host);

        await service.UpdateKeyAsync(key.Id, new UpdateMcpAccessKeyRequest
        {
            Name = "bound", DbManagementId = database.Id, AllowedTools = "get_tables"
        }, "admin", ct);
        database.Host = "new.example.test";
        await writer.SaveChangesAsync(ct);
        var current = await validator.ValidateAsync(key.PlaintextKey, ct);
        Assert.True(current.IsValid);
        Assert.Equal("get_tables", current.AllowedTools);
        Assert.Equal("new.example.test", current.DatabaseConfiguration?.Host);

        // Model a missing destination from a concurrent delete or imported store.
        writer.DbManagement.Remove(database);
        await writer.SaveChangesAsync(ct);
        Assert.False((await validator.ValidateAsync(key.PlaintextKey, ct)).IsValid);
    }

    #region ValidateAsync Tests

    private string GenerateTestHash(string plaintext)
    {
        var hmacSecretBytes = Encoding.UTF8.GetBytes(_testHmacSecret);
        var hashBytes = HMACSHA256.HashData(hmacSecretBytes, Encoding.UTF8.GetBytes(plaintext));
        return Convert.ToBase64String(hashBytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ValidateAsync_ShouldReturnFalse_WhenRawKeyIsMissingOrWhitespace(string? rawKey)
    {
        // Act
        var result = await _service.ValidateAsync(rawKey!, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsValid);
        Assert.Equal("Missing key.", result.Reason);
    }

    [Fact]
    public async Task ValidateAsync_ShouldReturnFalse_WhenKeyIsNotFoundByPrefix()
    {
        // Arrange
        var rawKey = "12345678-abcd";
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey>());

        // Act
        var result = await _service.ValidateAsync(rawKey, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsValid);
        Assert.Equal("Key not found.", result.Reason);
    }

    [Fact]
    public async Task ValidateAsync_ShouldReturnFalse_WhenPrefixMatchesButHashDoesNot()
    {
        // Arrange
        var rawKey = "12345678-invalid-secret";
        var prefix = "12345678";

        var keys = new List<McpAccessKey>
        {
            new() { KeyPrefix = prefix, KeyHash = "ZGlmZmVyZW50X2hhc2g=", IsActive = true }
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(keys);

        // Act
        var result = await _service.ValidateAsync(rawKey, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsValid);
        Assert.Equal("Key not found.", result.Reason);
    }

    [Fact]
    public async Task ValidateAsync_ShouldReturnFalse_WhenKeyIsFoundButNotActive()
    {
        // Arrange
        var rawKey = "12345678-secret";
        var prefix = "12345678";

        var keys = new List<McpAccessKey>
        {
            new() { KeyPrefix = prefix, KeyHash = GenerateTestHash(rawKey), IsActive = false }
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(keys);

        // Act
        var result = await _service.ValidateAsync(rawKey, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsValid);
        Assert.Equal("Key not found.", result.Reason); // The query filters by IsActive initially, so it won't be found
    }

    [Fact]
    public async Task ValidateAsync_ShouldReturnFalse_WhenKeyIsFoundButExpired()
    {
        // Arrange
        var rawKey = "12345678-secret";
        var prefix = "12345678";

        var keys = new List<McpAccessKey>
        {
            new() { KeyPrefix = prefix, KeyHash = GenerateTestHash(rawKey), IsActive = true, ExpiresAt = DateTime.UtcNow.AddMinutes(-5) }
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(keys);

        // Act
        var result = await _service.ValidateAsync(rawKey, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsValid);
        Assert.Equal("Key expired.", result.Reason);
    }


    [Fact]
    public async Task ValidateAsync_ShouldReturnTrueAndEncryptedRuntimeDatabaseConfiguration_WhenKeyIsValid()
    {
        var rawKey = "12345678-secret";
        var prefix = "12345678";
        var expiresAt = DateTime.UtcNow.AddHours(1);

        var keys = new List<McpAccessKey>
        {
            new()
            {
                Id = 1,
                Name = "Valid Key",
                KeyPrefix = prefix,
                KeyHash = GenerateTestHash(rawKey),
                IsActive = true,
                ExpiresAt = expiresAt,
                DbManagementId = 10,
                CorsAllowedOrigins = "http://localhost:3000,http://app.com"
            }
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(keys);
        _contextMock.Setup(c => c.DbManagement).ReturnsDbSet(new List<DbManagement>
        {
            new()
            {
                Id = 10,
                SqlProvider = "PostgreSQL",
                Host = "db.internal",
                Port = "5432",
                Username = "service",
                PasswordHash = "ENCRYPTED_db-password",
                Database = "app",
                ExtraSettings = "SSL Mode=Require"
            }
        });

        var result = await _service.ValidateAsync(rawKey, TestContext.Current.CancellationToken);

        Assert.True(result.IsValid);
        Assert.Null(result.Reason);
        Assert.Equal(1, result.KeyId);
        Assert.Equal("Valid Key", result.Name);
        Assert.Equal(10, result.DbManagementId);
        Assert.Equal(expiresAt, result.ExpiresAt);
        Assert.Equal("PostgreSQL", result.SqlProvider);

        Assert.NotNull(result.DatabaseConfiguration);
        Assert.Equal("db.internal", result.DatabaseConfiguration.Host);
        Assert.Equal("5432", result.DatabaseConfiguration.Port);
        Assert.Equal("service", result.DatabaseConfiguration.Username);
        Assert.Equal("ENCRYPTED_db-password", result.DatabaseConfiguration.PasswordHash);
        Assert.Equal("app", result.DatabaseConfiguration.Database);
        Assert.Equal("SSL Mode=Require", result.DatabaseConfiguration.ExtraSettings);

        Assert.NotNull(result.CorsAllowedOriginsSet);
        Assert.Contains("http://localhost:3000", result.CorsAllowedOriginsSet);
        Assert.Contains("http://app.com", result.CorsAllowedOriginsSet);
    }

    [Fact]
    public async Task RevokeKeyAsync_ShouldReturnFalse_WhenKeyNotFound()
    {
        // Arrange
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey>());

        // Act
        var result = await _service.RevokeKeyAsync(999, "tester", TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result);
        _contextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }


    [Fact]
    public async Task RevokeKeyAsync_ShouldDeactivateKeyAndPublishValidationTombstone_WhenKeyExists()
    {
        var key = new McpAccessKey
        {
            Id = 1,
            IsActive = true,
            KeyHash = GenerateTestHash("12345678-secret")
        };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey> { key });

        var result = await _service.RevokeKeyAsync(1, "tester", TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.False(key.IsActive);
        Assert.NotNull(key.RevokedAt);
        Assert.Equal("tester", key.RevokedBy);
        _contextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);

        var validationCacheKey = McpAccessKeyCacheKeys.ForStoredHash(key.KeyHash);
        _cacheMock.Verify(c => c.SetAsync(
            validationCacheKey,
            It.Is<McpAccessKeyValidationResult>(cached =>
                !cached.IsValid &&
                cached.Reason == "Key revoked."),
            It.Is<TimeSpan?>(expiry =>
                expiry.HasValue &&
                expiry.Value > TimeSpan.FromMinutes(5)),
            CancellationToken.None), Times.Once);
        _cacheMock.Verify(c => c.RemoveAsync(
            validationCacheKey,
            CancellationToken.None), Times.Never);
        _cacheMock.Verify(c => c.SetAsync(
            McpAccessKeyCacheKeys.ForRevokedKeyId(key.Id),
            true,
            It.IsAny<TimeSpan?>(),
            CancellationToken.None), Times.Once);

    }

    [Fact]
    public async Task TouchLastUsedAsync_ShouldUpdateLastUsedAt_WhenKeyExists()
    {
        // Arrange
        var key = new McpAccessKey { Id = 1 };
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey> { key });

        var beforeTouch = DateTime.UtcNow;

        // Act
        await _service.TouchLastUsedAsync(1, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(key.LastUsedAt);
        Assert.True(key.LastUsedAt >= beforeTouch);
        _contextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TouchLastUsedAsync_ShouldNotThrowOrSave_WhenKeyDoesNotExist()
    {
        // Arrange
        _contextMock.Setup(c => c.McpAccessKeys).ReturnsDbSet(new List<McpAccessKey>());

        // Act
        await _service.TouchLastUsedAsync(999, TestContext.Current.CancellationToken);

        // Assert
        _contextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    [Theory]
    [InlineData("database")]
    [InlineData("tools")]
    [InlineData("tables")]
    [InlineData("expiry")]
    [InlineData("rate")]
    public async Task IssueDelegatedKey_RejectsGrantOutsideCeiling(string dimension)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new AdminContext(new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var target = new DbManagement { Name = "allowed" };
        db.DbManagement.Add(target);
        await db.SaveChangesAsync(ct);
        var authority = new McpKeyDelegationAuthority([target.Id], DateTime.UtcNow.AddHours(2),
            new(["get_tables"], ["public.orders"], 10, 60));
        var request = new IssueMcpAccessKeyModel
        {
            Name = "child", DbManagementId = target.Id, AllowedTools = "get_tables",
            TableWhitelist = "public.orders", ExpiresAt = DateTime.UtcNow.AddHours(1),
            RateLimitMode = McpKeyRateLimitMode.Custom, PermitLimitOverride = 10, WindowSecondsOverride = 60
        };
        switch (dimension)
        {
            case "database": request.DbManagementId = target.Id + 1; break;
            case "tools": request.AllowedTools = null; break;
            case "tables": request.TableWhitelist = "*"; break;
            case "expiry": request.ExpiresAt = null; break;
            case "rate": request.RateLimitMode = McpKeyRateLimitMode.Unlimited; break;
        }
        var service = new McpAccessKeyService(db, _settingsMock.Object, _cryptoServiceMock.Object,
            _cacheMock.Object, _securityPolicyRuntimeStateMock.Object);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.IssueDelegatedKeyAsync(request, "machine", authority, ct));
        Assert.Empty(await db.McpAccessKeys.AsNoTracking().ToListAsync(ct));
    }

    [Fact]
    public async Task DelegatedLifecycle_ChecksPersistedSourceAndProposedGrant()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options;
        await using var db = new AdminContext(options);
        await db.Database.EnsureCreatedAsync(ct);
        var allowed = new DbManagement { Name = "allowed" };
        var other = new DbManagement { Name = "other" };
        db.DbManagement.AddRange(allowed, other);
        await db.SaveChangesAsync(ct);
        var authority = new McpKeyDelegationAuthority([allowed.Id, other.Id], DateTime.UtcNow.AddHours(2),
            new(["get_tables"], ["public.orders"], 10, 60));
        McpAccessKeyService Service(AdminContext context) => new(context, _settingsMock.Object,
            _cryptoServiceMock.Object, _cacheMock.Object, _securityPolicyRuntimeStateMock.Object);
        var issuer = Service(db);
        var expiry = DateTime.UtcNow.AddHours(1);
        var issued = await issuer.IssueDelegatedKeyAsync(new IssueMcpAccessKeyModel
        {
            Name = "child", DbManagementId = allowed.Id, AllowedTools = "get_tables",
            TableWhitelist = "public.orders", ExpiresAt = expiry,
            RateLimitMode = McpKeyRateLimitMode.Custom, PermitLimitOverride = 10, WindowSecondsOverride = 60
        }, "machine", authority, ct);
        var legacy = await issuer.IssueKeyAsync(new IssueMcpAccessKeyModel
        {
            Name = "legacy", DbManagementId = allowed.Id, AllowedTools = "get_tables", ExpiresAt = expiry
        }, "human", ct);

        await using var fresh = new AdminContext(options);
        var service = Service(fresh);
        var update = new UpdateMcpAccessKeyRequest
        {
            Name = "narrowed", DbManagementId = other.Id, AllowedTools = "get_tables",
            TableWhitelist = "public.orders", ExpiresAt = expiry,
            RateLimitMode = McpKeyRateLimitMode.Custom, PermitLimitOverride = 5, WindowSecondsOverride = 60
        };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.UpdateDelegatedKeyAsync(issued.Id, update, "machine", authority, ct));
        update.DbManagementId = allowed.Id;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.UpdateDelegatedKeyAsync(legacy.Id, update, "machine", authority, ct));
        Assert.NotNull(await service.UpdateDelegatedKeyAsync(issued.Id, update, "machine", authority, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RotateDelegatedKeyAsync(
            issued.Id, new RotateMcpAccessKeyRequest { ExpiresAt = authority.ExpiresAt.AddMinutes(1) }, "machine", authority, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RotateDelegatedKeyAsync(
            issued.Id, new RotateMcpAccessKeyRequest { ExpiresAt = expiry, GracePeriodMinutes = 10 }, "machine", authority, ct));
        var rotated = Assert.IsType<McpAccessKeyIssueResult>(await service.RotateDelegatedKeyAsync(
            issued.Id, new RotateMcpAccessKeyRequest { ExpiresAt = expiry }, "machine", authority, ct));
        Assert.Equal(5, rotated.PermitLimitOverride);
        Assert.False((await service.ValidateAsync(issued.PlaintextKey, ct)).IsValid);
        Assert.True((await service.ValidateAsync(rotated.PlaintextKey, ct)).IsValid);
        Assert.Equal(3, await fresh.McpAccessKeys.CountAsync(ct));
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelegatedMutation_RejectsStaleSourceAfterConcurrentGrantExpansion(bool rotate)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options;
        await using var winner = new AdminContext(options);
        await winner.Database.EnsureCreatedAsync(ct);
        var target = new DbManagement { Name = "target" };
        winner.DbManagement.Add(target);
        await winner.SaveChangesAsync(ct);
        var authority = new McpKeyDelegationAuthority([target.Id], DateTime.UtcNow.AddHours(2),
            new(["get_tables"], ["public.orders"], 10, 60));
        McpAccessKeyService Service(AdminContext db) => new(db, _settingsMock.Object,
            _cryptoServiceMock.Object, _cacheMock.Object, _securityPolicyRuntimeStateMock.Object);
        var expiry = DateTime.UtcNow.AddHours(1);
        var issued = await Service(winner).IssueDelegatedKeyAsync(new IssueMcpAccessKeyModel
        {
            Name = "original", DbManagementId = target.Id, AllowedTools = "get_tables",
            TableWhitelist = "public.orders", ExpiresAt = expiry,
            RateLimitMode = McpKeyRateLimitMode.Custom, PermitLimitOverride = 10, WindowSecondsOverride = 60
        }, "machine", authority, ct);

        await using var loser = new AdminContext(options);
        await loser.McpAccessKeys.SingleAsync(x => x.Id == issued.Id, ct);
        // A human administrator commits a grant that the machine is not
        // authorized to edit. The losing tracked source still looks bounded.
        var expanded = await winner.McpAccessKeys.SingleAsync(x => x.Id == issued.Id, ct);
        expanded.TableWhitelist = "public.orders,public.payroll";
        await winner.SaveChangesAsync(ct);

        if (rotate)
            await Assert.ThrowsAsync<InvalidOperationException>(() => Service(loser).RotateDelegatedKeyAsync(
                issued.Id, new RotateMcpAccessKeyRequest { ExpiresAt = expiry }, "machine", authority, ct));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => Service(loser).UpdateDelegatedKeyAsync(
                issued.Id, new UpdateMcpAccessKeyRequest
                {
                    Name = "stale-edit", DbManagementId = target.Id, AllowedTools = "get_tables",
                    TableWhitelist = "public.orders", ExpiresAt = expiry,
                    RateLimitMode = McpKeyRateLimitMode.Custom, PermitLimitOverride = 5, WindowSecondsOverride = 60
                }, "machine", authority, ct));

        await using var verified = new AdminContext(options);
        var persisted = await verified.McpAccessKeys.AsNoTracking().SingleAsync(ct);
        Assert.Equal("original", persisted.Name);
        Assert.Equal("public.orders,public.payroll", persisted.TableWhitelist);
        Assert.Equal(10, persisted.PermitLimitOverride);
        Assert.Null(persisted.RevokedAt);
        Assert.Null(persisted.RotatedAt);
    }

}
