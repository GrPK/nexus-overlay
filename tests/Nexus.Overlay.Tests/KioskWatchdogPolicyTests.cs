using Xunit;

namespace Nexus.Overlay.Tests;

public class KioskWatchdogPolicyTests
{
    private const long Deadline = 20_000;

    [Theory]
    [InlineData(false, false, true, 30_000, true)]
    [InlineData(false, false, true, 10_000, false)]
    [InlineData(false, true, true, 30_000, false)]
    [InlineData(false, false, false, 30_000, false)]
    [InlineData(true, false, false, 30_000, true)]
    [InlineData(true, true, true, 30_000, true)]
    [InlineData(true, false, false, 10_000, false)]
    public void Unhealthy_matches_visibility_and_failure(bool failed, bool confirmed, bool visible, long age, bool expected)
    {
        Assert.Equal(expected, KioskWatchdogPolicy.Unhealthy(failed, confirmed, visible, age, Deadline));
    }
}
