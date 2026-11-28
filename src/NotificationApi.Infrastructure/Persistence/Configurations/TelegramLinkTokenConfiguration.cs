using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Infrastructure.Persistence.Configurations;

internal sealed class TelegramLinkTokenConfiguration : IEntityTypeConfiguration<TelegramLinkToken>
{
    public void Configure(EntityTypeBuilder<TelegramLinkToken> builder)
    {
        builder.ToTable("TelegramLinkTokens");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Id).HasConversion(id => id.Value, value => new TelegramLinkId(value)).ValueGeneratedNever();

        // Only the SHA-256 hash of the token is stored (spec §7).
        builder.Property(l => l.TokenHash).HasMaxLength(TelegramLinkToken.HashSizeInBytes).IsRequired();
        builder.HasIndex(l => l.TokenHash).IsUnique();

        // Deleted with the contact.
        builder.HasOne<Contact>().WithMany().HasForeignKey(l => l.ContactId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(l => l.ContactId);

        builder.Property(l => l.CreatedAt).HasConversion<UnixMillisecondsConverter>().IsRequired();
        builder.Property(l => l.ExpiresAt).HasConversion<UnixMillisecondsConverter>().IsRequired();
        builder.Property(l => l.UsedAt).HasConversion<UnixMillisecondsConverter>();
        builder.Ignore(l => l.IsUsed);
    }
}
