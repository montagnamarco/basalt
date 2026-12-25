namespace Basalt.Workspace.Ai.Copilot;

/// <summary>
/// One sign-in with GitHub's device flow, from the code shown to the account
/// being signed in.
///
/// The IDE never sees a token: GitHub's page hands it to the language
/// server, which keeps it. The user copies <see cref="UserCode"/>, then
/// <see cref="Continue"/> asks the server to open the browser; <see cref="Completion"/>
/// finishes when the server reports the account signed in.
/// </summary>
public sealed class CopilotSignIn : IDisposable
{
    /// <summary>The page where the code is typed.</summary>
    public static Uri DefaultVerificationUri { get; } = new("https://github.com/login/device");

    private readonly CopilotLanguageServer _server;
    private readonly CopilotSignInChallenge _challenge;
    private readonly TimeSpan _timeout;
    private readonly TaskCompletionSource<CopilotAuthStatus> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly CancellationTokenSource _lifetime = new();
    private bool _continued;
    private bool _cancelledByUser;

    internal CopilotSignIn(CopilotLanguageServer server, CopilotSignInChallenge challenge, TimeSpan timeout)
    {
        _server = server;
        _challenge = challenge;
        _timeout = timeout;

        _server.StatusChanged += OnStatusChanged;
    }

    /// <summary>The code to type on GitHub, such as <c>ABCD-EFGH</c>.</summary>
    public string UserCode => _challenge.UserCode;

    /// <summary>Where it is typed.</summary>
    public Uri VerificationUri => DefaultVerificationUri;

    /// <summary>
    /// Completes with the signed-in status; is cancelled by <see cref="Cancel"/>,
    /// faults with <see cref="TimeoutException"/> when the code expires unused,
    /// and with the server's error when GitHub refuses.
    /// </summary>
    public Task<CopilotAuthStatus> Completion => _completion.Task;

    /// <summary>
    /// Asks the server to open the verification page and wait for the user.
    /// Once only: a second call is ignored.
    /// </summary>
    public void Continue()
    {
        if (_continued || _completion.Task.IsCompleted) return;

        _continued = true;
        _lifetime.CancelAfter(_timeout);

        _ = RunAsync();
    }

    /// <summary>Gives the sign-in up.</summary>
    public void Cancel()
    {
        _cancelledByUser = true;
        _lifetime.Cancel();
        _completion.TrySetCanceled();
        _server.StatusChanged -= OnStatusChanged;
    }

    public void Dispose()
    {
        _server.StatusChanged -= OnStatusChanged;
        _lifetime.Dispose();
    }

    private void OnStatusChanged(CopilotAuthStatus status)
    {
        if (!status.IsSignedIn) return;

        _server.StatusChanged -= OnStatusChanged;
        _completion.TrySetResult(status);
    }

    private async Task RunAsync()
    {
        try
        {
            await _server.ExecuteCommandAsync(_challenge.Command, _lifetime.Token).ConfigureAwait(false);

            // The command returns when the user is done in the browser; the account is then asked, in case the
            // announcement of the new status was missed.
            var status = await _server.CheckStatusAsync(_lifetime.Token).ConfigureAwait(false);

            if (status.IsSignedIn) _completion.TrySetResult(status);
            else _completion.TrySetException(new InvalidOperationException(status.Message ?? "Sign-in did not complete."));
        }
        catch (OperationCanceledException) when (_cancelledByUser)
        {
            _completion.TrySetCanceled();
        }
        catch (OperationCanceledException)
        {
            _completion.TrySetException(new TimeoutException("The sign-in code expired."));
        }
        catch (Exception ex) when (ex is JsonRpcException or IOException or ObjectDisposedException)
        {
            _completion.TrySetException(ex);
        }
    }
}
