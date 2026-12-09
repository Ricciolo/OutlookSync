using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using OutlookSync.Domain.Aggregates;
using OutlookSync.Domain.ValueObjects;

namespace OutlookSync.Infrastructure.Persistence;

/// <summary>
/// Restores credential token changes in the change tracker when a credential save does not succeed.
/// </summary>
public sealed class CredentialSaveGuard : IDisposable
{
    private readonly OutlookSyncDbContext _context;
    private readonly EntityEntry<Credential>? _existingEntry;
    private readonly byte[]? _statusData;
    private readonly TokenStatus _tokenStatus;
    private readonly DateTime? _updatedAt;
    private readonly byte[]? _originalStatusData;
    private readonly TokenStatus _originalTokenStatus;
    private readonly DateTime? _originalUpdatedAt;
    private readonly bool _statusDataModified;
    private readonly bool _tokenStatusModified;
    private readonly bool _updatedAtModified;
    private Credential? _newCredential;
    private bool _committed;
    private bool _disposed;

    /// <summary>Captures the current tracked token state before authentication changes it.</summary>
    /// <param name="context">The context that will save the credential.</param>
    /// <param name="existingCredential">The tracked credential being renewed, or null for a new credential.</param>
    public CredentialSaveGuard(OutlookSyncDbContext context, Credential? existingCredential)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        if (existingCredential is null)
        {
            return;
        }

        context.ChangeTracker.DetectChanges();
        _existingEntry = context.Entry(existingCredential);
        if (_existingEntry.State is EntityState.Detached or EntityState.Added or EntityState.Deleted)
        {
            throw new InvalidOperationException("The existing credential must be tracked and not deleted.");
        }

        var data = _existingEntry.Property(credential => credential.StatusData);
        var status = _existingEntry.Property(credential => credential.TokenStatus);
        var updated = _existingEntry.Property(credential => credential.UpdatedAt);
        _statusData = data.CurrentValue?.ToArray();
        _tokenStatus = status.CurrentValue;
        _updatedAt = updated.CurrentValue;
        _originalStatusData = data.OriginalValue?.ToArray();
        _originalTokenStatus = status.OriginalValue;
        _originalUpdatedAt = updated.OriginalValue;
        _statusDataModified = data.IsModified;
        _tokenStatusModified = status.IsModified;
        _updatedAtModified = updated.IsModified;
    }

    /// <summary>Copies a credential for authentication without changing the tracked entity.</summary>
    /// <param name="credential">The tracked credential.</param>
    /// <param name="originalCache">The cache to compare before applying the result.</param>
    /// <returns>A separate credential for authentication.</returns>
    public static Credential CreateWorkingCopy(Credential credential, out byte[]? originalCache)
    {
        ArgumentNullException.ThrowIfNull(credential);
        lock (credential)
        {
            originalCache = credential.StatusData?.ToArray();
            var copy = new Credential { FriendlyName = credential.FriendlyName };
            if (originalCache is not null)
            {
                copy.UpdateStatusData(originalCache.ToArray());
            }

            return copy;
        }
    }

    /// <summary>Applies an authenticated cache only if the tracked cache has not changed.</summary>
    /// <param name="context">The context that will save the credential.</param>
    /// <param name="credential">The tracked credential to update.</param>
    /// <param name="originalCache">The cache captured before authentication.</param>
    /// <param name="updatedCache">The authenticated cache.</param>
    /// <returns>A guard that must be committed after the save succeeds.</returns>
    public static CredentialSaveGuard ApplyUpdate(
        OutlookSyncDbContext context, Credential credential, byte[]? originalCache, byte[] updatedCache)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(updatedCache);
        lock (credential)
        {
            if (!Equal(credential.StatusData, originalCache))
            {
                throw new InvalidOperationException("The credential changed during authentication.");
            }

            var guard = new CredentialSaveGuard(context, credential);
            try
            {
                credential.UpdateStatusData(updatedCache);
                return guard;
            }
            catch
            {
                guard.Dispose();
                throw;
            }
        }
    }

    /// <summary>Registers a new credential before adding it to the context.</summary>
    /// <param name="credential">The new credential.</param>
    public void TrackNew(Credential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (_existingEntry is not null || _newCredential is not null || _context.Entry(credential).State != EntityState.Detached)
        {
            throw new InvalidOperationException("The new credential must not already be tracked.");
        }

        _newCredential = credential;
    }

    /// <summary>Marks the save as successful so the token changes are retained.</summary>
    public void Commit() => _committed = true;

    /// <inheritdoc/>
    public void Dispose()
    {
        GC.SuppressFinalize(this);
        if (_disposed || _committed)
        {
            return;
        }

        _disposed = true;
        if (_newCredential is not null && _context.Entry(_newCredential).State == EntityState.Added)
        {
            _context.Entry(_newCredential).State = EntityState.Detached;
        }

        if (_existingEntry is null)
        {
            return;
        }

        var data = _existingEntry.Property(credential => credential.StatusData);
        var status = _existingEntry.Property(credential => credential.TokenStatus);
        var updated = _existingEntry.Property(credential => credential.UpdatedAt);
        var savedElsewhere = !Equal(data.OriginalValue, _originalStatusData) ||
            status.OriginalValue != _originalTokenStatus || updated.OriginalValue != _originalUpdatedAt;
        if (savedElsewhere)
        {
            data.IsModified = false;
            status.IsModified = false;
            updated.IsModified = false;
        }
        else
        {
            data.IsModified = _statusDataModified;
            status.IsModified = _tokenStatusModified;
            updated.IsModified = _updatedAtModified;
            data.CurrentValue = _statusData;
            status.CurrentValue = _tokenStatus;
            updated.CurrentValue = _updatedAt;
        }
    }

    private static bool Equal(byte[]? first, byte[]? second) =>
        first is null ? second is null : second is not null && first.AsSpan().SequenceEqual(second);
}
