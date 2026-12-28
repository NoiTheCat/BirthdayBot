using NodaTime;

namespace BirthdayBot.BackgroundServices.BirthdayUpdater;

enum TimePosition
{
    Before,
    During,
    After
}

static class TimePositionExtensions
{
    extension(LocalDate baseDate)
    {
        /// <summary>
        /// Checks whether <paramref name="instant"/>'s calendar date occurs before, during, or after this date.
        /// </summary>
        public TimePosition ComparePosition(Instant instant, DateTimeZone withZone)
        {
            // Instant is timezone invariant, but we care about converting to a day's start time
            var baseDayStart = withZone.AtStartOfDay(baseDate).ToInstant();
            var baseDayEnd = withZone.AtStartOfDay(baseDate.PlusDays(1)).ToInstant();

            if (instant >= baseDayEnd) return TimePosition.After;
            else if (instant < baseDayStart) return TimePosition.Before;
            else return TimePosition.During;
        }

        /// <inheritdoc cref="ComparePosition(LocalDate, Instant, DateTimeZone)"/>
        public TimePosition ComparePosition(LocalDate date)
        {
            if (date > baseDate) return TimePosition.After;
            else if (date < baseDate) return TimePosition.Before;
            else return TimePosition.During;
        }
    }

    extension(Instant baseInstant)
    {
        /// <inheritdoc cref="ComparePosition(LocalDate, Instant, DateTimeZone)"/>
        public TimePosition ComparePosition(Instant instant, DateTimeZone withZone)
            => baseInstant.InZone(withZone).Date.ComparePosition(instant, withZone);
    }
}
