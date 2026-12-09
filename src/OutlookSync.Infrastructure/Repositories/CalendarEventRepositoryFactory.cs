using OutlookSync.Domain.Aggregates;
using OutlookSync.Domain.Repositories;

namespace OutlookSync.Infrastructure.Repositories;

/// <summary>
/// Factory implementation for creating calendar event repositories
/// </summary>
public class CalendarEventRepositoryFactory(HttpClient httpClient) : ICalendarEventRepositoryFactory
{
    /// <inheritdoc/>
    public ICalendarEventRepository Create(Credential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);

        if (!credential.IsTokenValid())
        {
            throw new InvalidOperationException("Token is invalid or expired");
        }

        if (credential.StatusData == null || credential.StatusData.Length == 0)
        {
            throw new InvalidOperationException("Status data is missing");
        }

        return new GraphCalendarEventRepository(credential, httpClient);
    }
}
