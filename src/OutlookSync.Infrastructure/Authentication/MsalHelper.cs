using Microsoft.Identity.Client;

namespace OutlookSync.Infrastructure.Authentication;

/// <summary>
/// Helper class for centralized MSAL (Microsoft Authentication Library) operations
/// </summary>
public static class MsalHelper
{
    /// <summary>
    /// Office 365 Client ID for public client applications
    /// </summary>
    public const string OfficeClientId = "14d82eec-204b-4c2f-b7e8-296a70dab67e";

    /// <summary>
    /// Gets the Graph delegated permissions. MSAL adds offline_access automatically.
    /// </summary>
    public static string[] GraphScopes => ["https://graph.microsoft.com/Calendars.ReadWrite", "https://graph.microsoft.com/User.Read"];
    
    /// <summary>
    /// Creates a configured Public Client Application for interactive authentication
    /// </summary>
    /// <returns>A configured IPublicClientApplication instance</returns>
    public static IPublicClientApplication CreatePublicClientApplication()
    {
        return PublicClientApplicationBuilder
            .Create(OfficeClientId)
            .WithAuthority(AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
            .WithRedirectUri("http://localhost")
            .Build();
    }
    
    /// <summary>
    /// Configures token cache serialization for a credential
    /// </summary>
    /// <param name="app">The public client application</param>
    /// <param name="getStatusData">Function to get the current status data</param>
    /// <param name="updateStatusData">Action to update the status data</param>
    public static void ConfigureTokenCache(
        IPublicClientApplication app,
        Func<byte[]?> getStatusData,
        Action<byte[]> updateStatusData)
    {
        ArgumentNullException.ThrowIfNull(app, nameof(app));
        ArgumentNullException.ThrowIfNull(getStatusData, nameof(getStatusData));
        ArgumentNullException.ThrowIfNull(updateStatusData, nameof(updateStatusData));
        
        app.UserTokenCache.SetBeforeAccess(args =>
        {
            var statusData = getStatusData();
            if (statusData != null && statusData.Length > 0)
            {
                args.TokenCache.DeserializeMsalV3(statusData);
            }
        });

        app.UserTokenCache.SetAfterAccess(args =>
        {
            if (args.HasStateChanged)
            {
                var tokenCacheData = args.TokenCache.SerializeMsalV3();
                updateStatusData(tokenCacheData);
            }
        });
    }
}
