using OutlookSync.Domain.Aggregates;

namespace OutlookSync.Domain.Services;

/// <summary>
/// Domain service for managing interactive credential authentication.
/// </summary>
public interface ICredentialsService
{
    /// <summary>
    /// Initiates interactive authentication and returns the authorization URL.
    /// </summary>
    /// <param name="friendlyName">Friendly name for the credential</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The authorization URL and session details.</returns>
    Task<DeviceCodeInitiationResult> InitializeCredentialAsync(
        string friendlyName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Initiates interactive authentication for an existing credential.
    /// </summary>
    /// <param name="credential">The existing credential to update.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The authorization URL and session details.</returns>
    Task<DeviceCodeInitiationResult> ReauthenticateCredentialAsync(
        Credential credential,
        CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Completes authentication using the redirect URI or authorization code.
    /// </summary>
    /// <param name="sessionId">The session ID returned from InitializeCredentialAsync</param>
    /// <param name="response">The full redirect URI or authorization code from this session.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A result containing the initialized credential or error information</returns>
    Task<CredentialCompletionResult> CompleteCredentialAsync(
        Guid sessionId,
        string response,
        CancellationToken cancellationToken = default);

    /// <summary>Cancels a pending authentication session.</summary>
    /// <param name="sessionId">The session to cancel.</param>
    void CancelCredential(Guid sessionId);

    /// <summary>
    /// Refreshes an existing credential using its serialized MSAL token cache.
    /// </summary>
    /// <param name="credential">The credential to refresh.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result containing the refreshed credential or error information.</returns>
    Task<CredentialCompletionResult> RefreshCredentialAsync(
        Credential credential,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Result of interactive authentication initiation.
/// </summary>
public record DeviceCodeInitiationResult
{
    /// <summary>
    /// Gets the session ID to use for completing the authentication
    /// </summary>
    public required Guid SessionId { get; init; }
    
    /// <summary>
    /// Gets a value indicating whether the initiation was successful
    /// </summary>
    public required bool IsSuccess { get; init; }
    
    /// <summary>
    /// Gets the error message if initiation failed
    /// </summary>
    public string? ErrorMessage { get; init; }
    
    /// <summary>
    /// Gets the authorization URL to open in the browser.
    /// </summary>
    public string? AuthorizationUrl { get; init; }
    
    /// <summary>
    /// Gets the expiration time for the authentication session.
    /// </summary>
    public DateTimeOffset? ExpiresOn { get; init; }
    
    /// <summary>
    /// Creates a successful result
    /// </summary>
    public static DeviceCodeInitiationResult Success(
        Guid sessionId,
        string authorizationUrl,
        DateTimeOffset expiresOn) =>
        new()
        {
            SessionId = sessionId,
            IsSuccess = true,
            AuthorizationUrl = authorizationUrl,
            ExpiresOn = expiresOn
        };
    
    /// <summary>
    /// Creates a failed result
    /// </summary>
    public static DeviceCodeInitiationResult Failure(string errorMessage) =>
        new()
        {
            SessionId = Guid.Empty,
            IsSuccess = false,
            ErrorMessage = errorMessage
        };
}

/// <summary>
/// Result of credential completion
/// </summary>
public record CredentialCompletionResult
{
    /// <summary>
    /// Gets the initialized credential if successful
    /// </summary>
    public Credential? Credential { get; init; }
    
    /// <summary>
    /// Gets a value indicating whether the completion was successful
    /// </summary>
    public required bool IsSuccess { get; init; }
    
    /// <summary>
    /// Gets the error message if completion failed
    /// </summary>
    public string? ErrorMessage { get; init; }
    
    /// <summary>
    /// Gets a value indicating whether the user is still pending authentication
    /// </summary>
    public bool IsPending { get; init; }
    
    /// <summary>
    /// Creates a successful result
    /// </summary>
    public static CredentialCompletionResult Success(Credential credential) =>
        new()
        {
            IsSuccess = true,
            Credential = credential
        };
    
    /// <summary>
    /// Creates a pending result (user hasn't completed authentication yet)
    /// </summary>
    public static CredentialCompletionResult Pending(string errorMessage = "User authentication is still pending") =>
        new()
        {
            IsSuccess = false,
            IsPending = true,
            ErrorMessage = errorMessage
        };
    
    /// <summary>
    /// Creates a failed result
    /// </summary>
    public static CredentialCompletionResult Failure(string errorMessage) =>
        new()
        {
            IsSuccess = false,
            IsPending = false,
            ErrorMessage = errorMessage
        };
}
