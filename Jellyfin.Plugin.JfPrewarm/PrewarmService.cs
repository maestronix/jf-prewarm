using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JfPrewarm;

public sealed class PrewarmService : BackgroundService
{
    private const int ReadSize = 1024 * 1024;
    private const int WorkerCount = 100;
    private const int QueueCapacity = 256;

    private static readonly TimeSpan Cooldown = TimeSpan.FromHours(6);
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan QueueSweepInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(60);

    private readonly ISessionManager _sessionManager;
    private readonly PrewarmCandidateResolver _candidateResolver;
    private readonly ILogger<PrewarmService> _logger;
    private readonly Channel<QueuedPrewarmRequest> _queue = Channel.CreateBounded<QueuedPrewarmRequest>(
        new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

    private readonly ConcurrentDictionary<PrewarmRequest, byte> _pending = new();
    private readonly object _queueLock = new();
    private readonly object _stateLock = new();

    public PrewarmService(
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILogger<PrewarmService> logger)
    {
        _sessionManager = sessionManager;
        _candidateResolver = new PrewarmCandidateResolver(libraryManager, userManager, userDataManager);
        _logger = logger;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStart += OnPlaybackProgress;
        _sessionManager.SessionStarted += OnSessionStarted;
        _logger.LogInformation(
            "Episode Prewarm started. Trigger threshold: {Threshold}%. Worker count: {WorkerCount}. Queue capacity: {QueueCapacity}.",
            GetThreshold(),
            WorkerCount,
            QueueCapacity);
        _logger.LogInformation(
            "Global prewarm cooldown: {Cooldown}. Queue lifetime: {QueueLifetime}. Job timeout: {JobTimeout}.",
            Cooldown,
            QueueLifetime,
            JobTimeout);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStart -= OnPlaybackProgress;
        _sessionManager.SessionStarted -= OnSessionStarted;
        _queue.Writer.TryComplete();
        await base.StopAsync(cancellationToken);
    }

    public bool QueueDetailRequest(Guid itemId, Guid? userId)
    {
        return QueueRequest(new PrewarmRequest(PrewarmTriggerSource.ItemDetail, itemId, userId));
    }

    private static int GetThreshold() => Math.Clamp(Plugin.Instance.Configuration.TriggerPercent, 1, 99);

    private void OnSessionStarted(object? sender, SessionEventArgs args)
    {
        try
        {
            var session = args.SessionInfo;
            if (session.UserId == Guid.Empty) return;

            _logger.LogInformation(
                "New session detected for user {UserId}, client {Client}, device {DeviceId}; queueing session-start resolution.",
                session.UserId,
                session.Client,
                session.DeviceId);

            QueueRequest(new PrewarmRequest(PrewarmTriggerSource.SessionStarted, UserId: session.UserId));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not queue prewarm from session-start event.");
        }
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs args)
    {
        try
        {
            if (args.Item is not Episode episode
                || args.PlaybackPositionTicks is not long positionTicks
                || positionTicks <= 0
                || episode.RunTimeTicks is not > 0)
            {
                return;
            }

            var thresholdTicks = episode.RunTimeTicks.Value * (long)GetThreshold() / 100L;
            if (positionTicks < thresholdTicks) return;
            QueueRequest(new PrewarmRequest(PrewarmTriggerSource.PlaybackProgress, episode.Id));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not queue episode prewarm from playback progress.");
        }
    }

    private bool QueueRequest(PrewarmRequest request)
    {
        if (!_pending.TryAdd(request, 0))
        {
            return false;
        }

        var queuedRequest = new QueuedPrewarmRequest(request, DateTime.UtcNow);
        bool written;
        lock (_queueLock)
        {
            written = _queue.Writer.TryWrite(queuedRequest);
        }

        if (!written)
        {
            _pending.TryRemove(request, out _);
            return false;
        }

        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = Enumerable.Range(1, WorkerCount)
            .Select(workerId => RunWorkerAsync(workerId, stoppingToken));
        var queueExpiry = ExpireQueuedRequestsAsync(stoppingToken);

        await Task.WhenAll(workers.Append(queueExpiry)).ConfigureAwait(false);
    }

    private async Task RunWorkerAsync(int workerId, CancellationToken stoppingToken)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                QueuedPrewarmRequest queuedRequest;
                lock (_queueLock)
                {
                    if (!_queue.Reader.TryRead(out queuedRequest!))
                    {
                        continue;
                    }
                }

                var request = queuedRequest.Request;

                try
                {
                    var queueAge = DateTime.UtcNow - queuedRequest.EnqueuedUtc;
                    if (queueAge > QueueLifetime)
                    {
                        _logger.LogInformation(
                            "Discarding expired {TriggerSource} request for item {ItemId}, user {UserId}; it waited {QueueAge} (limit {QueueLifetime}). Worker {WorkerId}.",
                            request.Source,
                            request.ItemId,
                            request.UserId,
                            queueAge,
                            QueueLifetime,
                            workerId);
                        continue;
                    }

                    using var jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    jobCancellation.CancelAfter(JobTimeout);

                    _logger.LogDebug(
                        "Worker {WorkerId} started {TriggerSource} request for item {ItemId}, user {UserId} after {QueueAge} in queue.",
                        workerId,
                        request.Source,
                        request.ItemId,
                        request.UserId,
                        queueAge);

                    await ProcessRequestAsync(request, jobCancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    RecordTimeout(request, workerId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Unhandled prewarm worker {WorkerId} error for {TriggerSource} request {ItemId}.",
                        workerId,
                        request.Source,
                        request.ItemId);
                }
                finally
                {
                    _pending.TryRemove(request, out _);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task ExpireQueuedRequestsAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(QueueSweepInterval, stoppingToken).ConfigureAwait(false);

                var retained = new List<QueuedPrewarmRequest>();
                var expired = new List<QueuedPrewarmRequest>();

                lock (_queueLock)
                {
                    while (_queue.Reader.TryRead(out var queuedRequest))
                    {
                        if (DateTime.UtcNow - queuedRequest.EnqueuedUtc > QueueLifetime)
                        {
                            expired.Add(queuedRequest);
                        }
                        else
                        {
                            retained.Add(queuedRequest);
                        }
                    }

                    foreach (var queuedRequest in retained)
                    {
                        if (!_queue.Writer.TryWrite(queuedRequest))
                        {
                            expired.Add(queuedRequest);
                        }
                    }
                }

                foreach (var queuedRequest in expired)
                {
                    _pending.TryRemove(queuedRequest.Request, out _);
                    _logger.LogInformation(
                        "Discarding expired {TriggerSource} request for item {ItemId}, user {UserId}; queue lifetime is {QueueLifetime}.",
                        queuedRequest.Request.Source,
                        queuedRequest.Request.ItemId,
                        queuedRequest.Request.UserId,
                        QueueLifetime);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private void RecordTimeout(PrewarmRequest request, int workerId)
    {
        lock (_stateLock)
        {
            var config = Plugin.Instance.Configuration;
            config.FailedPreloads++;
            config.LastResult = $"Timed out resolving or preloading {request.ItemId?.ToString() ?? request.Source.ToString()}.";
            Plugin.Instance.SaveConfiguration();
        }

        _logger.LogWarning(
            "Prewarm {TriggerSource} request for item {ItemId}, user {UserId} exceeded the {JobTimeout} job timeout on worker {WorkerId}. A synchronous Jellyfin resolver call cannot be forcibly interrupted; the worker is released only if that call returns.",
            request.Source,
            request.ItemId,
            request.UserId,
            JobTimeout,
            workerId);
    }

    private async Task ProcessRequestAsync(PrewarmRequest request, CancellationToken cancellationToken)
    {
        var resolverStopwatch = Stopwatch.StartNew();
        _logger.LogDebug(
            "Starting candidate resolution for {TriggerSource} request, item {ItemId}, user {UserId}.",
            request.Source,
            request.ItemId,
            request.UserId);

        PrewarmCandidate? candidate;
        try
        {
            candidate = _candidateResolver.Resolve(request);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Candidate resolution failed for {TriggerSource} trigger and user {UserId} after {ResolverDuration}.",
                request.Source,
                request.UserId,
                resolverStopwatch.Elapsed);
            throw;
        }

        resolverStopwatch.Stop();
        _logger.LogDebug(
            "Candidate resolution completed for {TriggerSource} request in {ResolverDuration}.",
            request.Source,
            resolverStopwatch.Elapsed);

        cancellationToken.ThrowIfCancellationRequested();

        if (candidate is null)
        {
            if (request.Source == PrewarmTriggerSource.SessionStarted)
            {
                _logger.LogInformation(
                    "No eligible session-start candidate found for user {UserId}.",
                    request.UserId);
            }
            else if (request.Source == PrewarmTriggerSource.ItemDetail)
            {
                _logger.LogInformation(
                    "ItemDetail request for item {ItemId} and user {UserId} produced no eligible preload candidate.",
                    request.ItemId,
                    request.UserId);
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(candidate.Item.Path))
        {
            if (request.Source == PrewarmTriggerSource.ItemDetail)
            {
                _logger.LogInformation(
                    "ItemDetail candidate {ItemName} ({ItemId}) has no local file path; skipping preload.",
                    Describe(candidate.Item),
                    candidate.Item.Id);
            }

            return;
        }

        var targetItem = candidate.Item;
        var itemKey = targetItem.Id.ToString("N");
        var now = DateTime.UtcNow;

        _logger.LogInformation(
            "Resolved {TriggerSource} candidate {ItemName} ({ItemId}) for user {UserId}.",
            request.Source,
            Describe(targetItem),
            targetItem.Id,
            request.UserId);

        lock (_stateLock)
        {
            var config = Plugin.Instance.Configuration;
            config.LastPreloads ??= [];
            config.LastPreloads.RemoveAll(entry => now - entry.LastPreloadUtc >= Cooldown);

            var previousPreload = config.LastPreloads.FirstOrDefault(
                entry => string.Equals(entry.EpisodeId, itemKey, StringComparison.OrdinalIgnoreCase));

            if (previousPreload is not null && now - previousPreload.LastPreloadUtc < Cooldown)
            {
                _logger.LogInformation(
                    "Skipping {ItemName}: target is still in the global {Cooldown} cooldown.",
                    Describe(targetItem),
                    Cooldown);
                return;
            }

            config.PreloadAttempts++;
            config.LastAttemptUtc = now;
            config.LastResult = $"Reading {Describe(targetItem)}";
            Plugin.Instance.SaveConfiguration();
        }

        try
        {
            var bytesRead = await ReadFirstMiBAsync(targetItem.Path, cancellationToken).ConfigureAwait(false);
            if (bytesRead <= 0) throw new IOException("The target media item returned no readable bytes.");

            lock (_stateLock)
            {
                var config = Plugin.Instance.Configuration;
                config.LastPreloads ??= [];
                var existingEntry = config.LastPreloads.FirstOrDefault(
                    entry => string.Equals(entry.EpisodeId, itemKey, StringComparison.OrdinalIgnoreCase));

                if (existingEntry is null)
                {
                    config.LastPreloads.Add(new PreloadCooldownEntry { EpisodeId = itemKey, LastPreloadUtc = DateTime.UtcNow });
                }
                else
                {
                    existingEntry.LastPreloadUtc = DateTime.UtcNow;
                }

                config.SuccessfulPreloads++;
                config.BytesRead += bytesRead;
                config.LastResult = $"Preloaded {Describe(targetItem)} ({bytesRead:N0} bytes).";
                Plugin.Instance.SaveConfiguration();
            }

            _logger.LogInformation(
                "Preloaded {ItemName} ({BytesRead} bytes) from {TriggerSource} trigger.",
                Describe(targetItem),
                bytesRead,
                candidate.Source);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_stateLock)
            {
                var config = Plugin.Instance.Configuration;
                config.FailedPreloads++;
                config.LastResult = $"Failed {Describe(targetItem)}: {ex.Message}";
                Plugin.Instance.SaveConfiguration();
            }

            _logger.LogWarning(ex, "Preload failed for {ItemName} at {Path}.", Describe(targetItem), targetItem.Path);
        }
    }

    private static string Describe(BaseItem item)
    {
        if (item is Episode episode)
        {
            var season = episode.ParentIndexNumber?.ToString("D2") ?? "??";
            var number = episode.IndexNumber?.ToString("D2") ?? "??";
            return $"{episode.SeriesName} S{season}E{number} - {episode.Name}";
        }

        return item.Name;
    }

    private static async Task<int> ReadFirstMiBAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var buffer = new byte[ReadSize];
        var totalRead = 0;

        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            totalRead += read;
        }

        return totalRead;
    }

    private sealed record QueuedPrewarmRequest(PrewarmRequest Request, DateTime EnqueuedUtc);
}
