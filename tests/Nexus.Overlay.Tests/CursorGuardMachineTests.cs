using System.Collections.Generic;
using Nexus.Overlay;
using Xunit;

namespace Nexus.Overlay.Tests;

/// <summary>Replays hook and cursor-move event sequences through the guard's decision machine.</summary>
public class CursorGuardMachineTests
{
    private sealed class World : ICursorGuardWorld
    {
        public List<(int Left, int Top, int Right, int Bottom)> MonitorList { get; } = new();
        public List<(int Left, int Top, int Right, int Bottom)> KioskList { get; } = new();
        public List<(int Left, int Top, int Right, int Bottom)> KeepOffList { get; } = new();

        public IReadOnlyList<(int Left, int Top, int Right, int Bottom)> Monitors => MonitorList;
        public IReadOnlyList<(int Left, int Top, int Right, int Bottom)> Kiosks => KioskList;
        public bool HasKeepOff => KeepOffList.Count > 0;

        // The layout the guard reads once it re-reads monitors, when a display change has landed.
        public List<(int Left, int Top, int Right, int Bottom)>? AfterRefresh { get; set; }

        // What the OS has right now; unset means the cached layout is current.
        public List<(int Left, int Top, int Right, int Bottom)>? Live { get; set; }

        public int RefreshCalls { get; private set; }

        public bool MonitorStillAt((int X, int Y) p, (int Left, int Top, int Right, int Bottom) cachedRect)
        {
            foreach (var r in Live ?? MonitorList)
            {
                if (p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom) return r == cachedRect;
            }
            return false;
        }

        public void RefreshMonitors()
        {
            RefreshCalls++;
            if (AfterRefresh is null) return;
            MonitorList.Clear();
            MonitorList.AddRange(AfterRefresh);
        }

        public bool OnKeepOffPanel((int X, int Y) p)
        {
            foreach (var r in KeepOffList)
            {
                if (p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom) return true;
            }
            return false;
        }
    }

    // A portrait kiosk right of the primary and offset a little lower, so a narrow gap
    // sits above it and the two share the rest of the primary's right edge.
    private static readonly (int Left, int Top, int Right, int Bottom) Primary = (0, 0, 1920, 1200);
    private static readonly (int Left, int Top, int Right, int Bottom) Panel = (1920, 22, 3020, 3862);

    private static World SingleKiosk(bool keepOff = false)
    {
        var world = new World();
        world.MonitorList.Add(Primary);
        world.MonitorList.Add(Panel);
        world.KioskList.Add(Panel);
        if (keepOff) world.KeepOffList.Add(Panel);
        return world;
    }

    private static GuardHookResult Hook(CursorGuardMachine m, (int X, int Y) raw, (int X, int Y) cursor, long t,
        bool touchSignature = false) => m.Hook(raw, cursor, isWmMouseMove: true, isUntaggedMouseMove: !touchSignature, t);

