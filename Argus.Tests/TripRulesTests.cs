using Argus.Core.Calc;
using Argus.Core.Model;

namespace Argus.Tests;

/// <summary>When the unattended trip goes, what it takes from the company chest and puts back, and the tanks it buys.</summary>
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
        Assert.Equal(24, TripRules.ToTake(24, 0));
        Assert.Equal(4, TripRules.ToTake(24, 20));
        Assert.Equal(0, TripRules.ToTake(24, 250));
    }

    [Fact]
    public void KitsPutBackAreTheUnusedOnesTaken()
    {
        // Carried 10, took 30, used 18: the 12 taken and not used go back, the player's own 10 stay.
        Assert.Equal(12, TripRules.ToPutBack(10, 22));
        // Used more than were taken: nothing goes back.
        Assert.Equal(0, TripRules.ToPutBack(10, 6));
    }

    [Fact]
    public void TanksBoughtFillTheStockWithinTheCreditReserve()
    {
        // Stock 50, the chest gave 10: buy 40 at 100 credits each.
        Assert.Equal(40, TripRules.TanksToBuy(50, 10, 1_000_000, 0, 100));
        // Already carrying the stock, or no stock kept: nothing.
        Assert.Equal(0, TripRules.TanksToBuy(50, 468, 1_000_000, 0, 100));
        Assert.Equal(0, TripRules.TanksToBuy(0, 0, 1_000_000, 0, 100));
        // 2,550 credits above the reserve buy 25 of the 40, never dipping below it.
        Assert.Equal(25, TripRules.TanksToBuy(50, 10, 12_550, 10_000, 100));
        // At or below the reserve: none.
        Assert.Equal(0, TripRules.TanksToBuy(50, 10, 10_000, 10_000, 100));
        Assert.Equal(0, TripRules.TanksToBuy(50, 10, 5_000, 10_000, 100));
    }

    [Fact]
    public void OnlyThePurchaseOfThatManyTanksIsConfirmed()
    {
        // The prompt as the game showed it (Daedalus recording 2026-11-24).
        Assert.True(TripRules.IsTankPurchasePrompt("Purchase the tank of ceruleum for 100 company credits?", 100));
        Assert.True(TripRules.IsTankPurchasePrompt("Purchase the 40 tanks of ceruleum for 4,000 company credits?", 4000));
        // Another amount, another item, another kind of question.
        Assert.False(TripRules.IsTankPurchasePrompt("Purchase the 40 tanks of ceruleum for 4,000 company credits?", 400));
        Assert.False(TripRules.IsTankPurchasePrompt("Purchase the Magitek Repair Materials for 100 company credits?", 100));
        Assert.False(TripRules.IsTankPurchasePrompt("Discard the tank of ceruleum? (100)", 100));
    }
}
