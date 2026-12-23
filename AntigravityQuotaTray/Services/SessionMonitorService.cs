using System.Diagnostics;
using System.IO;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed class SessionMonitorService : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CalibrationLookback = TimeSpan.FromDays(21);
    private readonly object _gate = new();
    private readonly ISessionTelemetrySource[] _sources;
    private readonly HistoryStore _history;
    private readonly TimeProvider _clock;
    private readonly AppLogger? _logger;
    private readonly Timer _filesTimer;
    private readonly Timer _clockTimer;
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly string[] _watchRoots;
    private IReadOnlyList<ConversationSession> _sessions = [];
    private IReadOnlyList<SessionTelemetryLog> _logs = [];
    private IReadOnlyList<HistoryPoint> _points = [];
    private IReadOnlyDictionary<AiProvider, QuotaCapacityEstimate> _capacities = QuotaCapacityCalibrator.Analyze([], []).Capacities;
    private HistoryStamp? _historyStamp;
    private DateTimeOffset _lastCalibration;
    private long _lastFileChange;
    private bool _started;
    private bool _disposed;

    public event EventHandler<SessionMonitorSnapshot>? SnapshotChanged;

    public SessionMonitorService(IEnumerable<ISessionTelemetrySource>? sources = null, HistoryStore? history = null,
        TimeProvider? timeProvider = null, AppLogger? logger = null)
    {
        _sources = (sources ?? [new AntigravityTranscriptReader(), new CodexRolloutReader()]).ToArray();
        _history = history ?? new HistoryStore();
        _clock = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _watchRoots = _sources.Select(source => Path.GetFullPath(source.WatchRoot))
            .Append(Path.GetFullPath(_history.DirectoryPath)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _filesTimer = new Timer(_ => RefreshFromWatcher());
        _clockTimer = new Timer(_ => TickClock());
    }

    public void Start()
    {
        SessionMonitorSnapshot snapshot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            _started = true;
            UpdateWatchers();
            snapshot = RefreshCore();
        }

        Notify(snapshot);
    }

    public SessionMonitorSnapshot Refresh()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return RefreshCore();
        }
    }

    public SessionMonitorSnapshot GetSnapshot(SessionWindow window, AiProvider? provider = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var snapshot = MakeSnapshot(_clock.GetUtcNow());
            var eligible = snapshot.Sessions.Where(session => (!provider.HasValue || session.Provider == provider) &&
                session.LastActivityUtc <= snapshot.TimestampUtc).ToArray();
            var cutoff = SessionAnalysisRules.Cutoff(snapshot.TimestampUtc, window);
            var matching = eligible.Where(session => session.LastActivityUtc >= cutoff).ToArray();
            return snapshot with
            {
                Sessions = Array.AsReadOnly(matching.Length == 0 && window == SessionWindow.Last30Minutes
                    ? eligible.Take(3).ToArray() : matching)
            };
        }
    }

    private readonly Dictionary<(AiProvider, string), DateTimeOffset> _missingSince = [];

    private SessionMonitorSnapshot RefreshCore()
    {
        // An append during discovery must not appear to come from the future.
        var readings = _sources.SelectMany(source => source.ReadSessions())
            .Where(log => log.LastActivityUtc != default || log.QuotaReadings.Count > 0).ToList();
        var now = _clock.GetUtcNow();
        var present = readings.Select(log => (log.Provider, log.Id.ToUpperInvariant())).ToHashSet();
        foreach (var previous in _logs)
        {
            var key = (previous.Provider, previous.Id.ToUpperInvariant());
            if (present.Contains(key) || previous.IsArchived || previous.LastActivityUtc == default)
            {
                _missingSince.Remove(key);
                continue;
            }

            // Retry incomplete scans without extending the original activity or the grace period.
            _missingSince.TryAdd(key, now);
            if (now - _missingSince[key] < TimeSpan.FromSeconds(15))
                readings.Add(previous);
            else
                _missingSince.Remove(key);
        }
        if (_started && _missingSince.Count > 0)
            _filesTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);

        var logs = readings.OrderByDescending(log => log.LastActivityUtc).ThenBy(log => log.Provider)
            .ThenBy(log => log.Id, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(log => (log.Provider, log.Id.ToUpperInvariant())).ToArray();
        var history = ReadHistory(now);
        if (!logs.SequenceEqual(_logs) || !ReferenceEquals(history, _points) ||
            now - _lastCalibration >= TimeSpan.FromHours(1) || now < _lastCalibration)
        {
            var cutoff = now - CalibrationLookback;
            var recent = logs.Select(log => log with
            {
                Turns = log.Turns.Where(turn => turn.TimestampUtc >= cutoff && turn.TimestampUtc <= now).ToArray(),
                QuotaReadings = log.QuotaReadings.Where(quota => quota.TimestampUtc >= cutoff && quota.TimestampUtc <= now).ToArray()
            });
            var calibration = QuotaCapacityCalibrator.Analyze(recent, history.Where(point => point.T >= cutoff && point.T <= now), now);
            var links = SessionDelegationMatcher.Match(logs);
            var profiles = CacheCalibrator.Analyze(logs, now);
            _capacities = calibration.Capacities;
            _sessions = Array.AsReadOnly(logs.Where(log => log.LastActivityUtc != default)
                .Select(log => SessionReceiptBuilder.Build(log, calibration, links, now,
                    profiles.GetValueOrDefault(CacheCalibrator.Key(log.Provider, log.CurrentModel)))).ToArray());
            _logs = Array.AsReadOnly(logs);
            _points = history;
            _lastCalibration = now;
        }

        var snapshot = MakeSnapshot(now);
        ScheduleClock(snapshot);
        return snapshot;
    }

    private IReadOnlyList<HistoryPoint> ReadHistory(DateTimeOffset now)
    {
        try
        {
            var file = new FileInfo(_history.FilePath);
            var stamp = file.Exists ? new HistoryStamp(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : null;
            if (_historyStamp == stamp && now >= _lastCalibration)
            {
                return _points;
            }

            IReadOnlyList<HistoryPoint> points = stamp is null ? [] : _history.LoadRange(CalibrationLookback, now);
            _historyStamp = stamp;
            return points;
        }
        catch (IOException exception)
        {
            _logger?.Warn("Unable to read quota history for session calibration.", exception);
            return _points;
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger?.Warn("Unable to read quota history for session calibration.", exception);
            return _points;
        }
    }

    private SessionMonitorSnapshot MakeSnapshot(DateTimeOffset now)
    {
        var sessions = _sessions.Select(session => SessionAnalysisRules.AtTime(session, now)).ToArray();
        return new SessionMonitorSnapshot(now, Array.AsReadOnly(sessions), _capacities) { History = _points };
    }

    private void ScheduleClock(SessionMonitorSnapshot snapshot)
    {
        if (!_started)
        {
            return;
        }

        var active = snapshot.Sessions.Where(session => !session.Log.IsArchived).ToArray();
        var needsTick = active.Any(session => session.IsRunning || session.CacheTtl > TimeSpan.Zero ||
            (session.CacheWarmth != CacheWarmthState.Cold && session.Log.LastCacheActivityUtc.HasValue));
        if (needsTick)
        {
            _clockTimer.Change(Tick, Timeout.InfiniteTimeSpan);
            return;
        }

        var cutoff = SessionAnalysisRules.Cutoff(snapshot.TimestampUtc, SessionWindow.Last30Minutes);
        var latestRecent = active
            .Where(session => session.LastActivityUtc <= snapshot.TimestampUtc && session.LastActivityUtc >= cutoff)
            .Select(session => (DateTimeOffset?)session.LastActivityUtc)
            .Max();
        if (latestRecent is { } latest)
        {
            var delay = latest + TimeSpan.FromMinutes(30) - snapshot.TimestampUtc + TimeSpan.FromMilliseconds(250);
            _clockTimer.Change(delay > Tick ? delay : Tick, Timeout.InfiniteTimeSpan);
            return;
        }

        _clockTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void TickClock()
    {
        SessionMonitorSnapshot snapshot;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            snapshot = MakeSnapshot(_clock.GetUtcNow());
            ScheduleClock(snapshot);
        }

        Notify(snapshot);
    }

    private void OnFileChanged(object sender, FileSystemEventArgs args)
    {
        if (!IsRelevant(args.FullPath) &&
            (args is not RenamedEventArgs rename || !IsRelevant(rename.OldFullPath)))
        {
            return;
        }

        ScheduleRefresh();
    }

    private bool IsRelevant(string path)
    {
        if (string.Equals(path, _history.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var name = Path.GetFileName(path);
        if (name.Equals("session_index.jsonl", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("transcript.jsonl", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("transcript_full", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".pbtxt", StringComparison.OrdinalIgnoreCase) ||
            (name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Directory events may introduce or remove an entire dated/session subtree.
        return Path.GetExtension(name).Length == 0 ||
            _watchRoots.Any(root => root.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private void ScheduleRefresh()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _lastFileChange = Stopwatch.GetTimestamp();
                _filesTimer.Change(Debounce, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void RefreshFromWatcher()
    {
        SessionMonitorSnapshot snapshot;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var remaining = Debounce - Stopwatch.GetElapsedTime(_lastFileChange);
            if (remaining > TimeSpan.Zero)
            {
                _filesTimer.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }

            UpdateWatchers();
            snapshot = RefreshCore();
        }

        Notify(snapshot);
    }

    private void UpdateWatchers()
    {
        var desired = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in _watchRoots)
        {
            var directory = new DirectoryInfo(root);
            var recursive = directory.Exists;
            while (!directory.Exists && directory.Parent is { } parent)
            {
                directory = parent;
            }

            if (directory.Exists)
            {
                desired[directory.FullName] = recursive || desired.GetValueOrDefault(directory.FullName);
            }
        }

        foreach (var (path, watcher) in _watchers.ToArray())
        {
            if (!desired.TryGetValue(path, out var recursive) || recursive != watcher.IncludeSubdirectories)
            {
                watcher.Dispose();
                _watchers.Remove(path);
            }
        }

        foreach (var (path, recursive) in desired)
        {
            if (_watchers.ContainsKey(path))
            {
                continue;
            }

            var watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            try
            {
                watcher.Changed += OnFileChanged;
                watcher.Created += OnFileChanged;
                watcher.Deleted += OnFileChanged;
                watcher.Renamed += OnFileChanged;
                watcher.Error += (_, _) => ScheduleRefresh();
                watcher.EnableRaisingEvents = true;
                _watchers.Add(path, watcher);
            }
            catch (IOException exception)
            {
                watcher.Dispose();
                _logger?.Warn("Unable to watch a session telemetry directory.", exception);
            }
            catch (UnauthorizedAccessException exception)
            {
                watcher.Dispose();
                _logger?.Warn("Unable to watch a session telemetry directory.", exception);
            }
        }
    }

    private void Notify(SessionMonitorSnapshot snapshot)
    {
        if (SnapshotChanged is { } handlers)
        {
            foreach (EventHandler<SessionMonitorSnapshot> handler in handlers.GetInvocationList())
            {
                try { handler(this, snapshot); }
                catch (Exception exception) { _logger?.Warn("Session telemetry subscriber failed.", exception); }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var watcher in _watchers.Values)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
            _filesTimer.Dispose();
            _clockTimer.Dispose();
        }
    }

    private sealed record HistoryStamp(long Length, DateTime WriteUtc, DateTime CreationUtc);
}

