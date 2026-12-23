using Microsoft.AspNetCore.Components;
using SonglistSpinner.Core.Settings;
using SonglistSpinner.Core.StreamerSongList;
using SonglistSpinner.Services;

namespace SonglistSpinner.Components.Pages;

public partial class Setup
{
    private readonly CancellationTokenSource _lifetimeCts = new();
    private VerificationState _apiState;
    private string _apiMessage = "Not checked yet";
    private bool _busy;
    private bool _canContinueWithWarnings;
    private string _clientId = "";
    private string? _completionMessage;
    private StreamerSongListCredential? _existingCredential;
    private StreamerSongListCredentialKind _credentialKind = StreamerSongListCredentialKind.Streamer;
    private string? _error;
    private VerificationState _eventsState;
    private string _eventsMessage = "Not checked yet";
    private string _fallbackPlatform = StreamerSongListPlatformNames.Default;
    private bool _hasExistingCredential;
    private ElementReference _stepHeading;
    private bool _focusStepHeading;
    private int _historyCount;
    private StreamerSongListChannel? _matchedChannel;
    private VerificationState _overlayState;
    private string _overlayMessage = "Not checked yet";
    private int _queueCount;
    private StreamerSongListStreamer? _resolvedStreamer;
    private SettingsDto _settings = new();
    private int _step = 1;
    private string _streamerReference = "";
    private string _token = "";

    protected override async Task OnInitializedAsync()
    {
        _settings = LocalSettings.LoadSettings();
        _streamerReference = _settings.DefaultStreamerName;
        _fallbackPlatform = _settings.StreamerPlatform;

        try
        {
            _existingCredential = await CredentialStore.GetCredentialAsync(_lifetimeCts.Token);
            if (_existingCredential is not null)
            {
                _hasExistingCredential = true;
                _credentialKind = _existingCredential.Kind;
                _clientId = _existingCredential.ClientId ?? "";
            }
        }
        catch (Exception ex)
        {
            _error = $"Windows secure storage could not be read: {ex.Message}";
        }
    }

    private void ContinueToChannel()
    {
        _error = null;
        if (!_hasExistingCredential && string.IsNullOrWhiteSpace(_token))
        {
            _error = "Paste a StreamerSongList access token to continue.";
            return;
        }

        MoveToStep(2);
    }

    private void BackToAccess()
    {
        if (_busy) return;
        _error = null;
        MoveToStep(1);
    }

