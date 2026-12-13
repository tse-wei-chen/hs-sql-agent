using System.Security.Cryptography;
using System.Text;
using Auth.Service.Data;
using Auth.Service.Data.Entites;
using Auth.Service.Interfaces;
using Auth.Service.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HsSqlAgent.Server.Services;

public class MfaService : IMfaService
{
    private const string SecretPurpose = "HsSqlAgent.MfaSecret.v1";
    private const string IsolatedPrefix = "dp2:";
    private readonly IAuthContext context;
    private readonly IOptions<EnterpriseIdentitySettings> settings;
    private readonly IDataProtector _protector;
    private readonly IDataProtector? _legacyProtector;
    private readonly bool _isolated;
    private readonly IAuthRuntimeStateCache? _authRuntimeStateCache;

    public MfaService(IAuthContext context, IDataProtectionProvider dataProtectionProvider,
        IOptions<EnterpriseIdentitySettings> settings, IAuthRuntimeStateCache? authRuntimeStateCache = null)
    {
        this.context = context;
        this.settings = settings;
        _protector = dataProtectionProvider.CreateProtector(SecretPurpose);
        _authRuntimeStateCache = authRuntimeStateCache;
    }

    internal MfaService(IAuthContext context, IDataProtectionProvider dataProtectionProvider,
        IOptions<EnterpriseIdentitySettings> settings, IAuthRuntimeStateCache? authRuntimeStateCache,
        IDataProtectionProvider? legacyProvider)
        : this(context, dataProtectionProvider, settings, authRuntimeStateCache)
    {
        _isolated = true;
        _protector = dataProtectionProvider.CreateProtector("HsSqlAgent.MfaSecret.v2");
        _legacyProtector = legacyProvider?.CreateProtector(SecretPurpose);
    }

    private string ProtectSecret(string secret) =>
        (_isolated ? IsolatedPrefix : string.Empty) + _protector.Protect(secret);