    [Fact]
    public void HookThenCursorMove_SlideThroughTheGapIsTheMouses()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1914, 10));
        Assert.False(Hook(m, (1925, 10), (1914, 10), 1000).Block);
        var result = m.CursorMoved((1923, 22), 1010);
        Assert.Equal(GuardEventKind.EntryAccepted, result.Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void CursorMoveThenHook_NothingIsUndone()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1914, 10));
        Hook(m, (1925, 10), (1914, 10), 1000);
        Assert.Equal(GuardEventKind.EntryAccepted, m.CursorMoved((1923, 22), 1010).Kind);
        Hook(m, (1935, 10), (1923, 22), 1015);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((1930, 22), 1020).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void SeveralHooksBeforeTheCursorMoveCallback_TheEntryStillStands(int hooks)
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1914, 10));
        Hook(m, (1925, 10), (1914, 10), 1000);
        var accepted = Hook(m, (1932, 10), (1923, 22), 1004);
        Assert.True(accepted.EntryAccepted);
        for (var i = 2; i < hooks; i++) Assert.False(Hook(m, (1940, 10), (1930, 22), 1004 + i * 2).Block);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((1930, 22), 1015).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void DiagonalUpEntryThroughTheGap_IsTheMouses()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1915, 15));
        Hook(m, (1930, 5), (1915, 15), 1000);
        Assert.Equal(GuardEventKind.EntryAccepted, m.CursorMoved((1926, 22), 1008).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void TouchTeleportOntoTheKioskWithNoPush_IsReturnedToTheMouse()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1000, 500));
        Hook(m, (1005, 500), (1000, 500), 1000);
        var result = m.CursorMoved((2300, 1500), 1500);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal((1005, 500), result.Target);
        Assert.Equal("touch", result.Reason);
    }

    [Theory]
    [InlineData(2300, 1500)]
    [InlineData(1925, 200)]
    public void TouchTeleportDuringAPushAtTheEdge_IsStillReturned(int x, int y)
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1900, 0));
        Hook(m, (1900, -10), (1900, 0), 1000);
        var result = m.CursorMoved((x, y), 1020);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal((1900, 0), result.Target);
        Assert.Equal("gap entry rejected, treated as touch", result.Reason);
        Assert.False(m.MouseOnKiosk);
    }

    [Fact]
    public void SteepEntryThroughTheGapLandingPastTheEdgeFromDpiMapping_IsTheMouses()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1914, 0));
        Hook(m, (1921, -2), (1914, 0), 1000);
        Assert.Equal(GuardEventKind.EntryAccepted, m.CursorMoved((1926, 107), 1006).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void MouseRestingOnTheKioskPushingOffItsOuterEdge_StaysThere()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((3000, 2000));
        Assert.True(m.MouseOnKiosk);
        Assert.False(Hook(m, (3030, 2000), (3010, 2000), 1000).Block);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((3019, 2100), 1010).Kind);
        Assert.False(Hook(m, (3040, 2100), (3019, 2100), 1012).Block);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((3019, 2200), 1020).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void TouchPlacedCursorWithAMousePushTowardTheGap_IsStillReturned()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1000, 500));
        Hook(m, (1005, 500), (1000, 500), 1000);
        Assert.False(Hook(m, (1925, 12), (1925, 30), 1500).Block);
        Assert.False(Hook(m, (1925, 5), (1925, 30), 1504).Block);
        var result = m.CursorMoved((1925, 30), 1510);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal((1005, 500), result.Target);
        Assert.Equal("gap entry rejected, treated as touch", result.Reason);
    }

    [Fact]
    public void CrossingBetweenTwoKiosks_IsTheMouses()
    {
        var world = new World();
        var q60 = (Left: 2000, Top: 0, Right: 2720, Bottom: 1280);
        var y70 = (Left: 2900, Top: 0, Right: 3600, Bottom: 3840);
        world.MonitorList.AddRange(new[] { Primary, q60, y70 });
        world.KioskList.AddRange(new[] { q60, y70 });
        var m = new CursorGuardMachine(world);
        m.Start((2700, 500));
        Assert.True(m.MouseOnKiosk);
        Hook(m, (2800, 500), (2719, 500), 1000);
        Assert.Equal(GuardEventKind.EntryAccepted, m.CursorMoved((2900, 500), 1008).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void KeepOff_TheHookWallsTheMouseOutOfThePanel()
    {
        var m = new CursorGuardMachine(SingleKiosk(keepOff: true));
        m.Start((1914, 300));
        Assert.True(Hook(m, (1930, 300), (1915, 300), 1000).Block);
    }

    [Fact]
    public void KeepOff_ASlideThroughTheGapIsMovedOffNotAccepted()
    {
        var m = new CursorGuardMachine(SingleKiosk(keepOff: true));
        m.Start((1914, 10));
        Hook(m, (1925, 10), (1914, 10), 1000);
        var result = m.CursorMoved((1923, 22), 1010);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal("keep-off", result.Reason);
    }

    [Fact]
    public void ExpiredPush_TheSlideIsTreatedAsTouch()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1914, 10));
        Hook(m, (1925, 10), (1914, 10), 1000);
        var result = m.CursorMoved((1923, 22), 1000 + MouseEntryTracker.WindowMs + 1);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal("touch", result.Reason);
        Assert.False(m.EntryArmed);
    }

    [Fact]
    public void EdgePushThatDoesNotSlideThenOneThatDoes_CallbackFirst_IsAccepted()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1900, 3));
        Hook(m, (1905, -4), (1900, 3), 1000);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((1905, 0), 1004).Kind);
        Assert.True(m.EntryArmed);
        Hook(m, (1921, -2), (1914, 0), 1010);
        Assert.Equal(GuardEventKind.EntryAccepted, m.CursorMoved((1921, 22), 1014).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void EdgePushThatDoesNotSlideThenOneThatDoes_HookFirst_IsAccepted()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1900, 3));
        Hook(m, (1905, -4), (1900, 3), 1000);
        Hook(m, (1921, -2), (1914, 0), 1010);
        Assert.True(Hook(m, (1928, -3), (1921, 22), 1013).EntryAccepted);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((1921, 22), 1016).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void SustainedPush_EachNewPushCarriesItsOwnWindow()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1900, 0));
        for (var t = 1000; t <= 1400; t += 20) Hook(m, (1900, -10), (1900, 0), t);
        Assert.True(m.EntryArmed);
        var result = m.CursorMoved((2300, 1500), 1410);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal("gap entry rejected, treated as touch", result.Reason);
    }

    [Fact]
    public void GapEntryThatIsAcceptedThenReArmedFromTheLanding_StaysOnTheKiosk()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1914, 10));
        Hook(m, (1925, 10), (1914, 10), 1000);
        Assert.True(Hook(m, (1932, 10), (1923, 22), 1004).EntryAccepted);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((1923, 22), 1008).Kind);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((1928, 22), 1012).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void KioskToKioskCrossing_HookFirst_IsTheMouses()
    {
        var world = new World();
        var q60 = (Left: 2000, Top: 0, Right: 2720, Bottom: 1280);
        var y70 = (Left: 2900, Top: 0, Right: 3600, Bottom: 3840);
        world.MonitorList.AddRange(new[] { Primary, q60, y70 });
        world.KioskList.AddRange(new[] { q60, y70 });
        var m = new CursorGuardMachine(world);
        m.Start((2700, 500));
        Hook(m, (2800, 500), (2719, 500), 1000);
        Assert.True(Hook(m, (2810, 500), (2900, 500), 1004).EntryAccepted);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((2900, 500), 1008).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void CursorMoveOnAnotherMonitorWhileArmed_LeavesThePushForTheSlide()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1914, 10));
        Hook(m, (1925, 10), (1914, 10), 1000);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((500, 500), 1004).Kind);
        Assert.True(m.EntryArmed);
        Assert.Equal(GuardEventKind.EntryAccepted, m.CursorMoved((1923, 22), 1010).Kind);
    }

    [Fact]
    public void DisplayChangeBeforeTheGuardHearsOfIt_HoldsInsteadOfMovingToAGoneMonitor()
    {
        var world = SingleKiosk();
        var m = new CursorGuardMachine(world);
        m.Start((1000, 500));
        Hook(m, (1005, 500), (1000, 500), 1000);
        world.Live = new List<(int Left, int Top, int Right, int Bottom)> { Panel };
        world.AfterRefresh = new List<(int Left, int Top, int Right, int Bottom)> { Panel };
        var held = m.CursorMoved((2300, 1500), 1500);
        Assert.Equal(1, world.RefreshCalls);
        Assert.Equal(GuardEventKind.HoldStranded, held.Kind);
        Assert.Equal((1005, 500), held.Target);
        Assert.Equal((1005, 500), m.StrandedFrom);

        world.Live = null;
        world.AfterRefresh = new List<(int Left, int Top, int Right, int Bottom)> { Primary, Panel };
        world.RefreshMonitors(); // the display-change handler re-reads when the monitor comes back
        var back = m.CursorMoved((2300, 1501), 3000);
        Assert.Equal(GuardEventKind.MoveCursor, back.Kind);
        Assert.Equal((1005, 500), back.Target);
        Assert.Equal("display change", back.Reason);
        Assert.Null(m.StrandedFrom);
    }

    [Fact]
    public void LiveReturnTarget_BurstOfTouchTeleports_NeverReReadsMonitors()
    {
        var world = SingleKiosk();
        var m = new CursorGuardMachine(world);
        m.Start((1000, 500));
        Hook(m, (1005, 500), (1000, 500), 1000);
        for (var i = 0; i < 50; i++)
        {
            var result = m.CursorMoved((2300 + i, 1500), 1500 + i);
            Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
            Hook(m, (1005, 500), (1000, 500), 1500 + i);
        }
        Assert.Equal(0, world.RefreshCalls);
    }

    [Fact]
    public void DeadReturnTargetInTheHook_ReReadsOnceThenDecidesOnTheFreshLayout()
    {
        var world = SingleKiosk();
        var m = new CursorGuardMachine(world);
        m.Start((1000, 500));
        Hook(m, (1005, 500), (1000, 500), 1000);
        world.Live = new List<(int Left, int Top, int Right, int Bottom)> { Panel };
        world.AfterRefresh = new List<(int Left, int Top, int Right, int Bottom)> { Panel };
        // A mouse event while a touch has the cursor on the kiosk: the old mouse spot sits on a monitor that is gone.
        Hook(m, (2000, 300), (2000, 300), 1500);
        Assert.Equal(1, world.RefreshCalls);
        Assert.Equal(0, world.MonitorList.IndexOf(Panel));
        // On the fresh layout the old mouse spot is no return target, so the event is recorded, not passed through.
        Assert.Equal((2000, 300), m.LastMousePt);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void StrandedEvents_AfterTheFirstHold_NeverReReadMonitors()
    {
        var world = SingleKiosk();
        var m = new CursorGuardMachine(world);
        m.Start((1000, 500));
        Hook(m, (1005, 500), (1000, 500), 1000);
        world.Live = new List<(int Left, int Top, int Right, int Bottom)> { Panel };
        world.AfterRefresh = new List<(int Left, int Top, int Right, int Bottom)> { Panel };
        Assert.Equal(GuardEventKind.HoldStranded, m.CursorMoved((2300, 1500), 1500).Kind);
        var afterHold = world.RefreshCalls;
        for (var i = 0; i < 30; i++) m.CursorMoved((2300 + i, 1500), 1600 + i);
        Assert.Equal(afterHold, world.RefreshCalls);
        Assert.NotNull(m.StrandedFrom);
    }

    [Fact]
    public void CachedTargetLiveButItsMonitorChanged_ReReadsAndMovesOnTheFreshLayout()
    {
        var world = SingleKiosk();
        var m = new CursorGuardMachine(world);
        m.Start((1000, 500));
        Hook(m, (1005, 500), (1000, 500), 1000);
        var shrunk = (Left: 0, Top: 0, Right: 1920, Bottom: 1100);
        world.Live = new List<(int Left, int Top, int Right, int Bottom)> { shrunk, Panel };
        world.AfterRefresh = new List<(int Left, int Top, int Right, int Bottom)> { shrunk, Panel };
        var result = m.CursorMoved((2300, 1500), 1500);
        Assert.Equal(1, world.RefreshCalls);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal((1005, 500), result.Target);
    }

    [Fact]
    public void KioskOpenedUnderAHeldGuard_AMouseRestingThereIsOnIt()
    {
        var world = new World();
        world.MonitorList.AddRange(new[] { Primary, Panel });
        var m = new CursorGuardMachine(world);
        m.Start((2000, 300));
        Assert.False(m.MouseOnKiosk);
        world.KioskList.Add(Panel);
        m.KioskOpened((2000, 300));
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void KioskOpenedUnderAHeldGuard_ACursorElsewhereWasNotTheMouse()
    {
        var world = new World();
        world.MonitorList.AddRange(new[] { Primary, Panel });
        var m = new CursorGuardMachine(world);
        m.Start((2000, 300));
        world.KioskList.Add(Panel);
        m.KioskOpened((2400, 900));
        Assert.False(m.MouseOnKiosk);
    }

    [Fact]
    public void Start_ClearsAPushLeftFromAnEarlierSession()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1914, 10));
        Hook(m, (1925, 10), (1914, 10), 1000);
        Assert.True(m.EntryArmed);
        m.Start((1000, 500));
        Assert.False(m.EntryArmed);
    }

    // A mouse tool (Little Big Mouse and the like) whose hook runs before the guard's swallows the
    // move that crosses the primary's right edge and puts the cursor on the kiosk's first column, at
    // the height it maps. The guard saw the moves before it, never the one that crossed.

    [Fact]
    public void MouseToolHandoffOntoTheKioskEdge_CallbackFirst_IsTheMouses()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1850, 600));
        Hook(m, (1890, 600), (1850, 600), 1000);
        var result = m.CursorMoved((1920, 1700), 1004);
        Assert.Equal(GuardEventKind.HandoffAccepted, result.Kind);
        Assert.Equal(30, result.SlidePx);
        Assert.True(m.MouseOnKiosk);
        Assert.False(Hook(m, (1926, 1702), (1920, 1700), 1008).Block);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((1926, 1702), 1010).Kind);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void MouseToolHandoffOntoTheKioskEdge_HookFirst_IsTheMouses()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1850, 600));
        Hook(m, (1890, 600), (1850, 600), 1000);
        var hook = Hook(m, (1926, 1702), (1920, 1700), 1004);
        Assert.False(hook.Block);
        Assert.True(hook.EntryAccepted);
        Assert.True(hook.Handoff);
        Assert.Equal(30, hook.AcceptedSlidePx);
        Assert.Equal(GuardEventKind.None, m.CursorMoved((1926, 1702), 1008).Kind);
        Assert.True(m.MouseOnKiosk);
        Assert.Equal((1926, 1702), m.LastMousePt);
    }

    [Fact]
    public void MouseToolHandoffDownOntoTheKioskTopRow_IsTheMouses()
    {
        var world = SingleKiosk();
        world.MonitorList.Add((1920, -458, 2400, 22));
        var m = new CursorGuardMachine(world);
        m.Start((2100, 0));
        Hook(m, (2100, 12), (2100, 0), 1000);
        var result = m.CursorMoved((2050, 22), 1004);
        Assert.Equal(GuardEventKind.HandoffAccepted, result.Kind);
        Assert.Equal(10, result.SlidePx);
        Assert.True(m.MouseOnKiosk);
    }

    [Fact]
    public void TouchOnTheKioskEdgeWhileTheMouseRests_IsReturnedToTheMouse()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1850, 600));
        Hook(m, (1890, 600), (1850, 600), 1000);
        var result = m.CursorMoved((1920, 1700), 1000 + MouseEntryTracker.WindowMs + 1);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal((1890, 600), result.Target);
        Assert.Equal("touch", result.Reason);
        Assert.False(m.MouseOnKiosk);
    }

    [Fact]
    public void TouchOnTheKioskEdgeWhileTheMouseMovesFarFromIt_IsReturnedToTheMouse()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1000, 500));
        Hook(m, (1005, 500), (1000, 500), 1000);
        var result = m.CursorMoved((1920, 900), 1004);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal((1005, 500), result.Target);
        Assert.Equal("touch", result.Reason);
    }

    [Fact]
    public void TouchJustInsideTheKioskEdgeRightAfterAMouseMove_IsReturnedToTheMouse()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1850, 600));
        Hook(m, (1890, 600), (1850, 600), 1000);
        var result = m.CursorMoved((1921, 1700), 1004);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal((1890, 600), result.Target);
        Assert.Equal("touch", result.Reason);
    }

    [Fact]
    public void CursorOnTheKioskEdgeWithNoMouseMoveSinceStart_IsReturned()
    {
        var m = new CursorGuardMachine(SingleKiosk());
        m.Start((1890, 600));
        var result = m.CursorMoved((1920, 1700), 5);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal((1890, 600), result.Target);
    }

    [Fact]
    public void KeepOff_AMouseToolHandoffIsMovedOffNotAccepted()
    {
        var m = new CursorGuardMachine(SingleKiosk(keepOff: true));
        m.Start((1850, 600));
        Hook(m, (1890, 600), (1850, 600), 1000);
        Assert.False(Hook(m, (1926, 1702), (1920, 1700), 1004).Handoff);
        var result = m.CursorMoved((1926, 1702), 1008);
        Assert.Equal(GuardEventKind.MoveCursor, result.Kind);
        Assert.Equal("keep-off", result.Reason);
    }
}
