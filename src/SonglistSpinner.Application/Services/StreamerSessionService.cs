using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SonglistSpinner.Core.Settings;
using SonglistSpinner.Core.StreamerSongList;

namespace SonglistSpinner.Services;

/// <summary>
/// Owns the active StreamerSongList channel independently of the currently rendered page.
/// This keeps the local overlay synchronized while the user visits Settings or Setup.
/// </summary>
public sealed class StreamerSessionService : IAsyncDisposable
{
    private static readonly TimeSpan InitialRefreshRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRefreshRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>Events often arrive in bursts, so a refresh waits this long and then covers the whole burst.</summary>
    private static readonly TimeSpan RefreshDebounceDelay = TimeSpan.FromMilliseconds(300);

    private readonly IStreamerSongListClient _songListClient;
    private readonly IStreamerSongListEventSource _eventSource;
    private readonly OverlayStateService _overlayService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StreamerSessionService> _logger;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    // A start or clear waits here while another stops the previous subscription, so a later request cannot be
    // overwritten by an earlier one that finishes afterwards.
    private readonly SemaphoreSlim _channelChangeGate = new(1, 1);
    private readonly object _stateGate = new();

    private CancellationTokenSource? _subscriptionCts;
    private Task? _subscriptionTask;
    private Task? _refreshTask;
    private Channel<RefreshUrgency>? _refreshSignals;
    private StreamerSessionSnapshot _snapshot = StreamerSessionSnapshot.Empty;
    private bool _refreshSuspended;

    // Set and read only while holding _channelChangeGate.
    private bool _disposed;

    // Disposing twice is harmless: only the first call does anything.
    private int _disposeStarted;

    public StreamerSessionService(
        IStreamerSongListClient songListClient,
        IStreamerSongListEventSource eventSource,
        OverlayStateService overlayService,
        TimeProvider? timeProvider = null,
        ILogger<StreamerSessionService>? logger = null)
    {
        _songListClient = songListClient;
        _eventSource = eventSource;
        _overlayService = overlayService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<StreamerSessionService>.Instance;
    }

    public event EventHandler<StreamerSessionChange>? Changed;

    public StreamerSessionSnapshot GetSnapshot()
    {
        lock (_stateGate)
            return _snapshot;
    }

