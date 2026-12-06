namespace Nexus.Overlay;

internal static class KioskWatchdogPolicy
{
    /// <summary>
    /// A hidden page never paints, so only a real renderer failure counts while
    /// the host is hidden; the missing first paint is not evidence of a dead kiosk.
    /// </summary>
    public static bool Unhealthy(bool failed, bool confirmedContent, bool hostVisible, long ageMs, long deadlineMs)
        => (failed || (hostVisible && !confirmedContent)) && ageMs > deadlineMs;
}
