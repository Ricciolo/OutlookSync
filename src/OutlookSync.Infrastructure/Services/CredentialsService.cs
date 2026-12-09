using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;
using OutlookSync.Domain.Aggregates;
using OutlookSync.Domain.Services;
using OutlookSync.Infrastructure.Authentication;

namespace OutlookSync.Infrastructure.Services;

/// <summary>Manages interactive credential authentication.</summary>
public partial class CredentialsService : ICredentialsService
{
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);
    [LoggerMessage(Microsoft.Extensions.Logging.LogLevel.Warning, "Interactive credential authentication failed.")]
    private static partial void LogAuthenticationFailed(ILogger logger);
    private readonly ConcurrentDictionary<Guid, PendingAuthSession> _pendingSessions = new();
    private readonly ILogger<CredentialsService> _logger;
    private readonly Func<IPublicClientApplication> _createApplication;

    /// <summary>Creates a credential service.</summary>
    /// <param name="logger">The service logger.</param>
    public CredentialsService(ILogger<CredentialsService> logger)
        : this(logger, MsalHelper.CreatePublicClientApplication)
    {
    }

    internal CredentialsService(ILogger<CredentialsService> logger, Func<IPublicClientApplication> createApplication)
    {
        _logger = logger;
        _createApplication = createApplication;
    }

    /// <inheritdoc/>
    public Task<DeviceCodeInitiationResult> InitializeCredentialAsync(string friendlyName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(friendlyName);
        return StartAsync(new Credential { FriendlyName = friendlyName }, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<DeviceCodeInitiationResult> ReauthenticateCredentialAsync(Credential credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return StartAsync(credential, cancellationToken);
    }

    private async Task<DeviceCodeInitiationResult> StartAsync(Credential credential, CancellationToken cancellationToken)
    {
        CleanupExpiredSessions();
        CancellationTokenSource? cts = null;
        Task<AuthenticationResult>? authenticationTask = null;
        try
        {
            var originalCache = credential.StatusData?.ToArray();
            var workingCache = originalCache?.ToArray();
            IPublicClientApplication app = _createApplication();
            MsalHelper.ConfigureTokenCache(app, () => workingCache, data => workingCache = data);

            IAccount[] accounts = [];
            if (originalCache is { Length: > 0 })
            {
                var legacyApp = PublicClientApplicationBuilder.Create("d3590ed6-52b3-4102-aeff-aad2292ab01c")
                    .WithAuthority(AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
                    .WithRedirectUri("http://localhost")
                    .Build();
                MsalHelper.ConfigureTokenCache(legacyApp, () => originalCache, _ => { });
                var currentAccounts = await app.GetAccountsAsync().ConfigureAwait(false);
                var legacyAccounts = await legacyApp.GetAccountsAsync().ConfigureAwait(false);
                accounts = [.. currentAccounts.Concat(legacyAccounts)
                    .DistinctBy(account => account.HomeAccountId?.Identifier, StringComparer.OrdinalIgnoreCase)];
            }

            if (originalCache is { Length: > 0 } &&
                (accounts.Length != 1 || string.IsNullOrWhiteSpace(accounts[0].HomeAccountId?.Identifier)))
            {
                return DeviceCodeInitiationResult.Failure("Cannot verify the existing account. The credential was not changed.");
            }

            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(SessionLifetime);
            var webUi = new PasteWebUi();
            DateTimeOffset expiresOn = DateTimeOffset.UtcNow.Add(SessionLifetime);
            authenticationTask = app.AcquireTokenInteractive(MsalHelper.GraphScopes)
                .WithCustomWebUi(webUi)
                .ExecuteAsync(cts.Token);
            Task first = await Task.WhenAny(webUi.Request.Task, authenticationTask).WaitAsync(cts.Token).ConfigureAwait(false);
            if (first == authenticationTask)
            {
                await authenticationTask.ConfigureAwait(false);
                return DeviceCodeInitiationResult.Failure("Authentication ended before an authorization URL was available.");
            }

            AuthorizationRequest request = await webUi.Request.Task.ConfigureAwait(false);
            var session = new PendingAuthSession(credential, originalCache, () => workingCache, accounts.FirstOrDefault()?.HomeAccountId?.Identifier,
                webUi, request, authenticationTask, cts, expiresOn);
            var id = Guid.NewGuid();
            if (!_pendingSessions.TryAdd(id, session))
            {
                throw new InvalidOperationException("Could not create an authentication session.");
            }

            cts = null;
            session.Cancellation.Token.Register(() => CancelCredential(id));
            if (!_pendingSessions.ContainsKey(id))
            {
                return DeviceCodeInitiationResult.Failure("Authentication was cancelled or expired.");
            }

            return DeviceCodeInitiationResult.Success(id, request.AuthorizationUri.AbsoluteUri, expiresOn);
        }
        catch (OperationCanceledException)
        {
            return DeviceCodeInitiationResult.Failure("Authentication was cancelled or expired.");
        }
        catch (Exception)
        {
            LogAuthenticationFailed(_logger);
            return DeviceCodeInitiationResult.Failure("Could not start authentication. Please try again.");
        }
        finally
        {
            if (cts != null)
            {
                cts.Cancel();
                if (authenticationTask == null)
                {
                    cts.Dispose();
                }
                else
                {
                    var source = cts;
                    _ = authenticationTask.ContinueWith(task =>
                    {
                        _ = task.Exception;
                        source.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task<CredentialCompletionResult> CompleteCredentialAsync(Guid sessionId, string response, CancellationToken cancellationToken = default)
    {
        CleanupExpiredSessions();
        if (!_pendingSessions.TryGetValue(sessionId, out PendingAuthSession? session))
        {
            return CredentialCompletionResult.Failure("Session not found or expired.");
        }

        if (!TryParseResponse(response, session.Request, out Uri? redirect))
        {
            return CredentialCompletionResult.Pending("Invalid redirect URI, state, or authorization code. Please check the response and try again.");
        }

        if (Interlocked.CompareExchange(ref session.Completing, 1, 0) != 0)
        {
            return CredentialCompletionResult.Pending("Authentication is already being completed.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.WebUi.Response.TrySetResult(redirect!);
            AuthenticationResult result = await session.AuthenticationTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (session.Sync)
            {
                if (session.Cancelled || session.Cancellation.IsCancellationRequested || DateTimeOffset.UtcNow >= session.ExpiresOn || cancellationToken.IsCancellationRequested)
                {
                    return CredentialCompletionResult.Failure("Authentication was cancelled or expired.");
                }

                if (session.OriginalAccountId != null && !string.Equals(session.OriginalAccountId, result.Account?.HomeAccountId?.Identifier, StringComparison.OrdinalIgnoreCase))
                {
                    return CredentialCompletionResult.Failure("The signed-in account does not match the existing credential.");
                }

                var cache = session.GetWorkingCache();
                lock (session.Credential)
                {
                    if (!CacheEquals(session.OriginalCache, session.Credential.StatusData))
                    {
                        return CredentialCompletionResult.Failure("The credential changed during authentication. Please try again.");
                    }

                    if (cache is not { Length: > 0 })
                    {
                        return CredentialCompletionResult.Failure("Authentication did not produce a token cache.");
                    }

                    session.Credential.UpdateStatusData(cache);
                }

                return CredentialCompletionResult.Success(session.Credential);
            }
        }
        catch (OperationCanceledException)
        {
            return CredentialCompletionResult.Failure("Authentication was cancelled or expired.");
        }
        catch (Exception)
        {
            LogAuthenticationFailed(_logger);
            return CredentialCompletionResult.Failure("Authentication failed. Please start again.");
        }
        finally
        {
            CancelCredential(sessionId);
        }
    }

    /// <inheritdoc/>
    public void CancelCredential(Guid sessionId)
    {
        if (_pendingSessions.TryRemove(sessionId, out PendingAuthSession? session))
        {
            lock (session.Sync)
            {
                session.Cancelled = true;
                session.Cancellation.Cancel();
            }

            _ = session.AuthenticationTask.ContinueWith(task =>
            {
                _ = task.Exception;
                session.Cancellation.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <inheritdoc/>
    public async Task<CredentialCompletionResult> RefreshCredentialAsync(Credential credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var original = credential.StatusData?.ToArray();
        if (original is not { Length: > 0 })
        {
            return CredentialCompletionResult.Failure("No token cache is available. Please sign in again.");
        }

        try
        {
            var working = original.ToArray();
            IPublicClientApplication app = _createApplication();
            MsalHelper.ConfigureTokenCache(app, () => working, data => working = data);
            IAccount[] accounts = [.. (await app.GetAccountsAsync().ConfigureAwait(false))];
            if (accounts.Length != 1)
            {
                return CredentialCompletionResult.Failure("The account could not be identified. Please sign in again.");
            }

            await app.AcquireTokenSilent(MsalHelper.GraphScopes, accounts[0]).ExecuteAsync(cancellationToken).ConfigureAwait(false);
            lock (credential)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!CacheEquals(original, credential.StatusData))
                {
                    return CredentialCompletionResult.Failure("The credential changed during refresh. Please try again.");
                }

                if (working is { Length: > 0 })
                {
                    credential.UpdateStatusData(working);
                }
            }

            return CredentialCompletionResult.Success(credential);
        }
        catch (OperationCanceledException)
        {
            return CredentialCompletionResult.Failure("Token refresh was cancelled.");
        }
        catch (Exception)
        {
            LogAuthenticationFailed(_logger);
            return CredentialCompletionResult.Failure("Token refresh failed. Please sign in again.");
        }
    }

    private static bool CacheEquals(byte[]? left, byte[]? right) =>
        left == null ? right == null : right != null && left.AsSpan().SequenceEqual(right);

    private void CleanupExpiredSessions()
    {
        foreach (var item in _pendingSessions)
        {
            if (DateTimeOffset.UtcNow >= item.Value.ExpiresOn || item.Value.Cancellation.IsCancellationRequested)
            {
                CancelCredential(item.Key);
            }
        }
    }

    private static bool TryParseResponse(string? response, AuthorizationRequest request, out Uri? result)
    {
        result = null;
        response = response?.Trim();
        if (string.IsNullOrEmpty(response) || response.Length > 16384)
        {
            return false;
        }

        if (!response.Contains("://", StringComparison.Ordinal))
        {
            if (response.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "?&#=:/\\%".Contains(c)))
            {
                return false;
            }

            result = new Uri(request.RedirectUri.AbsoluteUri + "?code=" + Uri.EscapeDataString(response) + "&state=" + Uri.EscapeDataString(request.State));
            return true;
        }

        if (!Uri.TryCreate(response, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, request.RedirectUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, request.RedirectUri.Host, StringComparison.OrdinalIgnoreCase) ||
            uri.Port != request.RedirectUri.Port || uri.AbsolutePath != request.RedirectUri.AbsolutePath ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !TryReadParameters(uri.Query, out var parameters) ||
            !parameters.TryGetValue("state", out var state) || state != request.State ||
            (parameters.TryGetValue("code", out var code) == parameters.ContainsKey("error")) ||
            (parameters.ContainsKey("code") && string.IsNullOrWhiteSpace(code)) ||
            (parameters.TryGetValue("error", out var error) && string.IsNullOrWhiteSpace(error)))
        {
            return false;
        }

        result = uri;
        return true;
    }

    private static bool TryReadParameters(string query, out Dictionary<string, string> parameters)
    {
        parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0 || HasInvalidEscape(part))
            {
                return false;
            }

            var key = Uri.UnescapeDataString(part[..equals].Replace('+', ' '));
            var value = Uri.UnescapeDataString(part[(equals + 1)..].Replace('+', ' '));
            if (!parameters.TryAdd(key, value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasInvalidEscape(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '%' && (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) || !Uri.IsHexDigit(value[i + 2])))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record AuthorizationRequest(Uri AuthorizationUri, Uri RedirectUri, string State);

    private sealed class PasteWebUi : ICustomWebUi
    {
        public TaskCompletionSource<AuthorizationRequest> Request { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Uri> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Uri> AcquireAuthorizationCodeAsync(Uri authorizationUri, Uri redirectUri, CancellationToken cancellationToken)
        {
            if (!TryReadParameters(authorizationUri.Query, out var parameters) || !parameters.TryGetValue("state", out var state) || string.IsNullOrEmpty(state))
            {
                throw new InvalidOperationException("Authorization request did not contain a valid state.");
            }

            Request.TrySetResult(new AuthorizationRequest(authorizationUri, redirectUri, state));
            return await Response.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class PendingAuthSession(Credential credential, byte[]? originalCache, Func<byte[]?> getWorkingCache,
        string? originalAccountId, PasteWebUi webUi, AuthorizationRequest request, Task<AuthenticationResult> authenticationTask,
        CancellationTokenSource cancellation, DateTimeOffset expiresOn)
    {
        public Credential Credential { get; } = credential;
        public byte[]? OriginalCache { get; } = originalCache;
        public Func<byte[]?> GetWorkingCache { get; } = getWorkingCache;
        public string? OriginalAccountId { get; } = originalAccountId;
        public PasteWebUi WebUi { get; } = webUi;
        public AuthorizationRequest Request { get; } = request;
        public Task<AuthenticationResult> AuthenticationTask { get; } = authenticationTask;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public DateTimeOffset ExpiresOn { get; } = expiresOn;
        public object Sync { get; } = new();
        public bool Cancelled { get; set; }
        public int Completing;
    }
}
