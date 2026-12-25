using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

public sealed class ContactService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    PresenceService presence,
    TimeProvider timeProvider)
{
    public async Task<IReadOnlyList<ContactDto>> ListAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var contacts = await db.Contacts
            .AsNoTracking()
            .Include(contact => contact.ContactUser)
            .Where(contact => contact.OwnerId == ownerId)
            .OrderBy(contact => contact.ContactUser.DisplayName)
            .ToListAsync(cancellationToken);

        return contacts.Select(contact => new ContactDto(
            DtoMapper.ToUserSummary(contact.ContactUser, presence.IsOnline(contact.ContactId)),
            contact.CreatedAt)).ToArray();
    }

    public async Task<ContactDto> AddAsync(
        Guid ownerId,
        Guid contactId,
        CancellationToken cancellationToken)
    {
        if (ownerId == contactId)
        {
            throw new ChatException("contact_self", "You cannot add yourself.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var target = await db.Users.AsNoTracking().FirstOrDefaultAsync(user => user.Id == contactId, cancellationToken);
        if (target is null || target.BannedAt is not null)
        {
            throw new ChatException("user_not_found", "User not found.");
        }

        var existing = await db.Contacts
            .FirstOrDefaultAsync(contact => contact.OwnerId == ownerId && contact.ContactId == contactId,
                cancellationToken);
        if (existing is not null)
        {
            return new ContactDto(DtoMapper.ToUserSummary(target, presence.IsOnline(target.Id)), existing.CreatedAt);
        }

        var contact = new Contact
        {
            OwnerId = ownerId,
            ContactId = contactId,
            CreatedAt = timeProvider.GetUtcNow()
        };
        db.Contacts.Add(contact);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var winner = await db.Contacts.AsNoTracking().FirstOrDefaultAsync(
                item => item.OwnerId == ownerId && item.ContactId == contactId,
                cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return new ContactDto(
                DtoMapper.ToUserSummary(target, presence.IsOnline(target.Id)),
                winner.CreatedAt);
        }

        return new ContactDto(DtoMapper.ToUserSummary(target, presence.IsOnline(target.Id)), contact.CreatedAt);
    }

    public async Task<bool> RemoveAsync(Guid ownerId, Guid contactId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var contact = await db.Contacts.FirstOrDefaultAsync(
            item => item.OwnerId == ownerId && item.ContactId == contactId,
            cancellationToken);
        if (contact is null)
        {
            return false;
        }

        db.Contacts.Remove(contact);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }
}
