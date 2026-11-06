using Argus.Core.Calc;
using Argus.Core.Model;

namespace Argus.Tests;

/// <summary>When the unattended trip goes, and the kits it takes from the company chest and puts back.</summary>
public class TripRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc);

    private static uint At(double hours) => (uint)new DateTimeOffset(Now.AddHours(hours)).ToUnixTimeSeconds();

    private static Vessel Sub(int slot, uint returnTime) => new() { Type = VesselType.Submarine, Slot = slot, Name = $"Sub {slot}", ReturnTime = returnTime };

    [Fact]
    public void AVoyageIsGoneForOnce()
    {
        var back = Sub(0, At(-1));
        var vessels = new[] { back, Sub(1, At(3)), Sub(2, 0) };
        var tried = new HashSet<(VesselType, int, uint)>();

        Assert.Equal(new[] { back }, TripRules.Due(vessels, Now, tried));

        tried.Add(TripRules.Key(back));
        Assert.Empty(TripRules.Due(vessels, Now, tried));

        // Its next voyage is a new one.
        var next = Sub(0, At(-0.5));
        Assert.Single(TripRules.Due(new[] { next }, Now, tried));
    }

    [Fact]
    public void KitsTakenAreOnlyWhatIsMissing()
    {
        Assert.Equal(24, TripRules.KitsToTake(24, 0));
        Assert.Equal(4, TripRules.KitsToTake(24, 20));
        Assert.Equal(0, TripRules.KitsToTake(24, 250));
    }

    [Fact]
    public void KitsPutBackAreTheUnusedOnesTaken()
    {
        // Carried 10, took 30, used 18: the 12 taken and not used go back, the player's own 10 stay.
        Assert.Equal(12, TripRules.KitsToReturn(10, 22));
        // Used more than were taken: nothing goes back.
        Assert.Equal(0, TripRules.KitsToReturn(10, 6));
    }
}
