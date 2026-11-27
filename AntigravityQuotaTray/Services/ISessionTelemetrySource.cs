using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public interface ISessionTelemetrySource
{
    AiProvider Provider { get; }
    string WatchRoot { get; }
    IReadOnlyList<SessionTelemetryLog> ReadSessions();
}

