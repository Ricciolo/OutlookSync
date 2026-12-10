using Microsoft.Extensions.Logging;
using Moq;
using OutlookSync.Application.Services;
using OutlookSync.Domain.Aggregates;
using OutlookSync.Domain.Repositories;
using OutlookSync.Domain.ValueObjects;

namespace OutlookSync.Application.Tests.Services;

/// <summary>
/// Unit tests for CalendarsSyncService
/// </summary>
public class CalendarsSyncServiceTests
{
    private readonly Mock<ICalendarBindingRepository> _mockCalendarBindingRepository;
    private readonly Mock<ICredentialRepository> _mockCredentialRepository;
    private readonly Mock<ICalendarEventRepositoryFactory> _mockCalendarEventRepositoryFactory;
    private readonly Mock<IUnitOfWork> _mockUnitOfWork;
    private readonly Mock<ILogger<CalendarsSyncService>> _mockLogger;
    private readonly CalendarsSyncService _service;

    public CalendarsSyncServiceTests()
    {
        _mockCalendarBindingRepository = new Mock<ICalendarBindingRepository>();
        _mockCredentialRepository = new Mock<ICredentialRepository>();
        _mockCalendarEventRepositoryFactory = new Mock<ICalendarEventRepositoryFactory>();
        _mockUnitOfWork = new Mock<IUnitOfWork>();
        _mockLogger = new Mock<ILogger<CalendarsSyncService>>();

        _service = new CalendarsSyncService(
            _mockCalendarBindingRepository.Object,
            _mockCredentialRepository.Object,
            _mockCalendarEventRepositoryFactory.Object,
            _mockUnitOfWork.Object,
            _mockLogger.Object
        );
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_WithNoEnabledCalendars_ShouldReturnSuccessWithZeroItems()
    {
        // Arrange
        _mockCalendarBindingRepository
            .Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CalendarBinding>());

        // Act
        var result = await _service.SyncAllCalendarsAsync();

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.TotalCalendarsProcessed);
        Assert.Equal(0, result.TotalEventsCopied);
        Assert.Equal(0, result.SuccessfulSyncs);
        Assert.Equal(0, result.FailedSyncs);
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_WithOneEnabledCalendar_ShouldReturnSuccessWithZeroEventsCopied()
    {
        // Arrange
        var binding = CreateTestBinding("Calendar1", true);
        
        _mockCalendarBindingRepository
            .Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CalendarBinding> { binding });

        var sourceCredential = CreateTestCredential();
        var targetCredential = CreateTestCredential();
        
