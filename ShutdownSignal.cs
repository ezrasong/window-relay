using System.Diagnostics.Eventing.Reader;

namespace WindowRelay;

// WM_ENDSESSION alone cannot distinguish power off from restart. Require
// corroboration from the latest User32 initiation, never from a disconnect.
internal static class ShutdownSignal
{
    internal static bool Confirmed(bool ending, nint flags, DateTime query, DateTime now, DateTime eventTime,
        string? type, string? initiator)
    {
        if (!ending || flags != 0 || query == default || now < query || now - query > TimeSpan.FromSeconds(60) ||
            eventTime > now || eventTime < query.AddSeconds(-15) ||
            !string.Equals(type, "power off", StringComparison.OrdinalIgnoreCase)) return false;
        string? name = Path.GetFileName(initiator)?.Split(" (", 2)[0];
        // Only follow standard interactive Windows shutdown paths. Exclude
        // update agents and shutdown.exe (also used to follow a remote PC).
        return name?.ToLowerInvariant() is "startmenuexperiencehost.exe" or "winlogon.exe" or
            "explorer.exe" or "runtimebroker.exe";
    }

    internal static bool IsPowerOff(bool ending, nint flags, DateTime query)
    {
        if (!ending || flags != 0 || query == default) return false;
        try
        {
            var filter = new EventLogQuery("System", PathType.LogName,
                "*[System[Provider[@Name='User32'] and EventID=1074]]")
            { ReverseDirection = true };
            using var log = new EventLogReader(filter) { BatchSize = 1 };
            using var entry = log.ReadEvent(TimeSpan.FromMilliseconds(400));
            if (entry?.TimeCreated is not { } created || entry.Properties is not { Count: >= 5 } fields) return false;
            return Confirmed(ending, flags, query, DateTime.UtcNow, created.ToUniversalTime(),
                fields[4].Value as string, fields[0].Value as string);
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or
            System.Security.SecurityException or InvalidOperationException or IOException or ArgumentException)
        {
            return false;
        }
    }
}
