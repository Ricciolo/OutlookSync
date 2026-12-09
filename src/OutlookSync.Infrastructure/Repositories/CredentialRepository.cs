using OutlookSync.Domain.Aggregates;
using OutlookSync.Infrastructure.Persistence;

namespace OutlookSync.Infrastructure.Repositories;

public class CredentialRepository(OutlookSyncDbContext context) : Repository<Credential>(context), ICredentialRepository
{
    /// <inheritdoc />
    public override Task UpdateAsync(Credential entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Context.Update(entity);
        return Task.CompletedTask;
    }
}

