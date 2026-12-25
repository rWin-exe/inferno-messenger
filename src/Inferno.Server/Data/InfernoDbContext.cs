using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Inferno.Server.Data;

public sealed class InfernoDbContext(DbContextOptions<InfernoDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<SecurityNotice> SecurityNotices => Set<SecurityNotice>();
    public DbSet<Channel> Channels => Set<Channel>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<DirectConversation> DirectConversations => Set<DirectConversation>();
    public DbSet<DirectMessage> DirectMessages => Set<DirectMessage>();
    public DbSet<TimerChange> TimerChanges => Set<TimerChange>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<ModerationLog> ModerationLogs => Set<ModerationLog>();
    public DbSet<RecoveryCode> RecoveryCodes => Set<RecoveryCode>();
    public DbSet<ChannelMember> ChannelMembers => Set<ChannelMember>();
    public DbSet<ChannelRemoval> ChannelRemovals => Set<ChannelRemoval>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<MessageReaction> MessageReactions => Set<MessageReaction>();
    public DbSet<ReadState> ReadStates => Set<ReadState>();
    public DbSet<DeviceKey> DeviceKeys => Set<DeviceKey>();
    public DbSet<SenderKeyShare> SenderKeyShares => Set<SenderKeyShare>();
    public DbSet<VaultEntry> VaultEntries => Set<VaultEntry>();
    public DbSet<VaultKeyEnvelope> VaultKeyEnvelopes => Set<VaultKeyEnvelope>();
    public DbSet<VaultRecord> VaultRecords => Set<VaultRecord>();
    public DbSet<PasskeyCredential> Passkeys => Set<PasskeyCredential>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder
            .HasDbFunction(typeof(InfernoDbFunctions).GetMethod(nameof(InfernoDbFunctions.UnicodeLower))!)
            .HasName(InfernoDbFunctions.UnicodeLowerName);

        var dateTimeOffsetConverter = new ValueConverter<DateTimeOffset, long>(
            value => value.UtcTicks,
            value => new DateTimeOffset(value, TimeSpan.Zero));
        var nullableDateTimeOffsetConverter = new ValueConverter<DateTimeOffset?, long?>(
            value => value.HasValue ? value.Value.UtcTicks : null,
            value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTimeOffset))
                {
                    property.SetValueConverter(dateTimeOffsetConverter);
                }
                else if (property.ClrType == typeof(DateTimeOffset?))
                {
                    property.SetValueConverter(nullableDateTimeOffsetConverter);
                }
            }
        }

        modelBuilder.Entity<User>(user =>
        {
            user.ToTable("users");
            user.HasKey(x => x.Id);
            user.HasIndex(x => x.Username).IsUnique();
            user.Property(x => x.Username).HasMaxLength(24).IsRequired();
            user.Property(x => x.DisplayName).HasMaxLength(32).IsRequired();
            user.Property(x => x.PasswordHash).HasMaxLength(256).IsRequired();
            user.Property(x => x.Role).HasMaxLength(16).IsRequired();
            user.Property(x => x.Accent).HasMaxLength(16).IsRequired();
            user.Property(x => x.Status).HasMaxLength(64).IsRequired();
            user.Property(x => x.BanReason).HasMaxLength(120);
            user.Property(x => x.RecoveryEnvelope).HasMaxLength(Inferno.Shared.Crypto.AccountVaultCrypto.MaxBundleLength);
            user.Property(x => x.MutedUntil);
            user.Property(x => x.BannedAt);
            user.Property(x => x.TotpSecret).HasMaxLength(512);
            user.Property(x => x.TotpEnabledAt);
            user.Property(x => x.TotpLastUsedStep);
        });

        modelBuilder.Entity<RefreshToken>(token =>
        {
            token.ToTable("refresh_tokens");
            token.HasKey(x => x.Id);
            token.HasIndex(x => x.TokenHash).IsUnique();
            token.HasIndex(x => x.UserId);
            token.HasIndex(x => x.ExpiresAt);
            token.Property(x => x.TokenHash).HasMaxLength(32).IsRequired();
            token.Property(x => x.RevokedReason).HasMaxLength(64);
            token.Property(x => x.RotationAttemptHash).HasMaxLength(32);
            // A refresh token may be consumed exactly once. Concurrent
            // refreshes of the same token must not both issue sessions.
            token.Property(x => x.RevokedAt).IsConcurrencyToken();
            token.HasOne(x => x.User)
                .WithMany(x => x.RefreshTokens)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            // Ending a session revokes its tokens; deleting it (30 days
            // later) takes them along.
            token.HasIndex(x => x.SessionId);
            token.HasOne(x => x.Session)
                .WithMany()
                .HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserSession>(session =>
        {
            session.ToTable("user_sessions");
            session.HasKey(x => x.Id);
            // The device list and ending all of an account's sessions.
            session.HasIndex(x => new { x.UserId, x.RevokedAt });
            // Removing a device ends the sessions on it.
            session.HasIndex(x => x.DeviceId).HasFilter("\"DeviceId\" IS NOT NULL");
            // The cleanup drops ended sessions after 30 days.
            session.HasIndex(x => x.RevokedAt).HasFilter("\"RevokedAt\" IS NOT NULL");
            session.Property(x => x.ClientName).HasMaxLength(Inferno.Server.Auth.ClientNames.MaxLength).IsRequired();
            session.Property(x => x.RevokedReason).HasMaxLength(32);
            session.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SecurityNotice>(notice =>
        {
            notice.ToTable("security_notices");
            notice.HasKey(x => x.Id);
            // The account's notices, newest first, and the cap per account.
            notice.HasIndex(x => new { x.UserId, x.Id });
            // The cleanup drops notices after 30 days.
            notice.HasIndex(x => x.CreatedAt);
            notice.Property(x => x.Kind).HasMaxLength(48).IsRequired();
            notice.Property(x => x.Detail).HasMaxLength(Inferno.Server.Services.SecurityNotifier.MaxDetailLength);
            notice.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Channel>(channel =>
        {
            channel.ToTable("channels");
            channel.HasKey(x => x.Id);
            channel.HasIndex(x => x.Position);
            // Public room names are unique on the server; a private room's
            // name only among its owner's private rooms, so creating a room
            // never reveals the name of someone else's private room.
            channel.HasIndex(x => x.Name).IsUnique().HasFilter("\"IsPrivate\" = 0");
            channel.HasIndex(x => new { x.OwnerId, x.Name }).IsUnique().HasFilter("\"IsPrivate\" = 1");
            // The filtered index above cannot serve foreign-key lookups.
            channel.HasIndex(x => x.OwnerId);
            channel.Property(x => x.Name).HasMaxLength(32).UseCollation("NOCASE").IsRequired();
            channel.Property(x => x.Topic).HasMaxLength(120).IsRequired();
            channel.Property(x => x.JoinCodeHash).HasMaxLength(32);
            // Joining finds the room by it, and one code opens one room: an
            // owner who knows another room's code must not be able to put
            // a second room under it and take its joiners.
            channel.HasIndex(x => x.JoinCodeHash).IsUnique();
            channel.Property(x => x.TimerSignature).HasMaxLength(Inferno.Shared.Crypto.AccountIdentityCrypto.SignatureLength);
            channel.HasOne(x => x.Owner)
                .WithMany()
                .HasForeignKey(x => x.OwnerId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ChannelMember>(member =>
        {
            member.ToTable("channel_members");
            member.HasKey(x => new { x.ChannelId, x.UserId });
            member.HasIndex(x => x.UserId);
            // Base64 of an Ed25519 public key and of a signature.
            member.Property(x => x.JoinTicket).HasMaxLength((Inferno.Shared.Crypto.RoomInviteCrypto.KeyBytes + 2) / 3 * 4);
            member.Property(x => x.JoinProof).HasMaxLength((Inferno.Shared.Crypto.RoomInviteCrypto.ProofBytes + 2) / 3 * 4);
            member.HasOne(x => x.Channel)
                .WithMany(x => x.Members)
                .HasForeignKey(x => x.ChannelId)
                .OnDelete(DeleteBehavior.Cascade);
            member.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChannelRemoval>(removal =>
        {
            removal.ToTable("channel_removals");
            removal.HasKey(x => new { x.ChannelId, x.UserId });
            removal.HasOne(x => x.Channel)
                .WithMany()
                .HasForeignKey(x => x.ChannelId)
                .OnDelete(DeleteBehavior.Cascade);
            removal.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Message>(message =>
        {
            message.ToTable("messages");
            message.HasKey(x => x.Id);
            message.HasIndex(x => new { x.ChannelId, x.SentAt });
            // For retention: "everything older than" across all rooms. Without
            // it every batch scanned the whole table under the write lock.
            message.HasIndex(x => x.SentAt);
            // Disappearing messages (the sweep looks for those whose time is
            // up) and the sender keys they still need. Most messages have
            // neither, so only the ones that do are in the index.
            message.HasIndex(x => x.ExpiresAt).HasFilter("\"ExpiresAt\" IS NOT NULL");
            message.HasIndex(x => x.SenderKeyId).HasFilter("\"SenderKeyId\" IS NOT NULL");
            message.Property(x => x.Content).HasMaxLength(2000).IsRequired();
            message.Property(x => x.EncryptedContent).HasMaxLength(16384);
            message.Property(x => x.ClientNonce).HasMaxLength(64);
            message.HasIndex(x => new { x.AuthorId, x.ClientNonce }).IsUnique();
            message.HasOne(x => x.Channel)
                .WithMany(x => x.Messages)
                .HasForeignKey(x => x.ChannelId)
                .OnDelete(DeleteBehavior.Cascade);
            message.HasOne(x => x.Author)
                .WithMany(x => x.Messages)
                .HasForeignKey(x => x.AuthorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Attachment>(attachment =>
        {
            attachment.ToTable("attachments");
            attachment.HasKey(x => x.Id);
            attachment.HasIndex(x => x.UploaderId);
            attachment.HasIndex(x => x.MessageId);
            attachment.HasIndex(x => x.DirectMessageId);
            attachment.HasIndex(x => x.StorageName).IsUnique();
            attachment.Property(x => x.FileName).HasMaxLength(180).IsRequired();
            attachment.Property(x => x.ContentType).HasMaxLength(120).IsRequired();
            attachment.Property(x => x.StorageName).HasMaxLength(64).IsRequired();
            attachment.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            // A pending upload may be claimed by exactly one message. The
            // nullable claim columns are optimistic concurrency guards.
            attachment.Property(x => x.MessageId).IsConcurrencyToken();
            attachment.Property(x => x.DirectMessageId).IsConcurrencyToken();
            attachment.HasOne(x => x.Uploader)
                .WithMany()
                .HasForeignKey(x => x.UploaderId)
                .OnDelete(DeleteBehavior.Cascade);
            attachment.HasOne(x => x.Message)
                .WithMany(x => x.Attachments)
                .HasForeignKey(x => x.MessageId)
                .OnDelete(DeleteBehavior.Cascade);
            attachment.HasOne(x => x.DirectMessage)
                .WithMany(x => x.Attachments)
                .HasForeignKey(x => x.DirectMessageId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DirectConversation>(conversation =>
        {
            conversation.ToTable("direct_conversations");
            conversation.HasKey(x => x.Id);
            conversation.HasIndex(x => new { x.UserLowId, x.UserHighId }).IsUnique();
            conversation.HasIndex(x => x.UserHighId);
            conversation.Property(x => x.TimerSignature).HasMaxLength(Inferno.Shared.Crypto.AccountIdentityCrypto.SignatureLength);
            conversation.HasOne(x => x.UserLow)
                .WithMany()
                .HasForeignKey(x => x.UserLowId)
                .OnDelete(DeleteBehavior.Cascade);
            conversation.HasOne(x => x.UserHigh)
                .WithMany()
                .HasForeignKey(x => x.UserHighId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TimerChange>(change =>
        {
            change.ToTable("disappearing_timer_changes", table => table.HasCheckConstraint(
                "CK_disappearing_timer_changes_conversation",
                "(\"DirectConversationId\" IS NULL) <> (\"ChannelId\" IS NULL)"));
            change.HasKey(x => x.Id);
            // A conversation's changes, newest first; one per moment, as the
            // stored timer only gives way to a later one.
            change.HasIndex(x => new { x.DirectConversationId, x.SetAt }).IsUnique();
            change.HasIndex(x => new { x.ChannelId, x.SetAt }).IsUnique();
            // For retention: "everything older than".
            change.HasIndex(x => x.SetAt);
            change.Property(x => x.Signature).HasMaxLength(Inferno.Shared.Crypto.AccountIdentityCrypto.SignatureLength).IsRequired();
            change.HasOne<DirectConversation>()
                .WithMany()
                .HasForeignKey(x => x.DirectConversationId)
                .OnDelete(DeleteBehavior.Cascade);
            change.HasOne<Channel>()
                .WithMany()
                .HasForeignKey(x => x.ChannelId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DirectMessage>(message =>
        {
            message.ToTable("direct_messages");
            message.HasKey(x => x.Id);
            message.HasIndex(x => new { x.ConversationId, x.SentAt });
            message.HasIndex(x => x.SentAt);
            message.HasIndex(x => x.ExpiresAt).HasFilter("\"ExpiresAt\" IS NOT NULL");
            message.HasIndex(x => x.SenderKeyId).HasFilter("\"SenderKeyId\" IS NOT NULL");
            message.Property(x => x.EncryptedContent).HasMaxLength(16384).IsRequired();
            message.Property(x => x.ClientNonce).HasMaxLength(64);
            message.HasIndex(x => new { x.AuthorId, x.ClientNonce }).IsUnique();
            message.HasOne(x => x.Conversation)
                .WithMany(x => x.Messages)
                .HasForeignKey(x => x.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);
            message.HasOne(x => x.Author)
                .WithMany()
                .HasForeignKey(x => x.AuthorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PasskeyCredential>(passkey =>
        {
            passkey.ToTable("passkeys");
            passkey.HasKey(x => x.Id);
            passkey.HasIndex(x => x.CredentialId).IsUnique();
            passkey.HasIndex(x => x.UserId);
            passkey.Property(x => x.Nickname).HasMaxLength(48).IsRequired();
            passkey.Property(x => x.Transports).HasMaxLength(128);
            passkey.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReadState>(state =>
        {
            state.ToTable("read_states");
            state.HasKey(x => new { x.UserId, x.IsWhisper, x.TargetId });
            state.HasIndex(x => new { x.UserId, x.IsWhisper });
            state.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MessageReaction>(reaction =>
        {
            reaction.ToTable("message_reactions");
            reaction.HasKey(x => new { x.MessageId, x.IsWhisper, x.UserId });
            reaction.HasIndex(x => new { x.IsWhisper, x.MessageId });
            reaction.HasIndex(x => x.SenderKeyId).HasFilter("\"SenderKeyId\" IS NOT NULL");
            reaction.Property(x => x.Emoji).HasMaxLength(16);
            reaction.Property(x => x.EncryptedContent).HasMaxLength(Inferno.Shared.Crypto.E2eeReactionPayload.MaxEnvelopeLength);
            reaction.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<VaultEntry>(entry =>
        {
            entry.ToTable("vault_entries");
            entry.HasKey(x => x.Id);
            entry.HasIndex(x => new { x.UserId, x.ConversationId, x.SenderDeviceId, x.KeyId }).IsUnique();
            entry.HasIndex(x => x.ConversationId);
            // The cleanup walks the entries key by key.
            entry.HasIndex(x => x.KeyId);
            entry.Property(x => x.Box).HasMaxLength(Inferno.Shared.Crypto.AccountVaultCrypto.EntryLength).IsRequired();
            entry.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<VaultKeyEnvelope>(envelope =>
        {
            envelope.ToTable("vault_key_envelopes");
            envelope.HasKey(x => x.Id);
            envelope.HasIndex(x => new { x.UserId, x.Version, x.DeviceId }).IsUnique();
            envelope.Property(x => x.Box).HasMaxLength(4096).IsRequired();
            envelope.Property(x => x.Signature).HasMaxLength(Inferno.Shared.Crypto.AccountIdentityCrypto.SignatureLength).IsRequired();
            envelope.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<VaultRecord>(record =>
        {
            record.ToTable("vault_records");
            record.HasKey(x => x.Id);
            // One record per kind and account; a write replaces it.
            record.HasIndex(x => new { x.UserId, x.Kind }).IsUnique();
            record.Property(x => x.Kind).HasMaxLength(Inferno.Shared.Crypto.AccountVaultCrypto.MaxRecordKindLength).IsRequired();
            record.Property(x => x.Box).HasMaxLength(Inferno.Shared.Crypto.AccountVaultCrypto.MaxRecordLength).IsRequired();
            record.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeviceKey>(key =>
        {
            key.ToTable("device_keys");
            key.HasKey(x => x.Id);
            key.HasIndex(x => x.UserId);
            key.HasIndex(x => new { x.UserId, x.RevokedAt });
            key.Property(x => x.Name).HasMaxLength(48).IsRequired();
            key.Property(x => x.PublicKey).HasMaxLength(512).IsRequired();
            key.Property(x => x.SigningPublicKey).HasMaxLength(512).IsRequired();
            key.Property(x => x.KemPublicKey).HasMaxLength(2048).IsRequired();
            key.Property(x => x.IdentitySignature).HasMaxLength(Inferno.Shared.Crypto.AccountIdentityCrypto.SignatureLength);
            key.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SenderKeyShare>(share =>
        {
            share.ToTable("sender_key_shares");
            share.HasKey(x => x.Id);
            share.HasIndex(x => new { x.KeyId, x.RecipientDeviceId }).IsUnique();
            share.HasIndex(x => new { x.ConversationId, x.SenderUserId, x.CreatedAt });
            // The cleanup asks once per recipient account whether it still
            // exists; without it that took a pass over every share.
            share.HasIndex(x => x.RecipientUserId);
            share.HasIndex(x => new { x.RecipientDeviceId, x.Id });
            share.Property(x => x.Share).HasMaxLength(Inferno.Shared.Crypto.E2eeV2Crypto.ShareLength).IsRequired();
        });

        modelBuilder.Entity<Contact>(contact =>
        {
            contact.ToTable("contacts");
            contact.HasKey(x => new { x.OwnerId, x.ContactId });
            contact.HasIndex(x => x.ContactId);
            contact.HasOne(x => x.Owner)
                .WithMany()
                .HasForeignKey(x => x.OwnerId)
                .OnDelete(DeleteBehavior.Cascade);
            contact.HasOne(x => x.ContactUser)
                .WithMany()
                .HasForeignKey(x => x.ContactId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RecoveryCode>(code =>
        {
            code.ToTable("recovery_codes");
            code.HasKey(x => x.Id);
            code.HasIndex(x => x.UserId);
            code.HasIndex(x => x.CodeHash).IsUnique();
            code.Property(x => x.CodeHash).HasMaxLength(32).IsRequired();
            code.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ModerationLog>(log =>
        {
            log.ToTable("moderation_logs");
            log.HasKey(x => x.Id);
            log.HasIndex(x => x.CreatedAt);
            log.Property(x => x.Action).HasMaxLength(32).IsRequired();
            log.Property(x => x.Reason).HasMaxLength(120);
            log.Property(x => x.Role).HasMaxLength(16);
            log.HasOne(x => x.Actor)
                .WithMany()
                .HasForeignKey(x => x.ActorId)
                .OnDelete(DeleteBehavior.Restrict);
            log.HasOne(x => x.Target)
                .WithMany()
                .HasForeignKey(x => x.TargetId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Invite>(invite =>
        {
            invite.ToTable("invites");
            invite.HasKey(x => x.Id);
            invite.HasIndex(x => x.CodeHash).IsUnique();
            invite.HasIndex(x => x.ExpiresAt);
            invite.Property(x => x.CodeHash).HasMaxLength(32).IsRequired();
            invite.Property(x => x.CodeHint).HasMaxLength(8).IsRequired();
            invite.HasOne(x => x.CreatedBy)
                .WithMany()
                .HasForeignKey(x => x.CreatedById)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
