using Basalt.Core.Localization;

namespace Basalt.Shell.Git;

/// <summary>
/// A moment as the history list shows it: "5m ago", "3d ago".
/// </summary>
/// <remarks>
/// Compact on purpose: the date column is a few characters wide, and the exact
/// time is in the details of the selected commit. Months are counted as thirty days and years as
/// three hundred and sixty-five, which is as exact as "ago" needs to be.
/// </remarks>
internal static class RelativeDate
{
    public static string Format(DateTimeOffset when, DateTimeOffset now)
    {
        var elapsed = now - when;

        // A clock a little ahead of ours must not read as "-3m ago".
        if (elapsed < TimeSpan.FromMinutes(1)) return Localizer.Get(StringKeys.GitRelativeNow);

        if (elapsed < TimeSpan.FromHours(1))
            return Localizer.Get(StringKeys.GitRelativeMinutes, (int)elapsed.TotalMinutes);

        if (elapsed < TimeSpan.FromDays(1))
            return Localizer.Get(StringKeys.GitRelativeHours, (int)elapsed.TotalHours);

        if (elapsed < TimeSpan.FromDays(7))
            return Localizer.Get(StringKeys.GitRelativeDays, (int)elapsed.TotalDays);

        if (elapsed < TimeSpan.FromDays(30))
            return Localizer.Get(StringKeys.GitRelativeWeeks, (int)(elapsed.TotalDays / 7));

        if (elapsed < TimeSpan.FromDays(365))
            return Localizer.Get(StringKeys.GitRelativeMonths, (int)(elapsed.TotalDays / 30));

        return Localizer.Get(StringKeys.GitRelativeYears, (int)(elapsed.TotalDays / 365));
    }
}
