using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Identity.Client;
using OutlookSync.Domain.Aggregates;
using OutlookSync.Infrastructure.Services;

namespace OutlookSync.Infrastructure.Tests.Services;

public class CredentialsServiceTests
{
    [Fact]
    public async Task InitializeCredentialAsync_UsesMsalPkceAndCancelsSession()
    {
        Func<IPublicClientApplication> createApp = () => PublicClientApplicationBuilder.Create("14d82eec-204b-4c2f-b7e8-296a70dab67e")
            .WithAuthority(AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
            .WithRedirectUri("http://localhost")
            .WithHttpClientFactory(new TestHttpClientFactory())
            .Build();
        var service = (CredentialsService)Activator.CreateInstance(typeof(CredentialsService),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [NullLogger<CredentialsService>.Instance, createApp], null)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = await service.InitializeCredentialAsync("Probe", cts.Token);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Contains("code_challenge=", result.AuthorizationUrl);
        Assert.Contains("code_challenge_method=S256", result.AuthorizationUrl);
        Assert.Contains("state=", result.AuthorizationUrl);
        Assert.Contains("offline_access", result.AuthorizationUrl);
        service.CancelCredential(result.SessionId);
        var completion = await service.CompleteCredentialAsync(result.SessionId, "code");
        Assert.False(completion.IsSuccess);
    }

    [Fact]
    public async Task CompleteCredentialAsync_RedeemsCodeThroughMsalAndStoresCache()
    {
        var handler = new TestHttpHandler();
        Func<IPublicClientApplication> createApp = () => PublicClientApplicationBuilder.Create("14d82eec-204b-4c2f-b7e8-296a70dab67e")
            .WithAuthority(AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
            .WithRedirectUri("http://localhost")
            .WithHttpClientFactory(new TestHttpClientFactory(handler))
            .Build();
        var service = (CredentialsService)Activator.CreateInstance(typeof(CredentialsService),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [NullLogger<CredentialsService>.Instance, createApp], null)!;
        var start = await service.InitializeCredentialAsync("Test");
        Assert.True(start.IsSuccess, start.ErrorMessage);

        var result = await service.CompleteCredentialAsync(start.SessionId, "authorization-code");

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.NotEmpty(result.Credential!.StatusData!);
        Assert.Contains("code_verifier=", handler.TokenRequestBody);
        Assert.Contains("code=authorization-code", handler.TokenRequestBody);
    }

    [Fact]
    public async Task RefreshCredentialAsync_WithRestoredCache_RedeemsRefreshToken()
    {
        var handler = new TestHttpHandler(1);
        Func<IPublicClientApplication> createApp = () => PublicClientApplicationBuilder.Create("14d82eec-204b-4c2f-b7e8-296a70dab67e")
            .WithAuthority(AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
            .WithRedirectUri("http://localhost")
            .WithHttpClientFactory(new TestHttpClientFactory(handler))
            .Build();
        CredentialsService CreateService() => (CredentialsService)Activator.CreateInstance(typeof(CredentialsService),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [NullLogger<CredentialsService>.Instance, createApp], null)!;
        var service = CreateService();
        var start = await service.InitializeCredentialAsync("Test");
        var authenticated = await service.CompleteCredentialAsync(start.SessionId, "authorization-code");
        Assert.True(authenticated.IsSuccess, authenticated.ErrorMessage);

        var restored = new Credential { FriendlyName = "Test" };
        restored.UpdateStatusData(authenticated.Credential!.StatusData!.ToArray());
        var refreshed = await CreateService().RefreshCredentialAsync(restored);

        Assert.True(refreshed.IsSuccess, refreshed.ErrorMessage);
        Assert.Contains("grant_type=refresh_token", handler.TokenRequestBody);
    }

    [Fact]
    public async Task ReauthenticateCredentialAsync_IdentifiesAndPreservesLegacyClientCache()
    {
        static CredentialsService CreateService(string clientId)
        {
            Func<IPublicClientApplication> createApp = () => PublicClientApplicationBuilder.Create(clientId)
                .WithAuthority(AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
                .WithRedirectUri("http://localhost")
                .WithHttpClientFactory(new TestHttpClientFactory())
                .Build();
            return (CredentialsService)Activator.CreateInstance(typeof(CredentialsService),
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                [NullLogger<CredentialsService>.Instance, createApp], null)!;
        }

        var oldService = CreateService("d3590ed6-52b3-4102-aeff-aad2292ab01c");
        var oldStart = await oldService.InitializeCredentialAsync("Existing");
        var oldResult = await oldService.CompleteCredentialAsync(oldStart.SessionId, "old-code");
        Assert.True(oldResult.IsSuccess, oldResult.ErrorMessage);
        Credential credential = oldResult.Credential!;
        var oldCache = credential.StatusData!;
        var service = CreateService("14d82eec-204b-4c2f-b7e8-296a70dab67e");

        var start = await service.ReauthenticateCredentialAsync(credential);
        Assert.True(start.IsSuccess, start.ErrorMessage);
        Assert.Same(oldCache, credential.StatusData);
        var result = await service.CompleteCredentialAsync(start.SessionId, "new-code");

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.NotSame(oldCache, credential.StatusData);
        Assert.Contains("d3590ed6-52b3-4102-aeff-aad2292ab01c", Encoding.UTF8.GetString(credential.StatusData!));
    }
    private readonly CredentialsService _service;

    public CredentialsServiceTests()
    {
        var logger = NullLogger<CredentialsService>.Instance;
        _service = new CredentialsService(logger);
    }

    [Fact]
    public async Task InitializeCredentialAsync_WithNullFriendlyName_ThrowsArgumentNullException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(
            async () => await _service.InitializeCredentialAsync(null!));
    }

    [Fact]
    public async Task InitializeCredentialAsync_WithEmptyFriendlyName_ThrowsArgumentException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            async () => await _service.InitializeCredentialAsync(string.Empty));
    }

    [Fact]
    public async Task InitializeCredentialAsync_WithWhitespaceFriendlyName_ThrowsArgumentException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            async () => await _service.InitializeCredentialAsync("   "));
    }

    [Fact]
    public async Task CompleteCredentialAsync_WithInvalidSessionId_ReturnsFailure()
    {
        // Arrange
        var invalidSessionId = Guid.NewGuid();

        // Act
        var result = await _service.CompleteCredentialAsync(invalidSessionId, "code");

        // Assert
        Assert.False(result.IsSuccess);
        Assert.False(result.IsPending);
        Assert.Contains("not found", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("http://localhost/?code=good&state=expected", true)]
    [InlineData("http://localhost/?code=good&state=wrong", false)]
    [InlineData("http://localhost/?code=good", false)]
    [InlineData("http://localhost/?code=good&state=expected&state=expected", false)]
    [InlineData("http://localhost/?code=good&error=denied&state=expected", false)]
    [InlineData("http://localhost/?error=access_denied&state=expected", true)]
    [InlineData("http://localhost.evil/?code=good&state=expected", false)]
    [InlineData("http://localhost:1234/?code=good&state=expected", false)]
    [InlineData("http://localhost/other?code=good&state=expected", false)]
    [InlineData("http://localhost/?code=good&state=expected#fragment", false)]
    [InlineData("http://localhost/?code=good&state=expected%zz", false)]
    [InlineData("abc.def-_~", true)]
    [InlineData("code=abc&state=expected", false)]
    public void ParseResponse_ValidatesRedirectAndState(string response, bool expected)
    {
        Type requestType = typeof(CredentialsService).GetNestedType("AuthorizationRequest", BindingFlags.NonPublic)!;
        var request = Activator.CreateInstance(requestType,
            new Uri("https://login.microsoftonline.com/authorize?state=expected"),
            new Uri("http://localhost"), "expected")!;
        MethodInfo parse = typeof(CredentialsService).GetMethod("TryParseResponse", BindingFlags.Static | BindingFlags.NonPublic)!;
        object?[] arguments = [response, request, null];

        var valid = (bool)parse.Invoke(null, arguments)!;

        Assert.Equal(expected, valid);
        if (response == "abc.def-_~")
        {
            Assert.Equal("http://localhost/?code=abc.def-_~&state=expected", arguments[2]!.ToString());
        }
    }

    [Fact]
    public async Task ReauthenticateCredentialAsync_WithMissingCachedAccount_DoesNotChangeCredential()
    {
        var credential = new OutlookSync.Domain.Aggregates.Credential { FriendlyName = "Existing" };
        byte[] cache = [1, 2, 3];
        credential.UpdateStatusData(cache);

        var result = await _service.ReauthenticateCredentialAsync(credential);

        Assert.False(result.IsSuccess);
        Assert.Same(cache, credential.StatusData);
    }

    [Theory]
    [InlineData("original.account", true)]
    [InlineData("different.account", false)]
    public async Task CompleteCredentialAsync_ReauthenticationChecksIdentityBeforeUpdatingCache(string accountId, bool expectedSuccess)
    {
        var credential = new Credential { FriendlyName = "Existing" };
        byte[] oldCache = [1, 2];
        byte[] newCache = [3, 4];
        credential.UpdateStatusData(oldCache);
        var source = new TaskCompletionSource<AuthenticationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid sessionId = AddSession(credential, oldCache, newCache, "original.account", source.Task);
        source.SetResult(CreateAuthenticationResult(accountId));

        var result = await _service.CompleteCredentialAsync(sessionId, "code");

        Assert.Equal(expectedSuccess, result.IsSuccess);
        Assert.Same(expectedSuccess ? newCache : oldCache, credential.StatusData);
    }

    [Fact]
    public async Task CompleteCredentialAsync_CancelledConcurrentCompletionDoesNotUpdateCache()
    {
        var credential = new Credential { FriendlyName = "Existing" };
        byte[] oldCache = [1, 2];
        credential.UpdateStatusData(oldCache);
        var source = new TaskCompletionSource<AuthenticationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid sessionId = AddSession(credential, oldCache, [3, 4], "original.account", source.Task);

        Task<OutlookSync.Domain.Services.CredentialCompletionResult> first = _service.CompleteCredentialAsync(sessionId, "code");
        var second = await _service.CompleteCredentialAsync(sessionId, "code");
        _service.CancelCredential(sessionId);
        source.SetResult(CreateAuthenticationResult("original.account"));
        var cancelled = await first;

        Assert.True(second.IsPending);
        Assert.False(cancelled.IsSuccess);
        Assert.Same(oldCache, credential.StatusData);
    }

    [Fact]
    public async Task CompleteCredentialAsync_InvalidStateDoesNotConsumeSession()
    {
        var credential = new Credential { FriendlyName = "Existing" };
        byte[] oldCache = [1, 2];
        byte[] newCache = [3, 4];
        credential.UpdateStatusData(oldCache);
        var source = new TaskCompletionSource<AuthenticationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionId = AddSession(credential, oldCache, newCache, "original.account", source.Task);

        var invalid = await _service.CompleteCredentialAsync(sessionId, "http://localhost/?code=code&state=wrong");
        source.SetResult(CreateAuthenticationResult("original.account"));
        var valid = await _service.CompleteCredentialAsync(sessionId, "http://localhost/?code=code&state=expected");

        Assert.True(invalid.IsPending);
        Assert.True(valid.IsSuccess);
        Assert.Same(newCache, credential.StatusData);
    }

    [Fact]
    public async Task CompleteCredentialAsync_ExpiredSessionDoesNotUpdateCache()
    {
        var credential = new Credential { FriendlyName = "Existing" };
        byte[] oldCache = [1, 2];
        credential.UpdateStatusData(oldCache);
        var source = new TaskCompletionSource<AuthenticationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionId = AddSession(credential, oldCache, [3, 4], "original.account", source.Task, DateTimeOffset.UtcNow.AddSeconds(-1));

        var result = await _service.CompleteCredentialAsync(sessionId, "code");
        source.SetResult(CreateAuthenticationResult("original.account"));

        Assert.False(result.IsSuccess);
        Assert.Same(oldCache, credential.StatusData);
    }

    private Guid AddSession(Credential credential, byte[] originalCache, byte[] newCache, string accountId,
        Task<AuthenticationResult> task, DateTimeOffset? expiresOn = null)
    {
        Type serviceType = typeof(CredentialsService);
        Type requestType = serviceType.GetNestedType("AuthorizationRequest", BindingFlags.NonPublic)!;
        var request = Activator.CreateInstance(requestType,
            new Uri("https://login.microsoftonline.com/authorize?state=expected"), new Uri("http://localhost"), "expected")!;
        var webUi = Activator.CreateInstance(serviceType.GetNestedType("PasteWebUi", BindingFlags.NonPublic)!)!;
        var session = Activator.CreateInstance(serviceType.GetNestedType("PendingAuthSession", BindingFlags.NonPublic)!,
            credential, originalCache, (Func<byte[]?>)(() => newCache), accountId, webUi, request, task,
            new CancellationTokenSource(), expiresOn ?? DateTimeOffset.UtcNow.AddMinutes(5))!;
        var sessions = serviceType.GetField("_pendingSessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_service)!;
        var id = Guid.NewGuid();
        sessions.GetType().GetMethod("TryAdd")!.Invoke(sessions, [id, session]);
        return id;
    }

    private static AuthenticationResult CreateAuthenticationResult(string accountId) =>
        new("token", false, "id", DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow.AddHours(1),
            "tenant", new TestAccount(accountId), "unique", ["scope"], Guid.NewGuid(), null!, "Bearer");

    private sealed class TestAccount(string id) : IAccount
    {
        public string Username => "user@example.com";
        public string Environment => "login.microsoftonline.com";
        public AccountId HomeAccountId => new(id);
    }

    private sealed class TestHttpClientFactory(TestHttpHandler? handler = null) : IMsalHttpClientFactory
    {
        private readonly HttpClient _client = new(handler ?? new TestHttpHandler());
        public HttpClient GetHttpClient() => _client;
    }

    private sealed class TestHttpHandler(int expiresIn = 3600) : HttpMessageHandler
    {
        public string TokenRequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string metadata = """
                {
                  "authorization_endpoint": "https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
                  "token_endpoint": "https://login.microsoftonline.com/common/oauth2/v2.0/token",
                  "issuer": "https://login.microsoftonline.com/{tenantid}/v2.0",
                  "jwks_uri": "https://login.microsoftonline.com/common/discovery/v2.0/keys"
                }
                """;
            if (request.Method == HttpMethod.Post)
            {
                TokenRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                var jwt = Encode("{\"alg\":\"none\"}") + "." + Encode("{\"aud\":\"14d82eec-204b-4c2f-b7e8-296a70dab67e\",\"tid\":\"tenant\",\"oid\":\"user\",\"sub\":\"user\",\"preferred_username\":\"user@example.com\"}") + ".";
                var response = JsonSerializer.Serialize(new
                {
                    token_type = "Bearer",
                    access_token = "test-access-token",
                    refresh_token = "test-refresh-token",
                    expires_in = expiresIn,
                    scope = "https://graph.microsoft.com/Calendars.ReadWrite https://graph.microsoft.com/User.Read",
                    id_token = jwt,
                    client_info = Encode("{\"uid\":\"user\",\"utid\":\"tenant\"}")
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(metadata, Encoding.UTF8, "application/json") };
        }
    }
}
