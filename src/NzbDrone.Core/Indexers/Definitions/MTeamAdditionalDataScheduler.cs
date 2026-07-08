using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Indexers.Definitions;

public interface IMTeamAdditionalDataScheduler
{
    MTeamAdditionalDataHandleResult Request(MTeamAdditionalDataRequest request);
    MTeamAdditionalDataHandleResult GetStatus(string handleId);
    void Cancel(string handleId);
}

public class MTeamAdditionalDataScheduler : IMTeamAdditionalDataScheduler
{
    private static readonly TimeSpan HandleLease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan EndpointInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan EndpointCooldown = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(1);

    private readonly object _lock = new();
    private readonly Dictionary<string, MTeamAdditionalDataTask> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MTeamAdditionalDataHandle> _handles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<MTeamAdditionalDataQueueKind, LinkedList<MTeamAdditionalDataTask>> _queues = new();
    private readonly Dictionary<MTeamAdditionalDataEndpoint, MTeamEndpointState> _endpoints = new();
    private readonly Logger _logger;
    private bool _started;

    public MTeamAdditionalDataScheduler(Logger logger)
    {
        _logger = logger;
        _queues[MTeamAdditionalDataQueueKind.MediaInfo] = new LinkedList<MTeamAdditionalDataTask>();
        _queues[MTeamAdditionalDataQueueKind.Detail] = new LinkedList<MTeamAdditionalDataTask>();
        _queues[MTeamAdditionalDataQueueKind.AdditionalData] = new LinkedList<MTeamAdditionalDataTask>();
        _endpoints[MTeamAdditionalDataEndpoint.MediaInfo] = new MTeamEndpointState();
        _endpoints[MTeamAdditionalDataEndpoint.Detail] = new MTeamEndpointState
        {
            NextRequestAt = DateTime.UtcNow.AddSeconds(10)
        };
    }

    public MTeamAdditionalDataHandleResult Request(MTeamAdditionalDataRequest request)
    {
        EnsureStarted();

        lock (_lock)
        {
            var now = DateTime.UtcNow;
            CleanupExpiredHandles(now);

            if (request.ExistingHandleId.IsNotNullOrWhiteSpace() &&
                _handles.TryGetValue(request.ExistingHandleId, out var existingHandle))
            {
                if (string.Equals(existingHandle.Task.TaskKey, request.TaskKey, StringComparison.OrdinalIgnoreCase))
                {
                    Touch(existingHandle, now);
                    _logger.Debug("M-Team additional-data handle renewed: handle {0}, task {1}, status {2}, queue {3}, search {4}, handle expires {5:O}, task expires {6:O}",
                        existingHandle.Id,
                        existingHandle.Task.TaskKey,
                        existingHandle.Task.Status,
                        existingHandle.Task.OriginalQueue,
                        request.SearchId,
                        existingHandle.LeaseExpiresAt,
                        existingHandle.Task.LeaseExpiresAt);

                    return ToResult(existingHandle);
                }

                _logger.Warn("M-Team additional-data handle/task mismatch ignored: handle {0} points to task {1}, requested task {2}, search {3}",
                    existingHandle.Id,
                    existingHandle.Task.TaskKey,
                    request.TaskKey,
                    request.SearchId);
            }

            if (!_tasks.TryGetValue(request.TaskKey, out var task))
            {
                task = new MTeamAdditionalDataTask
                {
                    TaskKey = request.TaskKey,
                    OriginalQueue = request.Queue,
                    Fetch = request.Fetch,
                    Status = MTeamAdditionalDataTaskStatus.Queued,
                    LeaseExpiresAt = now.Add(HandleLease)
                };

                _tasks[task.TaskKey] = task;
                EnqueueBack(task.OriginalQueue, task);
                _logger.Debug("M-Team additional-data task enqueued: task {0}, queue {1}, search {2}, queues [{3}]",
                    task.TaskKey,
                    task.OriginalQueue,
                    request.SearchId,
                    GetQueueSnapshot());
            }
            else
            {
                task.LeaseExpiresAt = now.Add(HandleLease);
                _logger.Debug("M-Team additional-data task reused: task {0}, status {1}, queue {2}, search {3}, active handles {4}, task expires {5:O}, queues [{6}]",
                    task.TaskKey,
                    task.Status,
                    task.OriginalQueue,
                    request.SearchId,
                    task.Handles.Count,
                    task.LeaseExpiresAt,
                    GetQueueSnapshot());
            }

            var handle = new MTeamAdditionalDataHandle
            {
                Id = Guid.NewGuid().ToString("N"),
                SearchId = request.SearchId,
                Task = task,
                LeaseExpiresAt = now.Add(HandleLease)
            };

            task.Handles[handle.Id] = handle;
            _handles[handle.Id] = handle;
            task.LeaseExpiresAt = new[] { task.LeaseExpiresAt, handle.LeaseExpiresAt }.Max();
            _logger.Debug("M-Team additional-data handle created: handle {0}, task {1}, taskStatus {2}, queue {3}, search {4}, active handles {5}, handle expires {6:O}, task expires {7:O}",
                handle.Id,
                task.TaskKey,
                task.Status,
                task.OriginalQueue,
                request.SearchId,
                task.Handles.Count,
                handle.LeaseExpiresAt,
                task.LeaseExpiresAt);

            return ToResult(handle);
        }
    }

