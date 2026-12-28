// Combined per-user cache + database information
using BirthdayBot.Data;
using NodaTime;
using NoiPublicBot.Common.UserCache;

namespace BirthdayBot.BackgroundServices.BirthdayUpdater;

internal record UserInformation
{
    private static readonly LocalDate LeapDay = new(2000, 2, 29);

    public required UserCacheItem CacheEntry { get; init; }
    public required UserEntry DbEntry { get; init; }
    public required DateTimeZone Zone { get; init; }

    public static List<UserInformation>
    Consolidate(Dictionary<ulong, UserCacheItem> users, IEnumerable<UserEntry> userEntries, DateTimeZone? guildTz)
    {
        var result = new List<UserInformation>();

        foreach (var uconf in userEntries)
        {
            if (!users.TryGetValue(uconf.UserId, out var ui)) continue;
            var z = uconf.TimeZone ?? guildTz ?? DateTimeZone.Utc;
            result.Add(new UserInformation { CacheEntry = ui, DbEntry = uconf, Zone = z });
        }
        return result;
    }

    /// <inheritdoc cref="TimePositionExtensions.ComparePosition(LocalDate, Instant, DateTimeZone)"/>
    public TimePosition GetBirthdayRelativePosition(Instant instant, bool isLeapYear)
    {
        var currentDate = instant
                .InZone(Zone)
                .LocalDateTime.With(ldt => new LocalDate(2000, ldt.Month, ldt.Day))
                .Date;

        // Special case: If birthday is 29-Feb and it's not a leap year, check 1-Mar.
        LocalDate comparedDate = DbEntry.BirthDate == LeapDay && !isLeapYear
            ? new LocalDate(2000, 3, 1)
            : new LocalDate(2000, DbEntry.BirthDate.Month, DbEntry.BirthDate.Day);

        // Special case: Typical comparisons break down across year boundaries.
        // This logic assumes comparisons aren't being made for dates throughout the whole year,
        // but just those relatively adjacent to each other.
        if (currentDate.Month == 12 && comparedDate.Month == 1) return TimePosition.Before;
        else if (currentDate.Month == 1 && comparedDate.Month == 12) return TimePosition.After;

        return comparedDate.ComparePosition(currentDate);
    }
}
