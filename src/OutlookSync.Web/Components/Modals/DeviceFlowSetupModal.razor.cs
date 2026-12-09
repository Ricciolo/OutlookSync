using Microsoft.AspNetCore.Components;
using OutlookSync.Domain.Aggregates;
using OutlookSync.Domain.Repositories;
using OutlookSync.Domain.Services;
using OutlookSync.Infrastructure.Persistence;

namespace OutlookSync.Web.Components.Modals;

/// <summary>Modal component for interactive credential setup.</summary>
public partial class DeviceFlowSetupModal : ComponentBase, IDisposable
{
    private Step _currentStep = Step.FriendlyName;
    private string _friendlyName = string.Empty;
    private string _errorMessage = string.Empty;
    private string _response = string.Empty;
    private DeviceCodeInitiationResult? _authResult;
    private Guid _sessionId;
    private bool _isProcessing;
    private CancellationTokenSource? _operation;
    private byte[]? _originalCache;

    [Inject] private ICredentialsService CredentialsService { get; set; } = default!;
    [Inject] private ICredentialRepository CredentialRepository { get; set; } = default!;
    [Inject] private IUnitOfWork UnitOfWork { get; set; } = default!;

    private enum Step { FriendlyName, WaitingForAuth, Success }

    /// <summary>Gets or sets whether the modal is visible.</summary>
    [Parameter] public bool IsVisible { get; set; }
    /// <summary>Gets or sets the credential being renewed.</summary>
    [Parameter] public Credential? ExistingCredential { get; set; }
    /// <summary>Gets or sets the cancellation callback.</summary>
    [Parameter] public EventCallback OnCancel { get; set; }
    /// <summary>Gets or sets the completion callback.</summary>
    [Parameter] public EventCallback OnComplete { get; set; }

    /// <inheritdoc/>
    protected override void OnParametersSet()
    {
        if (IsVisible && _currentStep == Step.FriendlyName && ExistingCredential != null)
        {
            _friendlyName = ExistingCredential.FriendlyName;
        }
    }

    private async Task StartAsync()
    {
        if (_isProcessing || string.IsNullOrWhiteSpace(_friendlyName))
        {
            return;
        }

        _isProcessing = true;
        _errorMessage = string.Empty;
        _operation?.Dispose();
        _operation = new CancellationTokenSource();
        var operation = _operation;
        CancellationToken token = operation.Token;
        try
        {
            var existingCredential = ExistingCredential;
            Credential? workingCopy = existingCredential is null
                ? null
                : CredentialSaveGuard.CreateWorkingCopy(existingCredential, out _originalCache);
            DeviceCodeInitiationResult result = workingCopy is null
                ? await CredentialsService.InitializeCredentialAsync(_friendlyName, token)
                : await CredentialsService.ReauthenticateCredentialAsync(workingCopy, token);
            if (token.IsCancellationRequested)
            {
                if (result.IsSuccess)
                {
                    CredentialsService.CancelCredential(result.SessionId);
                }

                return;
            }

            if (!result.IsSuccess)
            {
                _errorMessage = result.ErrorMessage ?? "Failed to start authentication.";
                return;
            }

            _authResult = result;
            _sessionId = result.SessionId;
            _currentStep = Step.WaitingForAuth;
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
            {
                _errorMessage = "Failed to start authentication.";
            }
        }
        finally
        {
            if (ReferenceEquals(_operation, operation))
            {
                _isProcessing = false;
            }
        }
    }

    private async Task CompleteAsync()
    {
        if (_isProcessing || _operation == null || string.IsNullOrWhiteSpace(_response))
        {
            return;
        }

        _isProcessing = true;
        _errorMessage = string.Empty;
        var operation = _operation;
        CancellationToken token = operation.Token;
        var existingCredential = ExistingCredential;
        var originalCache = _originalCache;
        try
        {
            CredentialCompletionResult result = await CredentialsService.CompleteCredentialAsync(_sessionId, _response, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            _response = string.Empty;
            if (!result.IsSuccess || result.Credential == null)
            {
                _errorMessage = result.ErrorMessage ?? "Authentication failed.";
                if (!result.IsPending)
                {
                    _sessionId = Guid.Empty;
                    _authResult = null;
                    _currentStep = Step.FriendlyName;
                }

                return;
            }

            _sessionId = Guid.Empty;
            if (existingCredential is not null && result.Credential.StatusData is not { Length: > 0 })
            {
                throw new InvalidOperationException("Authentication did not produce a token cache.");
            }

            using var guard = existingCredential is null
                ? new CredentialSaveGuard(DbContext, null)
                : CredentialSaveGuard.ApplyUpdate(DbContext, existingCredential, originalCache, result.Credential.StatusData!);
            if (existingCredential == null)
            {
                guard.TrackNew(result.Credential);
                await CredentialRepository.AddAsync(result.Credential, token);
            }

            await UnitOfWork.SaveChangesAsync(token);
            guard.Commit();
            if (!token.IsCancellationRequested)
            {
                _currentStep = Step.Success;
            }
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
            {
                _errorMessage = "Could not complete or save the credential.";
                if (_sessionId != Guid.Empty)
                {
                    CredentialsService.CancelCredential(_sessionId);
                }

                _authResult = null;
                _originalCache = null;
                _sessionId = Guid.Empty;
                _currentStep = Step.FriendlyName;
            }
        }
        finally
        {
            if (ReferenceEquals(_operation, operation))
            {
                _isProcessing = false;
            }
        }
    }

    private async Task CancelAsync()
    {
        Reset();
        await OnCancel.InvokeAsync();
    }

    private async Task DoneAsync()
    {
        Reset();
        await OnComplete.InvokeAsync();
    }

    private void Reset()
    {
        _operation?.Cancel();
        if (_sessionId != Guid.Empty)
        {
            CredentialsService.CancelCredential(_sessionId);
        }

        _operation?.Dispose();
        _operation = null;
        _isProcessing = false;
        _sessionId = Guid.Empty;
        _authResult = null;
        _friendlyName = string.Empty;
        _response = string.Empty;
        _errorMessage = string.Empty;
        _currentStep = Step.FriendlyName;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Reset();
        GC.SuppressFinalize(this);
    }
}