    private async Task VerifyConnectionAsync()
    {
        if (_busy) return;
        _error = null;
        _completionMessage = null;
        _canContinueWithWarnings = false;

        if (!StreamerSongListReferenceParser.TryParse(
                _streamerReference,
                _fallbackPlatform,
                out var channel,
                out var parseError))
        {
            _error = parseError;
            return;
        }

        var candidateCredential = CredentialDraft.ToCredential(_credentialKind, _token, _clientId, _existingCredential);
        if (candidateCredential is null)
        {
            _error = "A StreamerSongList access token is required.";
            return;
        }

        _busy = true;
        _matchedChannel = channel;
        _apiState = VerificationState.Running;
        _apiMessage = "Authenticating and loading the channel...";
        _eventsState = VerificationState.NotRun;
        _eventsMessage = "Waiting for the API check";
        _overlayState = VerificationState.NotRun;
        _overlayMessage = "Waiting for the API check";
        await InvokeAsync(StateHasChanged);

        var credentialWasReplaced = !Equals(candidateCredential, _existingCredential);
        StreamerSongListStreamer resolvedStreamer;
        try
        {
            resolvedStreamer = await CredentialTest.RunAsync(
                _existingCredential,
                candidateCredential,
                async cancellationToken =>
                {
                    if (credentialWasReplaced)
                        await CredentialStore.SaveCredentialAsync(candidateCredential, cancellationToken);

                    _resolvedStreamer = await SongListClient.ResolveStreamerAsync(channel, cancellationToken);
                    var fetched = await SongListClient.FetchQueueAndHistoryAsync(
                        channel,
                        _settings.PlayHistoryPeriod,
                        cancellationToken);
                    _queueCount = fetched.Queue.Items.Length;
                    _historyCount = fetched.PlayedSongs.Length;

                    _settings.DefaultStreamerName = channel.Name;
                    _settings.StreamerPlatform = channel.Platform;
                    LocalSettings.SaveSettings(_settings);
                    return _resolvedStreamer;
                },
                _lifetimeCts.Token);
            _existingCredential = candidateCredential;
            _hasExistingCredential = true;
            _token = "";
            _apiState = VerificationState.Passed;
            _apiMessage = $"Connected to channel #{resolvedStreamer.Id} with {_queueCount} queued song(s).";
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (ApiCredentialTestFailedException ex)
        {
            _apiState = VerificationState.Failed;
            _apiMessage = "Connection failed";
            _error = ex.Message + (ex.RestoreFailureDescription is { } restoreFailure ? " " + restoreFailure : null);
            _busy = false;
            return;
        }

        // The verified channel is now the saved default, so a different one loaded earlier must not stay active.
        await StreamerSession.ChooseDefaultChannelAsync(SettingsDtoConverter.ToSpinnerConfig(_settings));

        // Leaving Setup disposes the page and its cancellation source, which the remaining checks would then
        // read, so each one runs only while the page is still shown.
        await InvokeAsync(StateHasChanged);
        if (_lifetimeCts.IsCancellationRequested) return;
        await VerifyRealtimeAsync(resolvedStreamer.Id);
        if (_lifetimeCts.IsCancellationRequested) return;
        await InvokeAsync(StateHasChanged);
        await VerifyOverlayAsync();
        if (_lifetimeCts.IsCancellationRequested) return;

        _busy = false;
        if (_eventsState == VerificationState.Passed && _overlayState == VerificationState.Passed)
        {
            MoveToStep(3);
        }
        else
        {
            _canContinueWithWarnings = true;
            _error = "The channel is connected, but one supporting service could not be verified.";
        }
    }

    private async Task VerifyRealtimeAsync(StreamerId streamerId)
    {
        _eventsState = VerificationState.Running;
        _eventsMessage = "Connecting to StreamerSongList events...";
        await InvokeAsync(StateHasChanged);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        string? lastError = null;
        try
        {
            await foreach (var notification in EventSource.SubscribeAsync(streamerId, timeout.Token))
            {
                if (notification.Kind == StreamerSongListEventKind.Connected)
                {
                    _eventsState = VerificationState.Passed;
                    _eventsMessage = "Realtime queue and history updates are available.";
                    return;
                }

                if (notification.Kind == StreamerSongListEventKind.Reconnecting)
                    lastError = notification.Error;
            }
        }
        catch (OperationCanceledException) when (!_lifetimeCts.IsCancellationRequested)
        {
            lastError ??= "The realtime connection timed out.";
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
        }

        _eventsState = VerificationState.Failed;
        _eventsMessage = lastError ?? "Realtime events could not be verified.";
    }

    private async Task VerifyOverlayAsync()
    {
        _overlayState = VerificationState.Running;
        _overlayMessage = "Checking the local overlay server...";
        await InvokeAsync(StateHasChanged);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var http = HttpClientFactory.CreateClient();
            using var response = await http.GetAsync(
                OverlayServer.OverlayUrl,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
            response.EnsureSuccessStatusCode();
            _overlayState = VerificationState.Passed;
            _overlayMessage = $"Overlay available at {OverlayServer.OverlayUrl}.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_lifetimeCts.IsCancellationRequested)
        {
            _overlayState = VerificationState.Failed;
            _overlayMessage = $"Overlay check failed: {ex.Message}";
        }
    }


    private void ContinueWithWarnings()
    {
        if (_apiState == VerificationState.Passed) MoveToStep(3);
    }

    private async Task CopyOverlayUrlAsync()
    {
        await Clipboard.SetTextAsync(OverlayServer.OverlayUrl);
        _completionMessage = "Overlay URL copied to the clipboard.";
    }

    private async Task OpenOverlayAsync()
    {
        try
        {
            await Launcher.OpenAsync(new Uri(OverlayServer.OverlayUrl));
            _completionMessage = "Overlay preview opened in your browser.";
        }
        catch (Exception ex)
        {
            _completionMessage = $"The overlay preview could not be opened: {ex.Message}";
        }
    }

    private void FinishSetup()
    {
        Navigation.NavigateTo("/dashboard");
    }

    private string StepClass(int step) => step == _step ? "active" : step < _step ? "complete" : "";

    private string? StepAriaCurrent(int step) => step == _step ? "step" : null;

    private void MoveToStep(int step)
    {
        _step = step;
        _focusStepHeading = true;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_focusStepHeading) return;

        _focusStepHeading = false;
        await _stepHeading.FocusAsync(preventScroll: true);
    }

    private static string CheckClass(VerificationState state) => $"ss-setup-check {state.ToString().ToLowerInvariant()}";

    private static string CheckIcon(VerificationState state) => state switch
    {
        VerificationState.Running => "…",
        VerificationState.Passed => "✓",
        VerificationState.Failed => "!",
        _ => "○"
    };

    private static string PlatformLabel(string platform) => SettingsOptions.GetPlatformLabel(platform);

    public void Dispose()
    {
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        GC.SuppressFinalize(this);
    }

    private enum VerificationState
    {
        NotRun,
        Running,
        Passed,
        Failed
    }
}
