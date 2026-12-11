using System.ComponentModel.DataAnnotations;

namespace Auth.Service.Models;

public class ForgotPasswordRequest { [Required, EmailAddress] public required string Email { get; set; } }
public class ResetPasswordRequest
{
    [Required] public required string Token { get; set; }
    [Required, MinLength(8)] public required string NewPassword { get; set; }
}

public class PasswordResetSettings
{
    public bool RequireSecureTransport { get; set; } = true;
    public string BaseUrl { get; set; } = "http://localhost:3000/reset-password";
    public int ExpirationMinutes { get; set; } = 30;
    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; } = 587;
    public bool SmtpEnableSsl { get; set; } = true;
    public string SmtpUsername { get; set; } = string.Empty;
    public string SmtpPassword { get; set; } = string.Empty;
    public string SmtpFrom { get; set; } = string.Empty;

    public void ValidateTransport()
    {
        if (string.IsNullOrWhiteSpace(SmtpHost)) return;
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || string.IsNullOrEmpty(url.Host) ||
            url.UserInfo.Length != 0 || url.Fragment.Length != 0)
            throw new InvalidOperationException("Password reset requires a valid HTTP(S) URL without user information or fragment.");
        if (SmtpPort is < 1 or > 65535)
            throw new InvalidOperationException("Password reset SMTP port must be between 1 and 65535.");
        if (RequireSecureTransport && (!SmtpEnableSsl || url.Scheme != "https" || url.Query.Length != 0))
            throw new InvalidOperationException("Password reset requires SMTP STARTTLS and an HTTPS reset URL without a query.");
    }
}