    /// <summary>
    /// Replaces the loaded channel and starts its realtime subscription.
    /// <paramref name="cancellationToken"/> is honoured only before the previous subscription is stopped: a
    /// start that has stopped it always finishes, so the session never shows a channel nothing is subscribed to.
    /// Starts and clears take effect one at a time, in the order they were requested.
    /// </summary>
    public async Task StartAsync(
        int streamerId,
        string streamer,
        SpinnerConfig config,
        IReadOnlyCollection<SpinnerQueueItem> availableSongs,
        IReadOnlyCollection<PlayHistoryItem> playedSongs,
        SpinnerQueueItem? nowPlaying,
        CancellationToken cancellationToken = default)
    {
        await _channelChangeGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopSubscriptionAsync();
            StartSubscription(streamerId, streamer, config, availableSongs, playedSongs, nowPlaying);
        }
        finally
        {
            _channelChangeGate.Release();
        }
    }

    private void StartSubscription(
        int streamerId,
        string streamer,
        SpinnerConfig config,
        IReadOnlyCollection<SpinnerQueueItem> availableSongs,
        IReadOnlyCollection<PlayHistoryItem> playedSongs,
        SpinnerQueueItem? nowPlaying)
    {
        lock (_stateGate)
        {
            _snapshot = new StreamerSessionSnapshot(
                streamerId,
                streamer,
                config,
                availableSongs.ToArray(),
                playedSongs.ToArray(),
                nowPlaying,
                StreamerSessionHealth.Healthy,
                DescribeSynchronizedNow(),
                StreamerSessionHealth.Checking,
                $"Connecting to realtime updates for {streamer}.");
        }

        _overlayService.UpdateState(
            config,
            availableSongs.ToList(),
            playedSongs.ToArray(),
            nowPlaying,
            streamer);
        RaiseChanged();

        _subscriptionCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        // Unbounded, so a burst of routine signals cannot push out one that should end a retry delay. The
        // refresh loop empties it before every fetch.
        _refreshSignals = Channel.CreateUnbounded<RefreshUrgency>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        var subscriptionToken = _subscriptionCts.Token;
        _subscriptionTask = RunEventsAsync(streamerId, _refreshSignals.Writer, subscriptionToken);
        _refreshTask = RunRefreshesAsync(streamer, _refreshSignals.Reader, subscriptionToken);
    }

    /// <summary>
    /// Fetches the queue and history for <paramref name="expectedStreamer"/> and publishes them.
    /// Returns <see langword="null"/> without publishing when another channel is loaded, or when
    /// refresh is suspended before the fetch starts or before its result is committed, so a refresh
    /// never replaces the songs under an active spin.
    /// </summary>
    public async Task<StreamerSessionSnapshot?> RefreshAsync(
        string expectedStreamer,
        CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            StreamerSessionSnapshot before;
            lock (_stateGate)
            {
                if (_refreshSuspended) return null;
                before = _snapshot;
            }

            if (!StringComparer.Ordinal.Equals(before.Streamer, expectedStreamer)) return null;

            try
            {
                var channel = new StreamerSongListChannel(expectedStreamer, before.Config.Streamer.Platform);
                var fetched = await _songListClient.FetchQueueAndHistoryAsync(
                    channel,
                    before.Config.PlayHistory.Period,
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                StreamerSessionSnapshot updated;
                lock (_stateGate)
                {
                    if (_refreshSuspended ||
                        _snapshot.StreamerId != before.StreamerId ||
                        _snapshot.Config.Streamer.Platform != before.Config.Streamer.Platform ||
                        !StringComparer.Ordinal.Equals(_snapshot.Streamer, expectedStreamer))
                        return null;

                    // Filter with the config as it is now: the settings may have changed during the fetch.
                    var latestConfig = _snapshot.Config;
                    updated = _snapshot with
                    {
                        Config = latestConfig,
                        AvailableSongs = fetched.AvailableSongs(latestConfig).ToArray(),
                        PlayedSongs = fetched.PlayedSongs,
                        NowPlaying = fetched.Queue.Playing,
                        ApiHealth = StreamerSessionHealth.Healthy,
                        ApiHealthDetail = DescribeSynchronizedNow()
                    };
                    _snapshot = updated;
                }

                _overlayService.UpdateState(
                    updated.Config,
                    updated.AvailableSongs.ToList(),
                    updated.PlayedSongs,
                    updated.NowPlaying,
                    updated.Streamer);
                RaiseChanged();
                return updated;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                UpdateApiHealth(StreamerSessionHealth.Failed, ex.Message, "Realtime refresh failed.");
                throw;
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public void UpdateSnapshot(
        SpinnerConfig config,
        IReadOnlyCollection<SpinnerQueueItem> availableSongs,
        IReadOnlyCollection<PlayHistoryItem> playedSongs,
        SpinnerQueueItem? nowPlaying)
    {
        StreamerSessionSnapshot updated;
        lock (_stateGate)
        {
            updated = _snapshot with
            {
                Config = config,
                AvailableSongs = availableSongs.ToArray(),
                PlayedSongs = playedSongs.ToArray(),
                NowPlaying = nowPlaying,
                ApiHealth = StreamerSessionHealth.Healthy,
                ApiHealthDetail = DescribeSynchronizedNow()
            };
            _snapshot = updated;
        }

        _overlayService.UpdateState(
            config,
            availableSongs.ToList(),
            playedSongs.ToArray(),
            nowPlaying,
            updated.Streamer);
        RaiseChanged();
    }

    /// <summary>
    /// Applies saved settings to the session. A channel loaded by hand stays loaded unless the platform or the
    /// default channel changed.
    /// </summary>
    public Task UpdateConfigAsync(SpinnerConfig config) => ApplyConfigAsync(config, defaultWasChosen: false);

    /// <summary>
    /// Applies settings whose default channel the user has just chosen, so any other loaded channel is unloaded
    /// even when that default was already the saved one.
    /// </summary>
    public Task ChooseDefaultChannelAsync(SpinnerConfig config) => ApplyConfigAsync(config, defaultWasChosen: true);

    private async Task ApplyConfigAsync(SpinnerConfig config, bool defaultWasChosen)
    {
        await _channelChangeGate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var current = GetSnapshot();
            var previous = current.Config.Streamer;
            var next = config.Streamer;
            var defaultName = next.DefaultName.Trim();
            var defaultChanged = !StringComparer.OrdinalIgnoreCase.Equals(defaultName, previous.DefaultName.Trim());
            var defaultReplacesChannel = defaultName.Length > 0 &&
                                         (defaultWasChosen || defaultChanged) &&
                                         !StringComparer.OrdinalIgnoreCase.Equals(defaultName, current.Streamer);

            // A resolved id and subscription belong to one platform. Leave the Dashboard to load
            // the new default, or prompt for a channel if no default is configured.
            if (current.HasChannel && (previous.Platform != next.Platform || defaultReplacesChannel))
            {
                await ClearChannelAsync(config);
                return;
            }

            lock (_stateGate)
                _snapshot = _snapshot with { Config = config };

            _overlayService.UpdateConfig(config);
            RaiseChanged();
            if (current.HasChannel)
                _refreshSignals?.Writer.TryWrite(RefreshUrgency.Immediate);
        }
        finally
        {
            _channelChangeGate.Release();
        }
    }

    /// <summary>
    /// Suspends refreshes while a spin owns the wheel. A refresh skipped or discarded while suspended
    /// is requested again on resume. <see cref="UpdateSnapshot"/> still publishes while suspended.
    /// </summary>
    public void SetRefreshSuspended(bool suspended)
    {
        lock (_stateGate)
            _refreshSuspended = suspended;

        if (!suspended)
            _refreshSignals?.Writer.TryWrite(RefreshUrgency.Immediate);
    }

    public async Task ClearAsync(SpinnerConfig config)
    {
        await _channelChangeGate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await ClearChannelAsync(config);
        }
        finally
        {
            _channelChangeGate.Release();
        }
    }

    private async Task ClearChannelAsync(SpinnerConfig config)
    {
        await StopSubscriptionAsync();
        lock (_stateGate)
        {
            _refreshSuspended = false;
            _snapshot = StreamerSessionSnapshot.Empty with { Config = config };
        }

        _overlayService.UpdateState(config, [], [], null, "");
        RaiseChanged();
    }

    private async Task RunEventsAsync(
        int streamerId,
        ChannelWriter<RefreshUrgency> refreshSignals,
        CancellationToken cancellationToken)
    {
        var wasDisconnected = false;
        try
        {
            await foreach (var notification in _eventSource.SubscribeAsync(new StreamerId(streamerId), cancellationToken))
            {
                if (notification.Kind == StreamerSongListEventKind.Connected)
                {
                    // Health first: the refresh this signals publishes a snapshot, which must already say Healthy.
                    UpdateRealtimeHealth(
                        StreamerSessionHealth.Healthy,
                        "Receiving live queue and history events.",
                        wasDisconnected ? "Realtime updates reconnected." : null);
                    refreshSignals.TryWrite(RefreshUrgency.Immediate);
                    wasDisconnected = false;
                    continue;
                }

                if (notification.Kind is StreamerSongListEventKind.QueueChanged or
                    StreamerSongListEventKind.PlayHistoryChanged)
                {
                    refreshSignals.TryWrite(RefreshUrgency.Routine);
                    continue;
                }

                if (notification.Kind == StreamerSongListEventKind.Reconnecting)
                {
                    wasDisconnected = true;
                    UpdateRealtimeHealth(
                        StreamerSessionHealth.Degraded,
                        notification.Error ?? "The event connection was interrupted and is reconnecting.",
                        "Realtime updates disconnected; reconnecting...");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            UpdateRealtimeHealth(
                StreamerSessionHealth.Failed,
                ex.Message,
                $"Realtime updates stopped: {ex.Message}");
            _logger.LogError(ex, "Realtime updates for streamer {StreamerId} stopped", streamerId);
        }
        // Only StopSubscriptionAsync completes the channel. Spins and settings can still request refreshes.
    }

    private async Task RunRefreshesAsync(
        string streamer,
        ChannelReader<RefreshUrgency> refreshSignals,
        CancellationToken cancellationToken)
    {
        try
        {
            while (await refreshSignals.WaitToReadAsync(cancellationToken))
            {
                await Task.Delay(RefreshDebounceDelay, _timeProvider, cancellationToken);
                DiscardSignals(refreshSignals);
                await RefreshUntilSucceededAsync(streamer, refreshSignals, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            UpdateApiHealth(StreamerSessionHealth.Failed, ex.Message, $"Realtime refresh failed: {ex.Message}");
            _logger.LogError(ex, "Realtime refreshes for {Streamer} stopped", streamer);
        }
    }

    /// <summary>
    /// Retries a failed realtime refresh with exponential backoff instead of waiting for the next
    /// event, which may never come. Stops retrying while refresh is suspended, because resuming
    /// requests a fresh refresh. An immediate signal ends the current delay and restarts the backoff.
    /// </summary>
    private async Task RefreshUntilSucceededAsync(
        string streamer,
        ChannelReader<RefreshUrgency> refreshSignals,
        CancellationToken cancellationToken)
    {
        var retryDelay = InitialRefreshRetryDelay;
        var failed = false;
        while (!IsRefreshSuspended())
        {
            try
            {
                await RefreshAsync(streamer, cancellationToken);
                if (failed)
                {
                    _logger.LogInformation("Realtime refresh for {Streamer} recovered", streamer);
                    RaiseChanged("Realtime refresh recovered.");
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Retries never give up, so the first failure is the degradation worth a warning and the
                // attempts after it are retry detail.
                _logger.Log(
                    failed ? LogLevel.Debug : LogLevel.Warning,
                    ex,
                    "Realtime refresh for {Streamer} failed; retrying in {RetryDelay}",
                    streamer,
                    retryDelay);
                failed = true;
            }

            if (await WaitForImmediateSignalAsync(refreshSignals, retryDelay, cancellationToken))
            {
                await Task.Delay(RefreshDebounceDelay, _timeProvider, cancellationToken);
                retryDelay = InitialRefreshRetryDelay;
            }
            else
            {
                retryDelay = retryDelay * 2 < MaxRefreshRetryDelay ? retryDelay * 2 : MaxRefreshRetryDelay;
            }

            // The retry fetches the latest state, so signals that arrived while waiting are already covered.
            DiscardSignals(refreshSignals);
        }
    }

    /// <summary>
    /// Waits for <paramref name="retryDelay"/>, or until an immediate signal arrives. Routine signals are
    /// consumed without ending the wait, so a busy queue cannot defeat the backoff.
    /// </summary>
    /// <returns><see langword="true"/> when an immediate signal ended the wait.</returns>
    private async Task<bool> WaitForImmediateSignalAsync(
        ChannelReader<RefreshUrgency> refreshSignals,
        TimeSpan retryDelay,
        CancellationToken cancellationToken)
    {
        using var delayCts = new CancellationTokenSource(retryDelay, _timeProvider);
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, delayCts.Token);
        try
        {
            await foreach (var urgency in refreshSignals.ReadAllAsync(waitCts.Token))
            {
                if (urgency == RefreshUrgency.Immediate) return true;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return false;
    }

    private static void DiscardSignals(ChannelReader<RefreshUrgency> refreshSignals)
    {
        while (refreshSignals.TryRead(out _))
        {
        }
    }

    private string DescribeSynchronizedNow() =>
        $"Queue and history last synchronized at {_timeProvider.GetLocalNow():t}.";

    private bool IsRefreshSuspended()
    {
        lock (_stateGate)
            return _refreshSuspended;
    }

    private void UpdateApiHealth(StreamerSessionHealth health, string detail, string? announcement)
    {
        lock (_stateGate)
            _snapshot = _snapshot with { ApiHealth = health, ApiHealthDetail = detail };
        RaiseChanged(announcement);
    }

    private void UpdateRealtimeHealth(StreamerSessionHealth health, string detail, string? announcement)
    {
        lock (_stateGate)
            _snapshot = _snapshot with { RealtimeHealth = health, RealtimeHealthDetail = detail };
        RaiseChanged(announcement);
    }

    private void RaiseChanged(string? announcement = null)
    {
        var handlers = Changed;
        if (handlers is null) return;

        var args = new StreamerSessionChange(GetSnapshot(), announcement);
        foreach (EventHandler<StreamerSessionChange> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A streamer session observer failed");
            }
        }
    }

    private async Task StopSubscriptionAsync()
    {
        var cancellationSource = _subscriptionCts;
        var subscriptionTask = _subscriptionTask;
        var refreshTask = _refreshTask;
        var refreshSignals = _refreshSignals;

        _subscriptionCts = null;
        _subscriptionTask = null;
        _refreshTask = null;
        _refreshSignals = null;

        cancellationSource?.Cancel();
        refreshSignals?.Writer.TryComplete();
        var tasks = new[] { subscriptionTask, refreshTask }.Where(task => task is not null).Cast<Task>().ToArray();
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException)
            {
            }
        }

        cancellationSource?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;

        _lifetimeCts.Cancel();
        await _channelChangeGate.WaitAsync();
        try
        {
            _disposed = true;
            await StopSubscriptionAsync();
        }
        finally
        {
            _channelChangeGate.Release();
        }

        // The channel-change gate is deliberately left undisposed: a start or clear already waiting on it
        // must still be able to take it, see that the session is disposed, and release it for the next one.
        _refreshGate.Dispose();
        _lifetimeCts.Dispose();
        GC.SuppressFinalize(this);
    }

    private enum RefreshUrgency
    {
        /// <summary>A queue or history event. A pending retry covers it.</summary>
        Routine,

        /// <summary>A finished spin, a settings change or a new connection: a pending retry must not delay it.</summary>
        Immediate
    }
}

public sealed record StreamerSessionSnapshot(
    int StreamerId,
    string Streamer,
    SpinnerConfig Config,
    SpinnerQueueItem[] AvailableSongs,
    PlayHistoryItem[] PlayedSongs,
    SpinnerQueueItem? NowPlaying,
    StreamerSessionHealth ApiHealth,
    string ApiHealthDetail,
    StreamerSessionHealth RealtimeHealth,
    string RealtimeHealthDetail)
{
    public bool HasChannel => StreamerId > 0 && !string.IsNullOrWhiteSpace(Streamer);

    public LoadedChannel? Channel => HasChannel ? new LoadedChannel(new StreamerId(StreamerId), Streamer) : null;

    public static StreamerSessionSnapshot Empty { get; } = new(
        0,
        "",
        new SpinnerConfig(),
        [],
        [],
        null,
        StreamerSessionHealth.Unknown,
        "Waiting for a channel to be loaded.",
        StreamerSessionHealth.Unknown,
        "Waiting for a channel to be loaded.");
}

public sealed record StreamerSessionChange(
    StreamerSessionSnapshot Snapshot,
    string? Announcement);

public enum StreamerSessionHealth
{
    Unknown,
    Checking,
    Healthy,
    Degraded,
    Failed
}
