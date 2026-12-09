using Microsoft.EntityFrameworkCore;
using OutlookSync.Domain.Aggregates;
using OutlookSync.Domain.Repositories;
using OutlookSync.Domain.ValueObjects;
using OutlookSync.Infrastructure.Persistence;
using OutlookSync.Infrastructure.Repositories;

namespace OutlookSync.Infrastructure.Tests.Persistence;

/// <summary>
/// Integration tests for the persistence layer including DbContext, Repository, and Unit of Work
/// </summary>
public class PersistenceLayerTests : IDisposable
{
    private readonly OutlookSyncDbContext _context;
    private readonly IRepository<Credential> _credentialRepository;
    private readonly IUnitOfWork _unitOfWork;

    public PersistenceLayerTests()
    {
        var options = new DbContextOptionsBuilder<OutlookSyncDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;

        _context = new OutlookSyncDbContext(options);
        _context.Database.OpenConnection();
        _context.Database.EnsureCreated();

        _credentialRepository = new Repository<Credential>(_context);
        _unitOfWork = new UnitOfWork(_context);
    }

    [Fact]
    public async Task AddCredential_WithStatusData_ShouldPersist()
    {
        // Arrange
        var credential = new Credential { FriendlyName = "Test Account" };
        var statusData = "test_status_data"u8.ToArray();
        credential.UpdateStatusData(statusData);

        // Act
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();

        // Assert
        var savedCredential = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.NotNull(savedCredential);
        Assert.Equal(TokenStatus.Valid, savedCredential.TokenStatus);
        Assert.NotNull(savedCredential.StatusData);
        Assert.Equal(statusData, savedCredential.StatusData);
    }

    [Fact]
    public async Task UpdateCredentialStatus_ShouldPersist()
    {
        // Arrange
        var credential = new Credential { FriendlyName = "Test Account" };
        credential.UpdateStatusData("test_data"u8.ToArray());
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();

        // Act
        credential.MarkTokenAsExpired();
        await _credentialRepository.UpdateAsync(credential);
        await _unitOfWork.SaveChangesAsync();

        // Clear context to force reload from DB
        _context.ChangeTracker.Clear();

        // Assert
        var updatedCredential = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.NotNull(updatedCredential);
        Assert.Equal(TokenStatus.Expired, updatedCredential.TokenStatus);
        Assert.NotNull(updatedCredential.UpdatedAt);
    }

    [Fact]
    public async Task UpdatingTwoCredentials_PersistsBothTokenCaches()
    {
        var repository = new CredentialRepository(_context);
        var first = new Credential { FriendlyName = "First" };
        var second = new Credential { FriendlyName = "Second" };
        first.UpdateStatusData("old-first"u8.ToArray());
        second.UpdateStatusData("old-second"u8.ToArray());
        await repository.AddAsync(first);
        await repository.AddAsync(second);
        await _unitOfWork.SaveChangesAsync();

        first.UpdateStatusData("new-first"u8.ToArray());
        second.UpdateStatusData("new-second"u8.ToArray());
        await repository.UpdateAsync(first);
        await repository.UpdateAsync(second);
        await _unitOfWork.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var savedFirst = await repository.GetByIdAsync(first.Id);
        var savedSecond = await repository.GetByIdAsync(second.Id);
        Assert.Equal("new-first"u8.ToArray(), savedFirst!.StatusData);
        Assert.Equal("new-second"u8.ToArray(), savedSecond!.StatusData);
    }

