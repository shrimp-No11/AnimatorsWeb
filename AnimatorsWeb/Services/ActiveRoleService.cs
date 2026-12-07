using AnimatorsWeb.Data;
using AnimatorsWeb.Helpers;
using AnimatorsWeb.Models;
using DSharpPlus;
using DSharpPlus.Entities;
using Microsoft.EntityFrameworkCore;

namespace AnimatorsWeb.Services
{
    public class ActiveRoleService
    {
        private readonly AppDbContext _db;
        private readonly DiscordClient _client;
        private readonly ILogger<ActiveRoleService> _logger;

        public ActiveRoleService(
            AppDbContext db,
            DiscordClient client,
            ILogger<ActiveRoleService> logger)
        {
            _db = db;
            _client = client;
            _logger = logger;
        }

        /// <summary>
        /// Полный список участников гильдии (без ботов).
        /// Сначала пробуем REST (обходит кэш), при ошибке откатываемся на кэш.
        /// </summary>
        private async Task<List<DiscordMember>> LoadAllMembersAsync(DiscordGuild guild)
        {
            var members = new List<DiscordMember>();

            try
            {
                await foreach (var member in guild.GetAllMembersAsync())
                {
                    if (!member.IsBot)
                        members.Add(member);
                }

                if (members.Count > 0)
                    return members;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Не удалось получить полный список участников, используем кэш");
            }

            return guild.Members.Values
                .Where(m => !m.IsBot)
                .ToList();
        }

