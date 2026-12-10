using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OutlookSync.Application.Services;
using OutlookSync.Domain.Aggregates;
using OutlookSync.Domain.Repositories;

namespace OutlookSync.Application.Tests.Services;

public class CalendarsSyncBackgroundServiceTests
{
    [Fact]
    public async Task HostedService_WhenDisposedMoreThanOnce_AfterStopping_DoesNotThrow()
    {
        TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var bindingRepository = new Mock<ICalendarBindingRepository>();
        bindingRepository.Setup(repository => repository.GetEnabledAsync(It.IsAny<CancellationToken>()))
            .Callback(() => loaded.SetResult())
            .ReturnsAsync(Array.Empty<CalendarBinding>());
        var provider = new Mock<IServiceProvider>();
        provider.Setup(serviceProvider => serviceProvider.GetService(typeof(ICalendarBindingRepository)))
            .Returns(bindingRepository.Object);
        var scope = new Mock<IServiceScope>();
        scope.SetupGet(serviceScope => serviceScope.ServiceProvider).Returns(provider.Object);
        var scopeFactory = new Mock<IServiceScopeFactory>();
        scopeFactory.Setup(factory => factory.CreateScope()).Returns(scope.Object);
        CalendarsSyncBackgroundService hostedService = new(scopeFactory.Object, NullLogger<CalendarsSyncBackgroundService>.Instance);

        await hostedService.StartAsync(CancellationToken.None);
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await hostedService.StopAsync(CancellationToken.None);
        hostedService.Dispose();
        hostedService.Dispose();
    }
}