    public MTeamAdditionalDataHandleResult GetStatus(string handleId)
    {
        EnsureStarted();

        lock (_lock)
        {
            var now = DateTime.UtcNow;
            CleanupExpiredHandles(now);

            if (handleId.IsNullOrWhiteSpace() || !_handles.TryGetValue(handleId, out var handle))
            {
                return MTeamAdditionalDataHandleResult.Unavailable(handleId);
            }

            Touch(handle, now);
            return ToResult(handle);
        }
    }

    public void Cancel(string handleId)
    {
        if (handleId.IsNullOrWhiteSpace())
        {
            return;
        }

        lock (_lock)
        {
            if (!_handles.TryGetValue(handleId, out var handle))
            {
                _logger.Debug("M-Team additional-data cancel ignored for unknown handle {0}", handleId);
                return;
            }

            var task = handle.Task;
            handle.Cancelled = true;
            _handles.Remove(handleId);
            task.Handles.Remove(handleId);
            _logger.Debug("M-Team additional-data handle cancelled: handle {0}, task {1}, taskStatus {2}, remaining handles {3}",
                handleId,
                task.TaskKey,
                task.Status,
                task.Handles.Count);

            DropTaskIfUnobserved(task, DateTime.UtcNow);
        }
    }

    private void EnsureStarted()
    {
        lock (_lock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _ = Task.Run(() => Work(MTeamAdditionalDataEndpoint.MediaInfo));
            _ = Task.Run(() => Work(MTeamAdditionalDataEndpoint.Detail));
            _logger.Debug("M-Team additional-data scheduler started: endpoint interval {0}s, endpoint cooldown {1}m, handle lease {2}m",
                EndpointInterval.TotalSeconds,
                EndpointCooldown.TotalMinutes,
                HandleLease.TotalMinutes);
        }
    }

    private async Task Work(MTeamAdditionalDataEndpoint endpoint)
    {
        while (true)
        {
            MTeamAdditionalDataTask task = null;
            var delay = IdlePollInterval;

            lock (_lock)
            {
                var now = DateTime.UtcNow;
                CleanupExpiredHandles(now);

                delay = GetEndpointDelay(endpoint, now);

                if (delay <= TimeSpan.Zero)
                {
                    task = TryClaimTask(endpoint, now);

                    if (task == null)
                    {
                        delay = IdlePollInterval;
                    }
                }
            }

            if (task == null)
            {
                await Task.Delay(delay);
                continue;
            }

            ExecuteTask(endpoint, task);
        }
    }

    private void ExecuteTask(MTeamAdditionalDataEndpoint endpoint, MTeamAdditionalDataTask task)
    {
        MTeamAdditionalDataFetchResult result;
        _logger.Debug("M-Team {0} requester sending request for task {1} from queue {2}; active handles {3}",
            endpoint,
            task.TaskKey,
            task.OriginalQueue,
            task.Handles.Count);

        try
        {
            result = task.Fetch(endpoint);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "M-Team additional-data task failed unexpectedly");
            result = MTeamAdditionalDataFetchResult.Failed();
        }

        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var endpointState = _endpoints[endpoint];
            endpointState.NextRequestAt = now.Add(EndpointInterval);