        /// <summary>
        /// Считает, кому нужно выдать/снять роль. Ничего не применяет.
        /// </summary>
        public async Task<ActiveRolePreviewResult> PreviewAsync()
        {
            var result = new ActiveRolePreviewResult();

            var settings = await _db.ActiveRoleSettings.FirstOrDefaultAsync();
            if (settings == null)
            {
                result.Error = "Настройки не сохранены. Заполните страницу и сохраните.";
                return result;
            }

            if (!settings.IsEnabled)
            {
                result.Error = "Функция выключена.";
                return result;
            }

            if (settings.RoleId == 0)
            {
                result.Error = "Не указан ID роли «Актив».";
                return result;
            }

            var guild = _client.Guilds.Values.FirstOrDefault();

            DiscordRole? role = null;
            if (guild != null)
            {
                if (settings.RoleId == 0)
                {
                    result.Error = "Не указан ID роли «Актив».";
                    return result;
                }

                try { role = await guild.GetRoleAsync(settings.RoleId); }
                catch { }
                if (role == null)
                {
                    result.Error = $"Роль с ID {settings.RoleId} не найдена на сервере.";
                    return result;
                }
            }
            else
            {
                // Discord не подключён (например, локальная разработка).
                // Предпросмотр всё равно можно посчитать по данным БД:
                // ники заменяем ID, текущее наличие роли неизвестно.
                result.IsDbOnly = true;
                _logger.LogWarning(
                    "Discord недоступен: предпросмотр роли «Актив» только по данным БД");
            }

            var utcNow = DateTime.UtcNow;
            var mskNow = utcNow.AddHours(3);

            // Готовность к отбиранию: система собрала данные на полное окно оценки.
            // Если включены только ивенты, ждать нечего — данные уже есть в БД.
            int maxWindow = Math.Max(
                settings.MessageEnabled ? settings.MessageWindowDays : 0,
                settings.VoiceEnabled ? settings.VoiceWindowDays : 0);

            var readinessCutoff = DateOnly.FromDateTime(
                mskNow.AddDays(-(maxWindow > 0 ? maxWindow - 1 : 0)));
            var hasOldEnoughData = maxWindow == 0
                || await _db.UserActivities.AnyAsync(a => a.Date <= readinessCutoff);
            result.IsFirstRun = !hasOldEnoughData;

            // === Данные из БД ===
            // Окно "за N дней" включает сегодня и N-1 предыдущих дней.
            var messageCutoff = DateOnly.FromDateTime(mskNow.AddDays(-(settings.MessageWindowDays - 1)));
            var voiceCutoff = DateOnly.FromDateTime(mskNow.AddDays(-(settings.VoiceWindowDays - 1)));
            var eventCutoffUtc = DateTime.SpecifyKind(utcNow.AddDays(-settings.EventWindowDays), DateTimeKind.Utc);

            // Уникальные дни с сообщениями
            Dictionary<ulong, int> messageDays = new();
            if (settings.MessageEnabled)
            {
                messageDays = await _db.UserActivities
                    .Where(a => a.Type == ActivityType.Message && a.Date >= messageCutoff)
                    .GroupBy(a => a.DiscordUserId)
                    .Select(g => new
                    {
                        UserId = g.Key,
                        Count = g.Select(a => a.Date).Distinct().Count()
                    })
                    .ToDictionaryAsync(x => x.UserId, x => x.Count);
            }

            // Уникальные дни с войсом
            Dictionary<ulong, int> voiceDays = new();
            if (settings.VoiceEnabled)
            {
                voiceDays = await _db.UserActivities
                    .Where(a => a.Type == ActivityType.VoiceJoin && a.Date >= voiceCutoff)
                    .GroupBy(a => a.DiscordUserId)
                    .Select(g => new
                    {
                        UserId = g.Key,
                        Count = g.Select(a => a.Date).Distinct().Count()
                    })
                    .ToDictionaryAsync(x => x.UserId, x => x.Count);
            }

            // Участники ивентов за окно: считаем разные ивенты по одному разу
            Dictionary<ulong, int> eventCounts = new();
            if (settings.EventEnabled)
            {
                var recentJams = await _db.AnimJams
                    .Where(j => j.StartDate >= eventCutoffUtc && j.StartDate <= utcNow)
                    .Select(j => new { j.Number, j.EventType })
                    .ToListAsync();

                var recentKeys = recentJams
                    .Select(j => (j.Number, j.EventType))
                    .ToHashSet();

                if (recentKeys.Count > 0)
                {
                    var parts = await _db.Participants
                        .Select(p => new { p.DiscordUserId, p.AnimJamNumber, p.EventType })
                        .ToListAsync();

                    eventCounts = parts
                        .Where(p => recentKeys.Contains((p.AnimJamNumber, p.EventType)))
                        .GroupBy(p => p.DiscordUserId)
                        .ToDictionary(
                            g => g.Key,
                            g => g.Select(p => (p.AnimJamNumber, p.EventType)).Distinct().Count());
                }
            }

            // === Список людей для расчёта ===
            // С Discord берём полный список участников гильдии (REST обходит кэш).
            // Без Discord опираемся только на ID, которые есть в БД.
            var rows = new List<(ulong Id, string Name, bool HasRole, bool HasPassiveRole)>();

            if (guild != null)
            {
                // guild.Members — это кэш DSharpPlus, он заполняется только теми, кто
                // засветился в событиях (войс, сообщения и т.п.). Из-за этого люди,
                // по которым есть активность в БД, могли вообще не попадать в расчёт.
                // Поэтому запрашиваем полный список участников через REST.
                var members = await LoadAllMembersAsync(guild);

                // Страховка: если REST-список почему-то неполный, добавляем всех,
                // по кому есть активность в БД, чтобы их данные не терялись.
                var memberIds = members.Select(m => m.Id).ToHashSet();
                var activityIds = messageDays.Keys
                    .Concat(voiceDays.Keys)
                    .Concat(eventCounts.Keys)
                    .Distinct();

                foreach (var userId in activityIds)
                {
                    if (memberIds.Contains(userId)) continue;

                    try
                    {
                        var member = await guild.GetMemberAsync(userId);
                        if (member != null && !member.IsBot)
                        {
                            members.Add(member);
                            memberIds.Add(userId);
                        }
                    }
                    catch
                    {
                        // участник мог покинуть гильдию — пропускаем
                    }
                }

                foreach (var member in members)
                {
                    rows.Add((
                        member.Id,
                        member.DisplayName ?? member.Username ?? "",
                        member.Roles.Any(r => r.Id == settings.RoleId),
                        member.Roles.Any(r => r.Id == Roles.PassiveRoleId)));
                }
            }
            else
            {
                // ID, по которым в БД есть хоть какая-то активность за окна.
                var ids = messageDays.Keys
                    .Concat(voiceDays.Keys)
                    .Concat(eventCounts.Keys)
                    .Distinct()
                    .ToList();

                // Ники из заявок на ивенты — чтобы вместо голых ID было что-то читаемое.
                var participantNames = await _db.Participants
                    .Select(p => new { p.Id, p.DiscordUserId, p.DisplayName })
                    .ToListAsync();

                var nameMap = participantNames
                    .Where(p => !string.IsNullOrWhiteSpace(p.DisplayName))
                    .GroupBy(p => p.DiscordUserId)
                    .ToDictionary(
                        g => g.Key,
                        g => g.OrderByDescending(p => p.Id).First().DisplayName);

                foreach (var id in ids)
                {
                    var name = nameMap.TryGetValue(id, out var found) && !string.IsNullOrWhiteSpace(found)
                        ? $"{found} ({id})"
                        : id.ToString();

                    rows.Add((id, name, false, false));
                }
            }

            result.TotalMembers = rows.Count;

            foreach (var (userId, displayName, hasRole, hasPassiveRole) in rows)
            {
                var messageOk = settings.MessageEnabled
                    && messageDays.GetValueOrDefault(userId) >= Math.Max(1, settings.MessageDaysRequired);

                var voiceOk = settings.VoiceEnabled
                    && voiceDays.GetValueOrDefault(userId) >= Math.Max(1, settings.VoiceDaysRequired);

                var eventOk = settings.EventEnabled
                    && eventCounts.GetValueOrDefault(userId) >= Math.Max(1, settings.EventRequired);

                var shouldHaveRole = (messageOk || voiceOk || eventOk) && !hasPassiveRole;

                ActiveRoleAction action;
                if (shouldHaveRole && !hasRole) action = ActiveRoleAction.Grant;
                else if (!shouldHaveRole && hasRole)
                {
                    // Первый прогон: не снимаем
                    action = result.IsFirstRun ? ActiveRoleAction.NoChange : ActiveRoleAction.Revoke;
                }
                else action = ActiveRoleAction.NoChange;

                switch (action)
                {
                    case ActiveRoleAction.Grant: result.WillGrant++; break;
                    case ActiveRoleAction.Revoke: result.WillRevoke++; break;
                    default: result.NoChange++; break;
                }

                var reasons = new List<string>();
                if (messageOk)
                    reasons.Add($"сообщения: {messageDays.GetValueOrDefault(userId)}/{Math.Max(1, settings.MessageDaysRequired)} за {settings.MessageWindowDays} д.");
                if (voiceOk)
                    reasons.Add($"войс: {voiceDays.GetValueOrDefault(userId)}/{Math.Max(1, settings.VoiceDaysRequired)} за {settings.VoiceWindowDays} д.");
                if (eventOk)
                    reasons.Add($"ивенты: {eventCounts.GetValueOrDefault(userId)}/{Math.Max(1, settings.EventRequired)} за {settings.EventWindowDays} д.");

                result.Items.Add(new ActiveRolePreviewItem
                {
                    DiscordUserId = userId,
                    DisplayName = displayName,
                    Action = action,
                    HasRoleNow = hasRole,
                    ShouldHaveRole = shouldHaveRole,
                    MessageCondition = messageOk,
                    VoiceCondition = voiceOk,
                    EventCondition = eventOk,
                    MessageDays = messageDays.GetValueOrDefault(userId),
                    VoiceDays = voiceDays.GetValueOrDefault(userId),
                    EventCount = eventCounts.GetValueOrDefault(userId),
                    HasPassiveRole = hasPassiveRole,
                    Reason = hasPassiveRole
                        ? "есть роль «Пассив»"
                        : (reasons.Count > 0 ? string.Join("; ", reasons) : "ни одно условие не выполняется")
                });
            }

            result.Success = true;
            return result;
        }