    [Fact]
    public async Task CredentialSaveGuard_FailedUpdateRestoresTokenWithoutDiscardingOtherChanges()
    {
        var credential = new Credential { FriendlyName = "Original" };
        credential.UpdateStatusData("old-cache"u8.ToArray());
        credential.MarkTokenAsExpired();
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();
        credential.UpdateFriendlyName("Renamed");
        var oldUpdatedAt = credential.UpdatedAt;
        await _context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_credential_update BEFORE UPDATE ON Credentials BEGIN SELECT RAISE(ABORT, 'save failed'); END;");

        var workingCopy = CredentialSaveGuard.CreateWorkingCopy(credential, out var originalCache);
        workingCopy.UpdateStatusData("new-cache"u8.ToArray());
        using (var guard = CredentialSaveGuard.ApplyUpdate(_context, credential, originalCache, workingCopy.StatusData!))
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => _unitOfWork.SaveChangesAsync());
        }

        Assert.Equal("old-cache"u8.ToArray(), credential.StatusData);
        Assert.Equal(TokenStatus.Expired, credential.TokenStatus);
        Assert.Equal(oldUpdatedAt, credential.UpdatedAt);
        Assert.Equal("Renamed", credential.FriendlyName);
        await _context.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_credential_update;");
        await _unitOfWork.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var stored = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.Equal("old-cache"u8.ToArray(), stored!.StatusData);
        Assert.Equal(TokenStatus.Expired, stored.TokenStatus);
        Assert.Equal("Renamed", stored.FriendlyName);
    }

    [Fact]
    public async Task CredentialSaveGuard_FailedInsertDoesNotRemainTracked()
    {
        var credential = new Credential { FriendlyName = "Failed" };
        credential.UpdateStatusData("new-cache"u8.ToArray());
        await _context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_credential_insert BEFORE INSERT ON Credentials BEGIN SELECT RAISE(ABORT, 'save failed'); END;");

        using (var guard = new CredentialSaveGuard(_context, null))
        {
            guard.TrackNew(credential);
            await _credentialRepository.AddAsync(credential);
            await Assert.ThrowsAsync<DbUpdateException>(() => _unitOfWork.SaveChangesAsync());
        }

        Assert.Equal(EntityState.Detached, _context.Entry(credential).State);
        await _context.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_credential_insert;");
        await _credentialRepository.AddAsync(new Credential { FriendlyName = "Another" });
        await _unitOfWork.SaveChangesAsync();
        Assert.Equal(1, await _context.Credentials.CountAsync());
    }

    [Fact]
    public async Task CredentialSaveGuard_PreservesChangesAlreadyPendingBeforeOperation()
    {
        var credential = new Credential { FriendlyName = "Existing" };
        credential.UpdateStatusData("stored"u8.ToArray());
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();
        credential.UpdateStatusData("pending"u8.ToArray());

        using (var guard = new CredentialSaveGuard(_context, credential))
        {
            credential.UpdateStatusData("failed"u8.ToArray());
        }

        await _unitOfWork.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var stored = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.Equal("pending"u8.ToArray(), stored!.StatusData);
    }

    [Fact]
    public async Task CredentialSaveGuard_DoesNotRevertAnAlreadySuccessfulSave()
    {
        var credential = new Credential { FriendlyName = "Existing" };
        credential.UpdateStatusData("stored"u8.ToArray());
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();

        using (var guard = new CredentialSaveGuard(_context, credential))
        {
            credential.UpdateStatusData("saved"u8.ToArray());
            await _unitOfWork.SaveChangesAsync();
        }

        Assert.Equal("saved"u8.ToArray(), credential.StatusData);
        await _unitOfWork.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var stored = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.Equal("saved"u8.ToArray(), stored!.StatusData);
    }

    [Fact]
    public async Task CredentialSaveGuard_CancelledSaveDoesNotPersistTokenLater()
    {
        var credential = new Credential { FriendlyName = "Existing" };
        credential.UpdateStatusData("stored"u8.ToArray());
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        using (var guard = new CredentialSaveGuard(_context, credential))
        {
            credential.UpdateStatusData("cancelled"u8.ToArray());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _unitOfWork.SaveChangesAsync(cancellation.Token));
        }

        await _unitOfWork.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var stored = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.Equal("stored"u8.ToArray(), stored!.StatusData);
    }

    [Fact]
    public async Task CredentialSaveGuard_CommittedChangesAreRetained()
    {
        var credential = new Credential { FriendlyName = "Existing" };
        credential.UpdateStatusData("stored"u8.ToArray());
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();

        var workingCopy = CredentialSaveGuard.CreateWorkingCopy(credential, out var originalCache);
        workingCopy.UpdateStatusData("renewed"u8.ToArray());
        using (var guard = CredentialSaveGuard.ApplyUpdate(_context, credential, originalCache, workingCopy.StatusData!))
        {
            await _unitOfWork.SaveChangesAsync();
            guard.Commit();
        }

        Assert.Equal("renewed"u8.ToArray(), credential.StatusData);
        _context.ChangeTracker.Clear();
        var stored = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.Equal("renewed"u8.ToArray(), stored!.StatusData);
    }

    [Fact]
    public async Task CredentialSaveGuard_WorkingCopyDoesNotChangeTrackedCredential()
    {
        var credential = new Credential { FriendlyName = "Existing" };
        credential.UpdateStatusData("stored"u8.ToArray());
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();

        var workingCopy = CredentialSaveGuard.CreateWorkingCopy(credential, out var originalCache);
        workingCopy.UpdateStatusData("renewed"u8.ToArray());
        await _unitOfWork.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var stored = await _credentialRepository.GetByIdAsync(credential.Id);

        Assert.Equal("stored"u8.ToArray(), originalCache);
        Assert.Equal("stored"u8.ToArray(), stored!.StatusData);
    }

    [Fact]
    public async Task CredentialSaveGuard_RejectsStaleAuthenticationResult()
    {
        var credential = new Credential { FriendlyName = "Existing" };
        credential.UpdateStatusData("stored"u8.ToArray());
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();
        var workingCopy = CredentialSaveGuard.CreateWorkingCopy(credential, out var originalCache);
        workingCopy.UpdateStatusData("outdated-result"u8.ToArray());
        credential.UpdateStatusData("newer-result"u8.ToArray());
        await _unitOfWork.SaveChangesAsync();

        Assert.Throws<InvalidOperationException>(() =>
            CredentialSaveGuard.ApplyUpdate(_context, credential, originalCache, workingCopy.StatusData!));
        Assert.Equal("newer-result"u8.ToArray(), credential.StatusData);
        _context.ChangeTracker.Clear();
        var stored = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.Equal("newer-result"u8.ToArray(), stored!.StatusData);
    }

    [Fact]
    public async Task UnitOfWork_Transaction_ShouldCommit()
    {
        // Arrange
        var credential = new Credential { FriendlyName = "Test Account" };
        credential.UpdateStatusData("test_data"u8.ToArray());

        // Act
        await _unitOfWork.BeginTransactionAsync();
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();
        await _unitOfWork.CommitTransactionAsync();

        // Clear context
        _context.ChangeTracker.Clear();

        // Assert
        var savedCredential = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.NotNull(savedCredential);
    }

    [Fact]
    public async Task UnitOfWork_Transaction_ShouldRollback()
    {
        // Arrange
        var credential = new Credential { FriendlyName = "Test Account" };
        credential.UpdateStatusData("test_data"u8.ToArray());

        // Act
        await _unitOfWork.BeginTransactionAsync();
        await _credentialRepository.AddAsync(credential);
        await _unitOfWork.SaveChangesAsync();
        await _unitOfWork.RollbackTransactionAsync();

        // Clear context
        _context.ChangeTracker.Clear();

        // Assert
        var savedCredential = await _credentialRepository.GetByIdAsync(credential.Id);
        Assert.Null(savedCredential);
    }

    public void Dispose()
    {
        _context.Database.CloseConnection();
        _context.Dispose();
    }
}