            if (result.RateLimited)
            {
                endpointState.CooldownUntil = now.Add(EndpointCooldown);
                task.ClaimedBy = null;

                if (HasActiveHandle(task, now))
                {
                    task.Status = MTeamAdditionalDataTaskStatus.Queued;
                    EnqueueFront(task.OriginalQueue, task);
                    _logger.Warn("M-Team {0} additional-data endpoint was rate limited; returned task {1} to {2} queue front, cooling down for {3} minutes until {4:O}",
                        endpoint,
                        task.TaskKey,
                        task.OriginalQueue,
                        EndpointCooldown.TotalMinutes,
                        endpointState.CooldownUntil);
                }
                else
                {
                    _logger.Debug("M-Team {0} rate-limited task {1} had no active handles; dropping it", endpoint, task.TaskKey);
                    DropTask(task);
                }

                return;
            }

            if (!HasActiveHandle(task, now))
            {
                task.ClaimedBy = null;
                task.LeaseExpiresAt = now;
                _logger.Debug("M-Team {0} requester completed task {1}, but all handles expired or were cancelled; dropping result",
                    endpoint,
                    task.TaskKey);
                DropTask(task);
                return;
            }

            task.Result = result.ReleaseInfo;
            task.Status = result.Status switch
            {
                MTeamAdditionalDataResultStatus.Available => MTeamAdditionalDataTaskStatus.Available,
                MTeamAdditionalDataResultStatus.Unavailable => MTeamAdditionalDataTaskStatus.Unavailable,
                _ => MTeamAdditionalDataTaskStatus.Failed
            };
            task.CompletedAt = now;
            task.ClaimedBy = null;
            task.LeaseExpiresAt = task.Handles.Values
                .Where(x => !x.Cancelled)
                .Select(x => x.LeaseExpiresAt)
                .DefaultIfEmpty(now)
                .Max();
            _logger.Debug("M-Team {0} requester completed task {1}: result {2}, public status {3}, active handles {4}, task expires {5:O}",
                endpoint,
                task.TaskKey,
                result.Status,
                task.Status.ToPublicStatus(),
                task.Handles.Count,
                task.LeaseExpiresAt);
        }
    }

    private MTeamAdditionalDataTask TryClaimTask(MTeamAdditionalDataEndpoint endpoint, DateTime now)
    {
        var queues = endpoint == MTeamAdditionalDataEndpoint.MediaInfo
            ? new[] { MTeamAdditionalDataQueueKind.MediaInfo, MTeamAdditionalDataQueueKind.AdditionalData }
            : new[] { MTeamAdditionalDataQueueKind.Detail, MTeamAdditionalDataQueueKind.AdditionalData };

        foreach (var queueKind in queues)
        {
            var queue = _queues[queueKind];

            for (var node = queue.First; node != null;)
            {
                var next = node.Next;
                var task = node.Value;

                if (!HasActiveHandle(task, now))
                {
                    queue.Remove(node);
                    DropTask(task);
                    node = next;
                    continue;
                }

                if (task.ClaimedBy != null)
                {
                    node = next;
                    continue;
                }

                queue.Remove(node);
                task.ClaimedBy = endpoint;
                task.Status = MTeamAdditionalDataTaskStatus.Running;
                _logger.Debug("M-Team {0} requester claimed task {1} from {2} queue; active handles {3}, queues [{4}]",
                    endpoint,
                    task.TaskKey,
                    queueKind,
                    task.Handles.Count,
                    GetQueueSnapshot());

                return task;
            }
        }

        return null;
    }

    private TimeSpan GetEndpointDelay(MTeamAdditionalDataEndpoint endpoint, DateTime now)
    {
        var endpointState = _endpoints[endpoint];
        var next = new[] { endpointState.NextRequestAt, endpointState.CooldownUntil }.Max();
        return next <= now ? TimeSpan.Zero : next - now;
    }

    private void EnqueueBack(MTeamAdditionalDataQueueKind queueKind, MTeamAdditionalDataTask task)
    {
        var queue = _queues[queueKind];

        if (!queue.Contains(task))
        {
            queue.AddLast(task);
        }
    }

    private void EnqueueFront(MTeamAdditionalDataQueueKind queueKind, MTeamAdditionalDataTask task)
    {
        var queue = _queues[queueKind];
        queue.Remove(task);
        queue.AddFirst(task);
    }

    private void CleanupExpiredHandles(DateTime now)
    {
        var expiredHandles = _handles.Values
            .Where(x => x.Cancelled || x.LeaseExpiresAt <= now)
            .ToList();
        var affectedTasks = new HashSet<MTeamAdditionalDataTask>();

        foreach (var handle in expiredHandles)
        {
            _handles.Remove(handle.Id);
            handle.Task.Handles.Remove(handle.Id);
            affectedTasks.Add(handle.Task);
            _logger.Debug("M-Team additional-data handle expired: handle {0}, task {1}, remaining handles {2}",
                handle.Id,
                handle.Task.TaskKey,
                handle.Task.Handles.Count);
        }

        foreach (var task in affectedTasks)
        {
            DropTaskIfUnobserved(task, now);
        }

        var completedTasks = _tasks.Values
            .Where(x => x.IsTerminal && !HasActiveHandle(x, now) && x.LeaseExpiresAt <= now)
            .ToList();

        foreach (var task in completedTasks)
        {
            DropTask(task);
        }
    }

    private void DropTaskIfUnobserved(MTeamAdditionalDataTask task, DateTime now)
    {
        if (task == null || HasActiveHandle(task, now))
        {
            return;
        }

        if (task.Status == MTeamAdditionalDataTaskStatus.Running)
        {
            task.LeaseExpiresAt = now;
            _logger.Debug("M-Team additional-data running task has no active handles and will be dropped when the request returns: task {0}",
                task.TaskKey);
            return;
        }

        DropTask(task);
    }

    private bool HasActiveHandle(MTeamAdditionalDataTask task, DateTime now)
    {
        return task.Handles.Values.Any(x => !x.Cancelled && x.LeaseExpiresAt > now);
    }

    private void DropTask(MTeamAdditionalDataTask task)
    {
        _logger.Debug("M-Team additional-data task dropped: task {0}, status {1}, handles {2}",
            task.TaskKey,
            task.Status,
            task.Handles.Count);

        _queues[MTeamAdditionalDataQueueKind.MediaInfo].Remove(task);
        _queues[MTeamAdditionalDataQueueKind.Detail].Remove(task);
        _queues[MTeamAdditionalDataQueueKind.AdditionalData].Remove(task);
        _tasks.Remove(task.TaskKey);

        foreach (var handle in task.Handles.Values.ToList())
        {
            _handles.Remove(handle.Id);
        }

        task.Handles.Clear();
    }

    private string GetQueueSnapshot()
    {
        return $"mediaInfo={_queues[MTeamAdditionalDataQueueKind.MediaInfo].Count}, detail={_queues[MTeamAdditionalDataQueueKind.Detail].Count}, additionalData={_queues[MTeamAdditionalDataQueueKind.AdditionalData].Count}";
    }

    private void Touch(MTeamAdditionalDataHandle handle, DateTime now)
    {
        handle.LeaseExpiresAt = now.Add(HandleLease);
        handle.Task.LeaseExpiresAt = new[] { handle.Task.LeaseExpiresAt, handle.LeaseExpiresAt }.Max();
    }

    private MTeamAdditionalDataHandleResult ToResult(MTeamAdditionalDataHandle handle)
    {
        var task = handle.Task;

        return new MTeamAdditionalDataHandleResult
        {
            HandleId = handle.Id,
            Status = task.IsTerminal ? task.Status.ToPublicStatus() : "pending",
            ReleaseInfo = task.Result,
            LeaseExpiresAt = handle.LeaseExpiresAt
        };
    }
}