        /// <summary>
        /// Применяет изменения к Discord и обновляет LastCheckUtc.
        /// Пересчитывает заново — что preview показал, то и применится (с точностью до свежих данных).
        /// </summary>
        public async Task<ActiveRolePreviewResult> ApplyAsync()
        {
            var result = await PreviewAsync();
            if (!result.Success) return result;

            var settings = await _db.ActiveRoleSettings.FirstOrDefaultAsync();
            if (settings == null) return result;

            var guild = _client.Guilds.Values.FirstOrDefault();
            if (guild == null || result.IsDbOnly)
            {
                result.Success = false;
                result.Error = "Discord не подключён — изменение ролей недоступно, только предпросмотр.";
                return result;
            }

            DiscordRole? role = null;
            try { role = await guild.GetRoleAsync(settings.RoleId); }
            catch { }
            if (role == null)
            {
                result.Success = false;
                result.Error = "Роль не найдена на сервере.";
                return result;
            }

            int granted = 0, revoked = 0, errors = 0;

            foreach (var item in result.Items)
            {
                if (item.Action == ActiveRoleAction.NoChange) continue;

                try
                {
                    var member = await guild.GetMemberAsync(item.DiscordUserId);
                    if (member == null) continue;

                    if (item.Action == ActiveRoleAction.Grant)
                    {
                        if (!member.Roles.Any(r => r.Id == role.Id))
                        {
                            await member.GrantRoleAsync(role);
                            granted++;
                        }
                    }
                    else if (item.Action == ActiveRoleAction.Revoke)
                    {
                        if (member.Roles.Any(r => r.Id == role.Id))
                        {
                            await member.RevokeRoleAsync(role);
                            revoked++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors++;
                    _logger.LogWarning(ex, "Active role apply failed for {UserId}", item.DiscordUserId);
                }

                await Task.Delay(500);
            }

            settings.LastCheckUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            _logger.LogInformation(
                "Active role apply complete: granted {Granted}, revoked {Revoked}, errors {Errors}",
                granted, revoked, errors);

            return result;
        }

        public static DateOnly GetCleanupCutoff(ActiveRoleSettings settings)
        {
            int maxWindow = Math.Max(
                settings.MessageEnabled ? settings.MessageWindowDays : 0,
                settings.VoiceEnabled ? settings.VoiceWindowDays : 0);

            int keepDays = maxWindow + 30;
            var mskNow = DateTime.UtcNow.AddHours(3);
            return DateOnly.FromDateTime(mskNow.AddDays(-keepDays));
        }
    }
}