    public async Task<MfaSetupVM> BeginSetupAsync(int memberId, CancellationToken cancellationToken = default)
    {
        var member = await context.Members.FirstOrDefaultAsync(x => x.Id == memberId, cancellationToken)
            ?? throw new InvalidOperationException("Member not found.");
        if (member.MfaEnabled) throw new InvalidOperationException("MFA is already enabled.");
        var secret = RandomNumberGenerator.GetBytes(20);
        var encoded = Base32Encode(secret);
        member.MfaSecretProtected = ProtectSecret(encoded);
        await context.SaveChangesAsync(cancellationToken);
        var issuer = settings.Value.TotpIssuer;
        return new MfaSetupVM
        {
            Secret = encoded,
            OtpAuthUri = $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(member.Mail)}?secret={encoded}&issuer={Uri.EscapeDataString(issuer)}&digits=6&period=30"
        };
    }

    public async Task<IReadOnlyCollection<string>> ConfirmSetupAsync(int memberId, string code, CancellationToken cancellationToken = default)
    {
        var member = await context.Members.FirstOrDefaultAsync(x => x.Id == memberId, cancellationToken)
            ?? throw new InvalidOperationException("Member not found.");
        if (string.IsNullOrWhiteSpace(member.MfaSecretProtected) || !VerifyTotp(member.MfaSecretProtected, code, out var replacement))
            throw new ArgumentException("Invalid authenticator code.");
        if (replacement is not null) member.MfaSecretProtected = replacement;

        var existing = await context.MfaRecoveryCodes.Where(x => x.MemberId == memberId).ToListAsync(cancellationToken);
        context.MfaRecoveryCodes.RemoveRange(existing);
        var rawCodes = Enumerable.Range(0, 10).Select(_ => CreateRecoveryCode()).ToArray();
        foreach (var raw in rawCodes)
            context.MfaRecoveryCodes.Add(new MfaRecoveryCode { MemberId = memberId, CodeHash = HashRecoveryCode(raw) });
        member.MfaEnabled = true;
        member.SecurityVersion++;
        await RunSecurityMutationAsync(
            memberId,
            "MFA enabled.",
            ct => context.SaveChangesAsync(ct),
            cancellationToken);
        return rawCodes;
    }

    public async Task<bool> VerifyAsync(int memberId, string code, CancellationToken cancellationToken = default)
    {
        var member = await context.Members.FirstOrDefaultAsync(x => x.Id == memberId, cancellationToken);
        if (member is null || !member.MfaEnabled || string.IsNullOrWhiteSpace(member.MfaSecretProtected)) return false;
        if (VerifyTotp(member.MfaSecretProtected, code, out var replacement))
        {
            if (replacement is null) return true;
            // Migrate only after valid TOTP, and never overwrite concurrent disable/re-enrollment.
            var original = member.MfaSecretProtected;
            return await context.Members.Where(x => x.Id == memberId && x.MfaEnabled &&
                    x.MfaSecretProtected == original)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.MfaSecretProtected, replacement),
                    cancellationToken) == 1;
        }

        var hash = HashRecoveryCode(code);
        var recovery = await context.MfaRecoveryCodes
            .FirstOrDefaultAsync(x => x.MemberId == memberId && x.CodeHash == hash && x.UsedAt == null, cancellationToken);
        if (recovery is null) return false;
        recovery.UsedAt = DateTime.UtcNow;
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return false; }
        return true;
    }

    public async Task DisableAsync(int memberId, string code, CancellationToken cancellationToken = default)
    {
        if (!await VerifyAsync(memberId, code, cancellationToken)) throw new ArgumentException("Invalid authenticator or recovery code.");
        var member = await context.Members.FirstAsync(x => x.Id == memberId, cancellationToken);
        member.MfaEnabled = false;
        member.MfaSecretProtected = null;
        member.SecurityVersion++;
        var recovery = await context.MfaRecoveryCodes.Where(x => x.MemberId == memberId).ToListAsync(cancellationToken);
        context.MfaRecoveryCodes.RemoveRange(recovery);
        await RunSecurityMutationAsync(
            memberId,
            "MFA disabled.",
            ct => context.SaveChangesAsync(ct),
            cancellationToken);
    }

    public async Task<MfaStatusVM> GetStatusAsync(int memberId, CancellationToken cancellationToken = default)
        => new()
        {
            Enabled = await context.Members.AsNoTracking().Where(x => x.Id == memberId).Select(x => x.MfaEnabled).FirstAsync(cancellationToken),
            RecoveryCodesRemaining = await context.MfaRecoveryCodes.CountAsync(x => x.MemberId == memberId && x.UsedAt == null, cancellationToken)
        };

    private Task RunSecurityMutationAsync(
        int memberId,
        string reason,
        Func<CancellationToken, Task> mutation,
        CancellationToken cancellationToken) =>
        _authRuntimeStateCache is null
            ? mutation(cancellationToken)
            : _authRuntimeStateCache.RunWithBarrierAsync(
                memberId,
                reason,
                mutation,
                cancellationToken);

    private bool VerifyTotp(string protectedSecret, string code, out string? replacement)
    {
        replacement = null;
        var normalizedCode = code.Replace(" ", "");
        if (normalizedCode.Length != 6 || !normalizedCode.All(char.IsDigit) || !int.TryParse(normalizedCode, out var supplied)) return false;
        var isolatedPayload = protectedSecret.StartsWith(IsolatedPrefix, StringComparison.Ordinal);
        // A versioned ciphertext must never be retried against the legacy host ring.
        var protector = isolatedPayload ? (_isolated ? _protector : null)
            : (_isolated ? _legacyProtector : _protector);
        if (protector is null) return false;
        string encoded;
        try { encoded = protector.Unprotect(isolatedPayload ? protectedSecret[IsolatedPrefix.Length..] : protectedSecret); }
        catch (CryptographicException) { return false; }
        var secret = Base32Decode(encoded);
        var counter = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        if (!Enumerable.Range(-1, 3).Any(offset => ComputeTotp(secret, counter + offset) == supplied)) return false;
        if (_isolated && !isolatedPayload) replacement = ProtectSecret(encoded);
        return true;
    }

    private static int ComputeTotp(byte[] secret, long counter)
    {
        Span<byte> counterBytes = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counterBytes, counter);
        var hash = HMACSHA1.HashData(secret, counterBytes);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return binary % 1_000_000;
    }

    private static string CreateRecoveryCode() => $"{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}";
    private static string HashRecoveryCode(string code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code.Replace("-", "").Trim().ToUpperInvariant())));

    private static string Base32Encode(byte[] data)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var output = new StringBuilder(); var buffer = 0; var bits = 0;
        foreach (var value in data) { buffer = (buffer << 8) | value; bits += 8; while (bits >= 5) { output.Append(alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; } }
        if (bits > 0) output.Append(alphabet[(buffer << (5 - bits)) & 31]);
        return output.ToString();
    }

    private static byte[] Base32Decode(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>(); var buffer = 0; var bits = 0;
        foreach (var character in value.TrimEnd('=').ToUpperInvariant()) { var index = alphabet.IndexOf(character); if (index < 0) throw new FormatException("Invalid base32 secret."); buffer = (buffer << 5) | index; bits += 5; if (bits >= 8) { bytes.Add((byte)((buffer >> (bits - 8)) & 255)); bits -= 8; } }
        return [.. bytes];
    }
}
