using Basalt.Core.Localization;
using Basalt.Shell.Git;

namespace Basalt.Tests;

/// <summary>The compact "5m ago" dates of the Git History list.</summary>
public sealed class RelativeDateTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);

    private static string Ago(TimeSpan elapsed) => RelativeDate.Format(Now - elapsed, Now);

    [Fact]
    public void ThingsFromTheLastMinuteAreNow()
    {
        Assert.Equal(Localizer.Get(StringKeys.GitRelativeNow), Ago(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void AClockAheadOfOursIsAlsoNowNotANegativeNumber()
    {
        Assert.Equal(Localizer.Get(StringKeys.GitRelativeNow), Ago(TimeSpan.FromMinutes(-5)));
    }

    [Theory]
    [InlineData(0, 0, 1, StringKeys.GitRelativeMinutes, 1)]
    [InlineData(0, 0, 59, StringKeys.GitRelativeMinutes, 59)]
    [InlineData(0, 1, 0, StringKeys.GitRelativeHours, 1)]
    [InlineData(0, 23, 59, StringKeys.GitRelativeHours, 23)]
    [InlineData(1, 0, 0, StringKeys.GitRelativeDays, 1)]
    [InlineData(6, 0, 0, StringKeys.GitRelativeDays, 6)]
    [InlineData(7, 0, 0, StringKeys.GitRelativeWeeks, 1)]
    [InlineData(29, 0, 0, StringKeys.GitRelativeWeeks, 4)]
    [InlineData(30, 0, 0, StringKeys.GitRelativeMonths, 1)]
    [InlineData(364, 0, 0, StringKeys.GitRelativeMonths, 12)]
    [InlineData(365, 0, 0, StringKeys.GitRelativeYears, 1)]
    [InlineData(1100, 0, 0, StringKeys.GitRelativeYears, 3)]
    public void PicksTheLargestUnitThatFitsAndRoundsDown(int days, int hours, int minutes, string key, int expected)
    {
        Assert.Equal(Localizer.Get(key, expected), Ago(new TimeSpan(days, hours, minutes, 0)));
    }
}