public class MTeamAdditionalDataRequest
{
    public string TaskKey { get; set; }
    public string ExistingHandleId { get; set; }
    public string SearchId { get; set; }
    public MTeamAdditionalDataQueueKind Queue { get; set; }
    public Func<MTeamAdditionalDataEndpoint, MTeamAdditionalDataFetchResult> Fetch { get; set; }
}

public class MTeamAdditionalDataHandleResult
{
    public string HandleId { get; set; }
    public string Status { get; set; }
    public ReleaseInfo ReleaseInfo { get; set; }
    public DateTime LeaseExpiresAt { get; set; }

    public static MTeamAdditionalDataHandleResult Unavailable(string handleId)
    {
        return new MTeamAdditionalDataHandleResult
        {
            HandleId = handleId,
            Status = "unavailable"
        };
    }
}

public class MTeamAdditionalDataFetchResult
{
    public MTeamAdditionalDataResultStatus Status { get; set; }
    public ReleaseInfo ReleaseInfo { get; set; }
    public bool RateLimited { get; set; }

    public static MTeamAdditionalDataFetchResult Available(ReleaseInfo releaseInfo)
    {
        return new MTeamAdditionalDataFetchResult
        {
            Status = MTeamAdditionalDataResultStatus.Available,
            ReleaseInfo = releaseInfo
        };
    }

