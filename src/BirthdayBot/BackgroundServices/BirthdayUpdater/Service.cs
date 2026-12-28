using BirthdayBot.Data;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;
using NoiPublicBot.BackgroundServices;
using NoiPublicBot.Common.UserCache;
using Serilog;
using static BirthdayBot.Localization.StringProviders;

namespace BirthdayBot.BackgroundServices.BirthdayUpdater;

// Core automatic functionality of the bot. Manages role memberships based on birthday information,
// and optionally sends the announcement message to appropriate guilds.
class Service : BackgroundService
{
    #region Main processing
    public override async Task OnTick(int tickCount, CancellationToken token)
    {
        // CachePreloader precedes this and prepares the cache for us. All cached users will be checked.
        var cache = Shard.LocalServices.GetRequiredService<UserCache<BotDatabaseContext>>().GetAll();

        Dictionary<ulong, GuildConfig> guildsConfigured;
        using (var db = BotDatabaseContext.New())
        {
            guildsConfigured = await db.GuildConfigurations.AsNoTracking()
                .Where(conf => cache.Keys.Contains(conf.GuildId))
                .ToDictionaryAsync(k => k.GuildId, v => v);
            Log.Verbose("{GuildCheckCount} guilds to be considered", guildsConfigured.Count);
        }

        foreach (var (gid, gconf) in guildsConfigured)
        {
            // Allow interruptions only in between processing guilds.
            if (token.IsCancellationRequested) return;

            try
            {
                Log.Debug("Iterator arrived at guild {GuildId}", gid);
                // Some more checks before proceeding
                if (Shard.DiscordClient.ConnectionState != ConnectionState.Connected) break; // Quit immediately if disconnected
                var guild = Shard.DiscordClient.GetGuild(gid);
                if (guild is null) continue; // No longer in guild
                var doRoleManipulation = IsRoleUsable(guild, gconf);

                using var db = BotDatabaseContext.New();
                var userRows = await db.UserEntries.AsNoTracking() // manually tracked later as appropriate
                    .Where(u => u.GuildId == gid)
                    .Where(u => cache[gid].Keys.ToHashSet().Contains(u.UserId))
                    .ToListAsync().ConfigureAwait(false);
                Log.Verbose("{GuildId}: {UserConfCount} rows obtained", gid, userRows.Count);
                if (userRows.Count == 0) continue;
                var guildTz = await db.GuildConfigurations
                    .Where(g => g.GuildId == gid)
                    .Select(s => s.GuildTimeZone)
                    .SingleAsync().ConfigureAwait(false);

                // Join cache and database info, sort into buckets
                var items = UserInformation.Consolidate(cache[gid], userRows, guildTz);
                var (starting, ending, skipped) = GetCrossedThresholds(items);

                var run = new List<Task>(3);
                if (starting.Count != 0) run.Add(HandleStartingBirthdaysAsync(guild, gconf, starting, doRoleManipulation));
                if (ending.Count != 0) run.Add(HandleEndingBirthdaysAsync(gconf, ending, doRoleManipulation));
                if (skipped.Count != 0) run.Add(HandleSkippedBirthdaysAsync(gid, skipped));
                await Task.WhenAll(run).ConfigureAwait(false);
            }
            catch (HttpException ex)
            {
                Log.Error(ex, "An error interrupted the processing of guild ID {GuildId}.", gid);
            }
        }
    }

    private static bool IsRoleUsable(SocketGuild guild, GuildConfig config)
    {
        if (!guild.CurrentUser.GuildPermissions.ManageRoles) return false;
        var role = guild.GetRole(config.BirthdayRole ?? 0);
        if (role is null) return false;
        if (role.Position >= guild.CurrentUser.Hierarchy) return false;
        return true;
    }

    private async Task HandleStartingBirthdaysAsync(SocketGuild guild, GuildConfig config,
                                                    IEnumerable<UserInformation> users, bool doRoleManipulation)
    {
        var rest = Shard.DiscordClient.Rest;
        using var db = BotDatabaseContext.New();
        db.AttachRange(users.Select(u => u.DbEntry));
        // The database transaction ensures announcement and role application are either fully complete before recording to database
        // or else records none, ensuring a full retry of all eligible users
        using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);

        var announceList = new List<string>();
        foreach (var u in users)
        {
            if (doRoleManipulation)
            {
                try
                {
                    Log.Verbose("{GuildId} starting: Add role {RoleId} to user {UserId}",
                        config.GuildId, config.BirthdayRole!.Value, u.CacheEntry.UserId);
                    await rest.AddRoleAsync(config.GuildId, u.CacheEntry.UserId, config.BirthdayRole!.Value).ConfigureAwait(false);
                }
                catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMember)
                {
                    // We may learn here that the user is no longer in the guild
                    var cache = Shard.LocalServices.GetRequiredService<UserCache<BotDatabaseContext>>();
                    cache.Invalidate(config.GuildId, u.CacheEntry.UserId);
                    continue;
                }
            }
            if (config.AnnouncePing) announceList.Add($"<@{u.CacheEntry.UserId}>");
            else announceList.Add(u.CacheEntry.FormatName());

