namespace XE_Local_AI_Engine.Client.Persistence.Implementation;

using Microsoft.EntityFrameworkCore;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;

public sealed partial class SwarmStore
{
    public async Task<IReadOnlyList<SwarmTemplateSnapshot>> TemplatesAsync(Guid ownerId, int offset, CancellationToken cancellationToken)
    {
        var page = _db.SwarmTemplates.Where(row => row.OwnerId == ownerId)
                      .OrderByDescending(row => row.UpdatedAtUtc).ThenBy(row => row.Id).Skip(offset).Take(20);
        var rows = await _db.ListSkippingUnreadableAsync(page, cancellationToken);
        return rows.ConvertAll(TemplateSnapshot);
    }

    private static SwarmTemplateSnapshot TemplateSnapshot(SwarmTemplate row) =>
        new()
        {
            Id = row.Id,
            Version = row.Version,
            UpdatedAtUtc = row.UpdatedAtUtc,
            SetupJson = row.SetupJson
        };

    private async Task<SwarmTemplate> CurrentTemplateAsync(Guid ownerId, Guid id, long expected, CancellationToken cancellationToken)
    {
        var row = await _db.SwarmTemplates.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id && item.OwnerId == ownerId, cancellationToken);
        if (row is null || row.Version != expected)
        {
            throw new SwarmConflictException("The selected template has changed or is unavailable. Refresh before continuing.");
        }

        return row;
    }

    public async Task<SwarmTemplateSnapshot?> ChangeTemplateAsync(Guid ownerId, Guid? id, long expected, byte[]? setup,
        IReadOnlyCollection<KeyValuePair<Guid, int>> definitions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        if (ownerId == Guid.Empty || (id.HasValue ? expected < 1 : expected != 0 || setup is null)
                                  || setup is { Length: 0 or > 131072 })
        {
            throw new SwarmConflictException("Choose a supported template and version.");
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        await CheckDefinitionsAsync(definitions, cancellationToken);
        var row = id is { } templateId
            ? await CurrentTemplateAsync(ownerId, templateId, expected, cancellationToken)
            : new SwarmTemplate
            {
                OwnerId = ownerId,
                Id = Guid.NewGuid()
            };
        if (setup is null)
        {
            _db.SwarmTemplates.Remove(row);
        }
        else
        {
            if (id.HasValue)
            {
                _db.SwarmTemplates.Attach(row).Property(item => item.SetupJson).IsModified = true;
            }

            row.Version = checked(expected + 1);
            row.UpdatedAtUtc = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            row.SetupJson = setup;
            if (!id.HasValue)
            {
                _db.SwarmTemplates.Add(row);
            }
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return setup is null ? null : TemplateSnapshot(row);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new SwarmConflictException("Another writer changed this template.", exception);
        }
        finally
        {
            _db.Entry(row).State = EntityState.Detached;
        }
    }
}