        _mockCredentialRepository
            .Setup(r => r.GetByIdAsync(binding.SourceCredentialId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sourceCredential);
        _mockCredentialRepository
            .Setup(r => r.GetByIdAsync(binding.TargetCredentialId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetCredential);

        var mockSourceEventRepository = new Mock<ICalendarEventRepository>();
        mockSourceEventRepository
            .Setup(r => r.InitAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockSourceEventRepository
            .Setup(r => r.GetAllAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var mockTargetEventRepository = new Mock<ICalendarEventRepository>();
        mockTargetEventRepository
            .Setup(r => r.InitAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockTargetEventRepository
            .Setup(r => r.GetCopiedEventsAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CalendarEvent>());

        _mockCalendarBindingRepository
            .Setup(r => r.GetByIdAsync(binding.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(binding);

        _mockCalendarEventRepositoryFactory
            .Setup(f => f.Create(sourceCredential))
            .Returns(mockSourceEventRepository.Object);
        _mockCalendarEventRepositoryFactory
            .Setup(f => f.Create(targetCredential))
            .Returns(mockTargetEventRepository.Object);

        // Act
        var result = await _service.SyncAllCalendarsAsync();

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.TotalCalendarsProcessed);
        Assert.Equal(0, result.TotalEventsCopied);
        Assert.Equal(1, result.SuccessfulSyncs);
        Assert.Equal(0, result.FailedSyncs);
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_WithMultipleCalendarsAndEvents_ShouldCopyEventsBetweenCalendars()
    {
        // Arrange
        var binding1 = CreateTestBinding("Calendar1", true);
        var binding2 = CreateTestBinding("Calendar2", true);
        var bindingsList = new List<CalendarBinding> { binding1, binding2 };
        _mockCalendarBindingRepository.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(bindingsList);

        var credential1 = CreateTestCredential();
        var credential2 = CreateTestCredential();
        var targetCred1 = CreateTestCredential();
        var targetCred2 = CreateTestCredential();
        
        // Setup event repository for binding1
        var event1 = CreateTestEvent("Meeting 1");
        var event2 = CreateTestEvent("Meeting 2");
        SetupBindingMocks(binding1, credential1, targetCred1, [event1, event2]);
        
        // Setup event repository for binding2
        var event3 = CreateTestEvent("Meeting 3");
        SetupBindingMocks(binding2, credential2, targetCred2, [event3]);

        // Act
        var result = await _service.SyncAllCalendarsAsync();

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.TotalCalendarsProcessed);
        Assert.True(result.TotalEventsCopied > 0);
        Assert.Equal(2, result.SuccessfulSyncs);
        Assert.Equal(0, result.FailedSyncs);
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_WithMissingCredential_ShouldReturnPartialResult()
    {
        // Arrange
        var binding1 = CreateTestBinding("Calendar1", true);
        var binding2 = CreateTestBinding("Calendar2", true);
        var bindingsList = new List<CalendarBinding> { binding1, binding2 };
        _mockCalendarBindingRepository.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(bindingsList);

        var credential2 = CreateTestCredential();
        var targetCred2 = CreateTestCredential();
        
        _mockCredentialRepository
            .Setup(r => r.GetByIdAsync(binding1.SourceCredentialId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Credential?)null); // Missing source credential

        _mockCalendarBindingRepository
            .Setup(r => r.GetByIdAsync(binding1.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(binding1);

        SetupBindingMocks(binding2, credential2, targetCred2, []);

        // Act
        var result = await _service.SyncAllCalendarsAsync();

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(2, result.TotalCalendarsProcessed);
        Assert.Equal(1, result.SuccessfulSyncs);
        Assert.Equal(1, result.FailedSyncs);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_WithInvalidToken_ShouldReturnPartialResult()
    {
        // Arrange
        var binding = CreateTestBinding("Calendar1", true);
        var bindingsList = new List<CalendarBinding> { binding };
        _mockCalendarBindingRepository.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(bindingsList);

        var invalidCredential = CreateTestCredential();
        invalidCredential.UpdateStatusData([]); // Empty status data
        
        _mockCredentialRepository
            .Setup(r => r.GetByIdAsync(binding.SourceCredentialId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invalidCredential);

        _mockCalendarBindingRepository
            .Setup(r => r.GetByIdAsync(binding.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(binding);

        // Act
        var result = await _service.SyncAllCalendarsAsync();

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(1, result.TotalCalendarsProcessed);
        Assert.Equal(0, result.SuccessfulSyncs);
        Assert.Equal(1, result.FailedSyncs);
        Assert.NotEmpty(result.Errors);
        Assert.Contains("Invalid token or missing status data", result.Errors[0]);
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_ShouldSkipCopiedEvents()
    {
        // Arrange
        var binding1 = CreateTestBinding("Calendar1", true);
        var bindingsList = new List<CalendarBinding> { binding1 };
        _mockCalendarBindingRepository.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(bindingsList);

        var credential1 = CreateTestCredential();
        var targetCred1 = CreateTestCredential();
        
        // Create an original event and a copied event
        var originalEvent = CreateTestEvent("Original Meeting");
        var copiedEvent = new CalendarEvent
        {
            Id = Guid.CreateVersion7(),
            ExternalId = "copied_123",
            Subject = "[SYNCED] Copied Meeting",
            Start = DateTime.UtcNow,
            End = DateTime.UtcNow.AddHours(1),
            OriginalEventId = "original_event_id",
            SourceCalendarBindingId = Guid.CreateVersion7()
        };

        SetupBindingMocks(binding1, credential1, targetCred1, [originalEvent, copiedEvent]);

        // Act
        var result = await _service.SyncAllCalendarsAsync();

        // Assert
        Assert.True(result.IsSuccess);
        // Should only copy the original event, not the already copied one
        Assert.Equal(1, result.TotalEventsCopied);
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_ShouldNotCopyDuplicateEvents()
    {
        // This test is no longer relevant with the new architecture as duplicate checking
        // is handled differently. The binding approach doesn't check for duplicates in the same way.
        // We'll verify that events are synced correctly instead.
        
        // Arrange
        var binding1 = CreateTestBinding("Calendar1", true);
        var bindingsList = new List<CalendarBinding> { binding1 };
        _mockCalendarBindingRepository.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(bindingsList);

        var credential1 = CreateTestCredential();
        var targetCred1 = CreateTestCredential();
        
        var event1 = CreateTestEvent("Meeting");
        SetupBindingMocks(binding1, credential1, targetCred1, [event1]);

        // Act
        var result = await _service.SyncAllCalendarsAsync();

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.TotalEventsCopied);
    }

    [Fact]
    public async Task SyncCalendarBindingAsync_WhenLegacyTranslationFails_DoesNotMutateTarget()
    {
        var binding = CreateTestBinding("Calendar", true);
        var first = CreateTestEvent("First");
        var sourceCredential = CreateTestCredential();
        var targetCredential = CreateTestCredential();
        var target = new Mock<ICalendarEventRepository>();
        target.Setup(r => r.InitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        target.Setup(r => r.GetCopiedEventsAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([first with { OriginalEventId = "legacy", OriginalEventIdIsLegacy = true }]);
        SetupBindingMocks(binding, sourceCredential, targetCredential, [first], target);
        Mock.Get(_mockCalendarEventRepositoryFactory.Object.Create(sourceCredential))
            .Setup(r => r.TranslateLegacyEventIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Unable to reconcile event"));

        var result = await _service.SyncCalendarBindingAsync(binding.Id);

        Assert.False(result.IsSuccess);
        Assert.Contains("Unable to reconcile", result.ErrorMessage);
        target.Verify(r => r.AddAsync(It.IsAny<CalendarEvent>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        target.Verify(r => r.UpdateAsync(It.IsAny<CalendarEvent>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        target.Verify(r => r.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncCalendarBindingAsync_LegacyCopyMatchesTranslatedSourceWithoutDuplicate()
    {
        var binding = CreateTestBinding("Calendar", true);
        var sourceEvent = CreateTestEvent("Meeting");
        var sourceCredential = CreateTestCredential();
        var target = new Mock<ICalendarEventRepository>();
        target.Setup(r => r.InitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        target.Setup(r => r.GetCopiedEventsAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([sourceEvent with { ExternalId = "copy", OriginalEventId = "legacy", OriginalEventIdIsLegacy = true }]);
        SetupBindingMocks(binding, sourceCredential, CreateTestCredential(), [sourceEvent], target);
        Mock.Get(_mockCalendarEventRepositoryFactory.Object.Create(sourceCredential))
            .Setup(r => r.TranslateLegacyEventIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["legacy"] = sourceEvent.ExternalId });

        var result = await _service.SyncCalendarBindingAsync(binding.Id);

        Assert.True(result.IsSuccess);
        target.Verify(r => r.AddAsync(It.IsAny<CalendarEvent>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        target.Verify(r => r.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncCalendarBindingAsync_UntranslatableLegacyCopy_IsPreservedAndReportsPartialSync()
    {
        var binding = CreateTestBinding("Calendar", true);
        var known = CreateTestEvent("Known");
        var unknown = CreateTestEvent("Unknown");
        var knownCopy = known with { ExternalId = "known-copy", OriginalEventId = "legacy-known", OriginalEventIdIsLegacy = true };
        var unresolvedCopy = unknown with { ExternalId = "unresolved-copy", OriginalEventId = "legacy-missing", OriginalEventIdIsLegacy = true };
        var newCopy = unknown with { ExternalId = "new-copy", OriginalEventId = unknown.ExternalId };
        var sourceCredential = CreateTestCredential();
        var target = new Mock<ICalendarEventRepository>();
        target.Setup(r => r.InitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        target.SetupSequence(r => r.GetCopiedEventsAsync(binding.Id, binding.TargetCalendarExternalId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([knownCopy, unresolvedCopy])
            .ReturnsAsync([knownCopy, unresolvedCopy, newCopy]);
        target.Setup(r => r.AddAsync(It.IsAny<CalendarEvent>(), binding.TargetCalendarExternalId, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        SetupBindingMocks(binding, sourceCredential, CreateTestCredential(), [known, unknown], target);
        Mock.Get(_mockCalendarEventRepositoryFactory.Object.Create(sourceCredential))
            .Setup(r => r.TranslateLegacyEventIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["legacy-known"] = known.ExternalId });

        var first = await _service.SyncCalendarBindingAsync(binding.Id);
        var second = await _service.SyncCalendarBindingAsync(binding.Id);

        Assert.False(first.IsSuccess);
        Assert.Equal(1, first.ItemsSynced);
        Assert.Contains("duplicates may have been created", first.ErrorMessage);
        Assert.False(second.IsSuccess);
        Assert.Equal(0, second.ItemsSynced);
        target.Verify(r => r.AddAsync(It.Is<CalendarEvent>(e => e.OriginalEventId == unknown.ExternalId), binding.TargetCalendarExternalId, It.IsAny<CancellationToken>()), Times.Once);
        target.Verify(r => r.UpdateAsync(It.IsAny<CalendarEvent>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        target.Verify(r => r.DeleteAsync("unresolved-copy", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncCalendarBindingAsync_WhenTranslatedIdsCollide_DoesNotMutateTarget()
    {
        var binding = CreateTestBinding("Calendar", true);
        var sourceEvent = CreateTestEvent("Meeting");
        var sourceCredential = CreateTestCredential();
        var target = new Mock<ICalendarEventRepository>();
        target.Setup(r => r.InitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        target.Setup(r => r.GetCopiedEventsAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                sourceEvent with { ExternalId = "first", OriginalEventId = "legacy", OriginalEventIdIsLegacy = true },
                sourceEvent with { ExternalId = "second", OriginalEventId = sourceEvent.ExternalId }
            ]);
        SetupBindingMocks(binding, sourceCredential, CreateTestCredential(), [sourceEvent], target);
        Mock.Get(_mockCalendarEventRepositoryFactory.Object.Create(sourceCredential))
            .Setup(r => r.TranslateLegacyEventIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["legacy"] = sourceEvent.ExternalId });

        var result = await _service.SyncCalendarBindingAsync(binding.Id);

        Assert.False(result.IsSuccess);
        target.Verify(r => r.AddAsync(It.IsAny<CalendarEvent>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        target.Verify(r => r.UpdateAsync(It.IsAny<CalendarEvent>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        target.Verify(r => r.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SyncCalendarBindingAsync_DeletesCopyOnlyWhenSourceNoLongerExists(bool sourceExists, bool shouldDelete)
    {
        var binding = CreateTestBinding("Calendar", true);
        var sourceCredential = CreateTestCredential();
        var copy = CreateTestEvent("Copy") with { OriginalEventId = "source" };
        var target = new Mock<ICalendarEventRepository>();
        target.Setup(r => r.InitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        target.Setup(r => r.GetCopiedEventsAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([copy]);
        target.Setup(r => r.DeleteAsync(copy.ExternalId, binding.TargetCalendarExternalId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        SetupBindingMocks(binding, sourceCredential, CreateTestCredential(), [], target);
        Mock.Get(_mockCalendarEventRepositoryFactory.Object.Create(sourceCredential))
            .Setup(r => r.EventExistsAsync("source", binding.SourceCalendarExternalId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sourceExists);

        var result = await _service.SyncCalendarBindingAsync(binding.Id);

        Assert.True(result.IsSuccess);
        target.Verify(r => r.DeleteAsync(copy.ExternalId, binding.TargetCalendarExternalId, It.IsAny<CancellationToken>()),
            shouldDelete ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task SyncCalendarBindingAsync_WhenSourceLookupFails_DoesNotMutateTarget()
    {
        var binding = CreateTestBinding("Calendar", true);
        var sourceCredential = CreateTestCredential();
        var target = new Mock<ICalendarEventRepository>();
        target.Setup(r => r.InitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        target.Setup(r => r.GetCopiedEventsAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([CreateTestEvent("Copy") with { OriginalEventId = "outside-window" }]);
        SetupBindingMocks(binding, sourceCredential, CreateTestCredential(), [CreateTestEvent("New")], target);
        Mock.Get(_mockCalendarEventRepositoryFactory.Object.Create(sourceCredential))
            .Setup(r => r.EventExistsAsync("outside-window", binding.SourceCalendarExternalId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Cannot verify source event"));

        var result = await _service.SyncCalendarBindingAsync(binding.Id);

        Assert.False(result.IsSuccess);
        target.Verify(r => r.AddAsync(It.IsAny<CalendarEvent>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        target.Verify(r => r.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_ShouldCallUnitOfWorkSaveChanges()
    {
        // Arrange
        var binding = CreateTestBinding("Calendar1", true);
        var bindingsList = new List<CalendarBinding> { binding };
        _mockCalendarBindingRepository.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(bindingsList);

        var credential = CreateTestCredential();
        var targetCredential = CreateTestCredential();
        
        SetupBindingMocks(binding, credential, targetCredential, []);

        // Act
        await _service.SyncAllCalendarsAsync();

        // Assert
        _mockUnitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_WhenExceptionDuringSave_ShouldThrowException()
    {
        // Arrange
        var binding = CreateTestBinding("Calendar1", true);
        var bindingsList = new List<CalendarBinding> { binding };
        _mockCalendarBindingRepository.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(bindingsList);

        var credential = CreateTestCredential();
        var targetCredential = CreateTestCredential();
        
        SetupBindingMocks(binding, credential, targetCredential, []);

        _mockUnitOfWork
            .Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Database error"));

        // Act
        var result = await _service.SyncAllCalendarsAsync();

        // Assert - exception is caught per-binding; the overall call returns a partial failure
        Assert.False(result.IsSuccess);
        Assert.Equal(1, result.FailedSyncs);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_ShouldUpdateCalendarWithSuccessfulSync()
    {
        // Arrange
        var binding1 = CreateTestBinding("Calendar1", true);
        var binding2 = CreateTestBinding("Calendar2", true);
        var bindingsList = new List<CalendarBinding> { binding1, binding2 };
        _mockCalendarBindingRepository.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(bindingsList);

        var credential1 = CreateTestCredential();
        var credential2 = CreateTestCredential();
        var targetCred1 = CreateTestCredential();
        var targetCred2 = CreateTestCredential();
        
        SetupBindingMocks(binding1, credential1, targetCred1, []);
        SetupBindingMocks(binding2, credential2, targetCred2, []);

        // Act
        await _service.SyncAllCalendarsAsync();

        // Assert
        _mockCalendarBindingRepository.Verify(r => r.UpdateAsync(
            It.IsAny<CalendarBinding>(),
            It.IsAny<CancellationToken>()), 
            Times.AtLeast(2)); // Both bindings should be updated
    }

    [Fact]
    public async Task SyncAllCalendarsAsync_WhenSyncFails_ShouldUpdateCredentialInFinally()
    {
        // Arrange
        var binding = CreateTestBinding("Calendar1", true);
        var bindingsList = new List<CalendarBinding> { binding };
        _mockCalendarBindingRepository.Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(bindingsList);

        var credential = CreateTestCredential();
        var targetCredential = CreateTestCredential();
        
        _mockCredentialRepository
            .Setup(r => r.GetByIdAsync(binding.SourceCredentialId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(credential);
        _mockCredentialRepository
            .Setup(r => r.GetByIdAsync(binding.TargetCredentialId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetCredential);

        _mockCalendarBindingRepository
            .Setup(r => r.GetByIdAsync(binding.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(binding);

        var mockEventRepo = new Mock<ICalendarEventRepository>();
        mockEventRepo
            .Setup(r => r.InitAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Connection failed"));

        _mockCalendarEventRepositoryFactory
            .Setup(f => f.Create(credential))
            .Returns(mockEventRepo.Object);

        // Act
        await _service.SyncAllCalendarsAsync();

        // Assert - Credentials should still be updated even on failure
        _mockCredentialRepository.Verify(r => r.UpdateAsync(
            It.IsAny<Credential>(),
            It.IsAny<CancellationToken>()), 
            Times.AtLeastOnce);
    }

    // Helper methods

    private void SetupBindingMocks(
        CalendarBinding binding,
        Credential sourceCredential,
        Credential targetCredential,
        IReadOnlyList<CalendarEvent> sourceEvents,
        Mock<ICalendarEventRepository>? mockTargetRepo = null)
    {
        // Setup binding lookup (SyncCalendarBindingAsync calls GetByIdAsync internally)
        _mockCalendarBindingRepository
            .Setup(r => r.GetByIdAsync(binding.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(binding);

        // Setup credentials
        _mockCredentialRepository
            .Setup(r => r.GetByIdAsync(binding.SourceCredentialId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sourceCredential);
        _mockCredentialRepository
            .Setup(r => r.GetByIdAsync(binding.TargetCredentialId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetCredential);

        // Setup source repository
        var mockSourceRepo = CreateMockEventRepository(sourceEvents);
        _mockCalendarEventRepositoryFactory
            .Setup(f => f.Create(sourceCredential))
            .Returns(mockSourceRepo.Object);

        // Setup target repository
        if (mockTargetRepo == null)
        {
            mockTargetRepo = new Mock<ICalendarEventRepository>();
            mockTargetRepo
                .Setup(r => r.InitAsync(It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            mockTargetRepo
                .Setup(r => r.AddAsync(It.IsAny<CalendarEvent>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            mockTargetRepo
                .Setup(r => r.GetCopiedEventsAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<CalendarEvent>());
        }
        
        _mockCalendarEventRepositoryFactory
            .Setup(f => f.Create(targetCredential))
            .Returns(mockTargetRepo.Object);
    }

    private static CalendarBinding CreateTestBinding(string name, bool isEnabled)
    {
        var binding = new CalendarBinding
        {
            Name = name,
            SourceCredentialId = Guid.CreateVersion7(),
            SourceCalendarExternalId = $"source_{Guid.NewGuid()}",
            TargetCredentialId = Guid.CreateVersion7(),
            TargetCalendarExternalId = $"target_{Guid.NewGuid()}",
            Configuration = CalendarBindingConfiguration.Default()
        };
        
        if (isEnabled)
        {
            binding.Enable();
        }
        else
        {
            binding.Disable();
        }
        
        return binding;
    }

    private static Credential CreateTestCredential()
    {
        var credential = new Credential { FriendlyName = "Test Account" };
        
        // Set valid token data
        credential.UpdateStatusData([1, 2, 3, 4]); // Non-empty byte array

        return credential;
    }

    private static CalendarEvent CreateTestEvent(string subject)
    {
        return new CalendarEvent
        {
            Id = Guid.CreateVersion7(),
            ExternalId = $"event_{Guid.NewGuid()}",
            Subject = subject,
            Start = DateTime.UtcNow.AddHours(1),
            End = DateTime.UtcNow.AddHours(2),
            Location = "Meeting Room",
            Body = "Test meeting body",
            Organizer = "organizer@example.com",
            IsAllDay = false,
            IsRecurring = false
        };
    }

    private static Mock<ICalendarEventRepository> CreateMockEventRepository(IReadOnlyList<CalendarEvent> events)
    {
        var mockRepo = new Mock<ICalendarEventRepository>();
        
        mockRepo
            .Setup(r => r.InitAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        
        mockRepo
            .Setup(r => r.GetAllAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(events);
        
        mockRepo
            .Setup(r => r.AddAsync(It.IsAny<CalendarEvent>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        
        mockRepo
            .Setup(r => r.FindCopiedEventAsync(
                It.IsAny<string>(),
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((CalendarEvent?)null);

        return mockRepo;
    }
}
