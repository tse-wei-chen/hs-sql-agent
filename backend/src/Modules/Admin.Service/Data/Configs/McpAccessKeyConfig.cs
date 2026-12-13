using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Admin.Service.Data.Entites;

namespace Admin.Service.Data.Configs;

public class McpAccessKeyConfig : IEntityTypeConfiguration<McpAccessKey>
{
    public void Configure(EntityTypeBuilder<McpAccessKey> builder)
    {
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Name).IsRequired().HasMaxLength(100).IsConcurrencyToken();
        builder.Property(x => x.KeyPrefix).IsRequired().HasMaxLength(16);
        builder.Property(x => x.KeyHash).IsRequired().HasMaxLength(128).IsConcurrencyToken();
        builder.Property(x => x.AllowedTools).HasMaxLength(2048).IsConcurrencyToken();
        builder.Property(x => x.CorsAllowedOrigins).HasMaxLength(4000).IsConcurrencyToken();
        builder.Property(x => x.SqlProvider).HasMaxLength(32).IsConcurrencyToken();
        builder.Property(x => x.DbManagementId).IsConcurrencyToken();
        builder.Property(x => x.TableWhitelist).IsConcurrencyToken();
        builder.Property(x => x.RateLimitMode)
            .HasConversion<string>()
            .HasMaxLength(16)
            .HasDefaultValue(Admin.Service.Models.McpKeyRateLimitMode.Inherit).IsConcurrencyToken();
        builder.Property(x => x.PermitLimitOverride).IsConcurrencyToken();
        builder.Property(x => x.WindowSecondsOverride).IsConcurrencyToken();
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.BootstrapId).HasMaxLength(100).IsConcurrencyToken();
        builder.Property(x => x.RevokedBy).HasMaxLength(64);
        builder.Property(x => x.CreatedAt).IsRequired();
        builder.Property(x => x.RevokedAt).IsConcurrencyToken();

        builder.Property(x => x.IsActive).IsConcurrencyToken();
        builder.Property(x => x.ExpiresAt).IsConcurrencyToken();
        builder.Property(x => x.RotatedAt).IsConcurrencyToken();

        builder.HasIndex(x => x.KeyHash).IsUnique();
        builder.HasIndex(x => x.KeyPrefix);
        builder.HasIndex(x => x.IsActive);
        builder.HasIndex(x => x.BootstrapId).IsUnique();
    }
}