            u.DbEntry.LastProcessed = SystemClock.Instance.GetCurrentInstant();
        }
        await AnnounceBirthdaysAsync(config, guild, announceList, Log).ConfigureAwait(false);
        var updateCount = await db.SaveChangesAsync().ConfigureAwait(false);
        await tx.CommitAsync().ConfigureAwait(false);
        Log.Verbose("{GuildId} starting: {UpdateCount} rows updated", config.GuildId, updateCount);
    }

    private async Task HandleEndingBirthdaysAsync(GuildConfig config, IEnumerable<UserInformation> users, bool doRoleManipulation)
    {
        var rest = Shard.DiscordClient.Rest;
        using var db = BotDatabaseContext.New();
        db.AttachRange(users.Select(u => u.DbEntry));

        foreach (var u in users)
        {
            if (doRoleManipulation)
            {
                try
                {
                    Log.Verbose("{GuildId} ending: Remove role {RoleId} on user {UserId}",
                        config.GuildId, config.BirthdayRole!.Value, u.CacheEntry.UserId);
                    await rest.RemoveRoleAsync(config.GuildId, u.CacheEntry.UserId, config.BirthdayRole!.Value).ConfigureAwait(false);
                }
                catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMember)
                {
                    // We may learn here that the user is no longer in the guild
                    var cache = Shard.LocalServices.GetRequiredService<UserCache<BotDatabaseContext>>();
                    cache.Invalidate(config.GuildId, u.CacheEntry.UserId);
                    continue;
                }
                catch (HttpException ex)
                {
                    // TODO Check if issue has been resolved, then remove if appropriate
                    // Still occurring as of 2026-08-07
                    Log.Warning(ex, "Encountered HTTP code {HttpCode} on attempted role removal", Enum.GetName(ex.HttpCode));
                    break;
                }
            }
            u.DbEntry.LastProcessed = SystemClock.Instance.GetCurrentInstant();
        }
        var updateCount = await db.SaveChangesAsync().ConfigureAwait(false);
        Log.Verbose("{GuildId} ending: {UpdateCount} rows updated", config.GuildId, updateCount);
    }

    private async Task HandleSkippedBirthdaysAsync(ulong guildId, IEnumerable<UserInformation> users)
    {
        if (!users.Any()) return;
        using var db = BotDatabaseContext.New();
        db.AttachRange(users.Select(u => u.DbEntry));
        foreach (var u in users)
        {
            u.DbEntry.LastProcessed = SystemClock.Instance.GetCurrentInstant();
        }
        var updateCount = await db.SaveChangesAsync().ConfigureAwait(false);
        Log.Verbose("{GuildId} skips: {UpdateCount} rows updated", guildId, updateCount);
    }

    #endregion

    private static
    (List<UserInformation>, List<UserInformation>, List<UserInformation>)
    GetCrossedThresholds(IEnumerable<UserInformation> items)
    {
        var starting = new List<UserInformation>();
        var ending = new List<UserInformation>();
        var skipped = new List<UserInformation>();

        var currentTime = SystemClock.Instance.GetCurrentInstant();

        var isLeapYear = DateTime.IsLeapYear(DateTimeOffset.UtcNow.Year);
        foreach (var u in items)
        {
            // Avoiding out-of-range operations during relative position calculation...
            var uLastProc = u.DbEntry.LastProcessed;
            if (uLastProc == Instant.MinValue) uLastProc = Instant.FromUnixTimeSeconds(0);

            // Checking relative to current month/day to see when the birthday is/was (year is disregarded)
            var bdayDatePos = u.GetBirthdayRelativePosition(currentTime, isLeapYear);
            // And check where we're located in time compared to the last_processed value (year is used here)
            var lactDatePos = currentTime.ComparePosition(uLastProc, u.Zone);
            if (bdayDatePos == TimePosition.After)
            { // Current day is after the birthday
                if (lactDatePos == TimePosition.Before)
                {
                    // Before -> After: Missed it. Silently update it, move on.
                    skipped.Add(u);
                }
                else if (lactDatePos == TimePosition.During)
                {
                    // During -> After: Birthday is ending.
                    ending.Add(u);
                }
                else
                {
                    // After -> After: Nothing to do.
                }
            }
            else if (bdayDatePos == TimePosition.During)
            { // Current day is the birthday
                if (lactDatePos == TimePosition.Before)
                {
                    // Before -> During: Birthday is starting.
                    starting.Add(u);
                }
                // During -> During: Do nothing.
                // After -> During: Time travel?
            }
            // Else: Current day is before the birthday.
            // Before -> any: Do nothing.
        }
        return (starting, ending, skipped);
    }

    // Made public for the announcement message test feature
    public static async Task AnnounceBirthdaysAsync(GuildConfig settings, SocketGuild g, IEnumerable<string> names, ILogger localLog)
    {
        if (!names.Any()) return;

        localLog.Verbose($"{nameof(AnnounceBirthdaysAsync)} for guild {{GuildId}}: Checking, will quit if unable to continue.", g.Id);
        var c = g.GetTextChannel(settings.AnnouncementChannel ?? 0);
        if (c == null) return;
        if (!c.Guild.CurrentUser.GetPermissions(c).SendMessages) return;

        string announceMsg;
        if (names.Count() == 1)
            announceMsg = settings.AnnounceMessage ?? settings.AnnounceMessagePl ?? Responses.Get(g.PreferredLocale, "defaultSingle");
        else
            announceMsg = settings.AnnounceMessagePl ?? settings.AnnounceMessage ?? Responses.Get(g.PreferredLocale, "defaultMulti");
        announceMsg = announceMsg.TrimEnd();
        if (!announceMsg.Contains("%n")) announceMsg += " %n";

        announceMsg = announceMsg
            .Replace("%n", string.Join(", ", names))
            .Replace("%e", $"@everyone");

        localLog.Verbose($"{nameof(AnnounceBirthdaysAsync)} for guild {{GuildId}}: will attempt in channel {{ChannelId}},"
            + " with {{NameCount}} entries", g.Id, c.Id, names.Count());
        await c.SendMessageAsync(announceMsg).ConfigureAwait(false);
    }
}