    public static MTeamAdditionalDataFetchResult Unavailable(ReleaseInfo releaseInfo)
    {
        return new MTeamAdditionalDataFetchResult
        {
            Status = MTeamAdditionalDataResultStatus.Unavailable,
            ReleaseInfo = releaseInfo
        };
    }

    public static MTeamAdditionalDataFetchResult RateLimit()
    {
        return new MTeamAdditionalDataFetchResult
        {
            RateLimited = true,
            Status = MTeamAdditionalDataResultStatus.Pending
        };
    }

    public static MTeamAdditionalDataFetchResult Failed()
    {
        return new MTeamAdditionalDataFetchResult
        {
            Status = MTeamAdditionalDataResultStatus.Failed
        };
    }
}

public enum MTeamAdditionalDataEndpoint
{
    MediaInfo,
    Detail
}

public enum MTeamAdditionalDataQueueKind
{
    MediaInfo,
    Detail,
    AdditionalData
}

public enum MTeamAdditionalDataResultStatus
{
    Pending,
    Available,
    Unavailable,
    Failed
}

internal enum MTeamAdditionalDataTaskStatus
{
    Queued,
    Running,
    Available,
    Unavailable,
    Failed
}

internal static class MTeamAdditionalDataTaskStatusExtensions
{
    public static string ToPublicStatus(this MTeamAdditionalDataTaskStatus status)
    {
        return status switch
        {
            MTeamAdditionalDataTaskStatus.Available => "available",
            MTeamAdditionalDataTaskStatus.Unavailable => "unavailable",
            MTeamAdditionalDataTaskStatus.Failed => "failed",
            _ => "pending"
        };
    }
}

internal class MTeamEndpointState
{
    public DateTime NextRequestAt { get; set; } = DateTime.MinValue;
    public DateTime CooldownUntil { get; set; } = DateTime.MinValue;
}

internal class MTeamAdditionalDataHandle
{
    public string Id { get; set; }
    public string SearchId { get; set; }
    public MTeamAdditionalDataTask Task { get; set; }
    public DateTime LeaseExpiresAt { get; set; }
    public bool Cancelled { get; set; }
}

internal class MTeamAdditionalDataTask
{
    public string TaskKey { get; set; }
    public MTeamAdditionalDataQueueKind OriginalQueue { get; set; }
    public Func<MTeamAdditionalDataEndpoint, MTeamAdditionalDataFetchResult> Fetch { get; set; }
    public MTeamAdditionalDataTaskStatus Status { get; set; }
    public MTeamAdditionalDataEndpoint? ClaimedBy { get; set; }
    public ReleaseInfo Result { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime LeaseExpiresAt { get; set; }
    public Dictionary<string, MTeamAdditionalDataHandle> Handles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsTerminal => Status is MTeamAdditionalDataTaskStatus.Available or MTeamAdditionalDataTaskStatus.Unavailable or MTeamAdditionalDataTaskStatus.Failed;
}
