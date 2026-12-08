using AnimatorsWeb.Models;
using AnimatorsWeb.Services;
using DSharpPlus;
using DSharpPlus.Entities;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public class DiscordMessageService
{
    private readonly DiscordClient _client;
    private readonly IConfiguration _config;
    public const ulong WinnerRoleId = 1273218724585013278;
    private readonly IWebHostEnvironment _env;

    public DiscordMessageService(DiscordClient client, IConfiguration config, IWebHostEnvironment env)
    {
        _client = client;
        _config = config;
        _env = env;
    }

    public async Task SendMessageAsync(ulong channelId, string message)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        await channel.SendMessageAsync(message);
    }
    public async Task ResetAndGrantRoleAsync(ulong guildId, ulong roleId, IEnumerable<ulong> winnerUserIds)
    {
        if (roleId == 0) return;

        var guild = await _client.GetGuildAsync(guildId);
        if (guild == null)
        {
            Console.WriteLine($"Гильдия {guildId} не найдена");
            return;
        }

        var role = await guild.GetRoleAsync(roleId);
        if (role == null)
        {
            Console.WriteLine($"Роль {roleId} не найдена");
            return;
        }

        // === Забираем роль у всех, у кого она есть ===
        var membersWithRole = guild.Members.Values
            .Where(m => m.Roles.Any(r => r.Id == roleId))
            .ToList();

        foreach (var member in membersWithRole)
        {
            try
            {
                await member.RevokeRoleAsync(role);
                await Task.Delay(200);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Не удалось снять роль у {member.Username}: {ex.Message}");
            }
        }

        // === Выдаём новым победителям ===
        var uniqueIds = winnerUserIds.Where(id => id != 0).Distinct().ToList();

        foreach (var userId in uniqueIds)
        {
            try
            {
                var member = await guild.GetMemberAsync(userId);
                if (member == null) continue;
                if (member.Roles.Any(r => r.Id == roleId)) continue;

                await member.GrantRoleAsync(role);
                await Task.Delay(200);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Не удалось выдать роль {userId}: {ex.Message}");
            }
        }

        Console.WriteLine($"Роль победителей обновлена: снята у {membersWithRole.Count}, выдана {uniqueIds.Count}");
    }
    public async Task<ulong> SendThemePollAsync(
    ulong channelId, int eventNumber, List<string> themes,
    AnimatorsWeb.Models.EventType eventType, bool allowMulti = false, string? question = null)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var label = eventType == AnimatorsWeb.Models.EventType.ArtJam ? "АртДжема" : "аниджема";

        var poll = new DiscordPollBuilder()
            .WithQuestion(string.IsNullOrWhiteSpace(question)
                ? $"Голосование за тему {label} #{eventNumber}"
                : question)
            .WithDuration(24)
            .AsMultipleChoice(allowMulti);

        foreach (var theme in themes.Take(10))
            poll.AddOption(theme);

        var builder = new DiscordMessageBuilder().WithPoll(poll);
        var message = await builder.SendAsync(channel);

        return message.Id;
    }
    public async Task<DiscordPoll?> GetPollResultAsync(ulong channelId, ulong messageId)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null) return null;

        var message = await channel.GetMessageAsync(messageId);
        return message?.Poll; // в 5.x poll-объект
    }
    public async Task<ulong> SendAnnouncementAsync(ulong channelId, string text, IEnumerable<ulong>? roleIds = null)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var builder = new DiscordMessageBuilder().WithContent(text);

        if (roleIds != null)
        {
            var mentions = roleIds
                .Where(id => id != 0)
                .Select(id => (IMention)new RoleMention(id))
                .ToArray();

            if (mentions.Length > 0)
                builder.WithAllowedMentions(mentions);
        }

        var message = await builder.SendAsync(channel);
        return message.Id;
    }

    public async Task<string?> GetWinningThemeViaRestAsync(ulong channelId, ulong messageId)
    {
        using var http = new HttpClient();
        var token = _config["Discord:BotToken"];
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", token);

        var url = $"https://discord.com/api/v10/channels/{channelId}/messages/{messageId}";
        var json = await http.GetStringAsync(url);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("poll", out var pollEl)) return null;
        if (!pollEl.TryGetProperty("results", out var resultsEl)) return null;
        if (!resultsEl.TryGetProperty("answer_counts", out var countsEl)) return null;

        // Сопоставляем answer_id с текстом варианта
        var answerTexts = new Dictionary<int, string>();
        foreach (var a in pollEl.GetProperty("answers").EnumerateArray())
        {
            int id = a.GetProperty("answer_id").GetInt32();
            string text = a.GetProperty("poll_media").GetProperty("text").GetString() ?? "";
            answerTexts[id] = text;
        }

        int bestId = -1;
        int bestCount = -1;
        bool tie = false;

        foreach (var c in countsEl.EnumerateArray())
        {
            int id = c.GetProperty("id").GetInt32();
            int count = c.GetProperty("count").GetInt32();

            if (count > bestCount)
            {
                bestCount = count;
                bestId = id;
                tie = false;
            }
            else if (count == bestCount)
            {
                tie = true;
            }
        }

        if (tie || bestId == -1) return null;
        return answerTexts.GetValueOrDefault(bestId);
    }
    public class ParticipantInfo
    {
        public ulong UserId { get; set; }
        public string DisplayName { get; set; } = "";
        public string WorkUrl { get; set; } = "";
        public string MessageUrl { get; set; } = "";
        public ulong MessageId { get; set; }
        public ulong ChannelId { get; set; }
    }

    public List<(ulong Id, string Name)> GetAllGuildMembers()
    {
        var guild = _client.Guilds.Values.FirstOrDefault();
        if (guild == null) return new List<(ulong, string)>();

        return guild.Members.Values
            .Where(m => !m.IsBot)
            .Select(m => (m.Id, string.IsNullOrEmpty(m.DisplayName) ? m.Username : m.DisplayName))
            .OrderBy(x => x.Item2)
            .ToList();
    }
    public async Task<List<ParticipantInfo>> CollectParticipantsAsync(
    ulong channelId, DateTime startUtc)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null) return new List<ParticipantInfo>();

        var participants = new List<ParticipantInfo>();
        var seen = new HashSet<(ulong UserId, string WorkUrl)>();

        var cutoff = new DateTimeOffset(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc));
        var guild = _client.Guilds.Values.FirstOrDefault();

        var messages = new List<DiscordMessage>();
        await foreach (var msg in channel.GetMessagesAsync(100))
        {
            messages.Add(msg);
        }

        var ordered = messages.OrderBy(m => m.Timestamp).ToList();

        // === Первый проход: авторы работ ===
        foreach (var msg in ordered)
        {
            if (msg.Timestamp < cutoff) continue;
            bool isOurBot = msg.Author.Id == _client.CurrentUser.Id;
            if (msg.Author.IsBot && !isOurBot) continue;

            string workUrl = ExtractWorkUrl(msg);
            if (string.IsNullOrEmpty(workUrl)) continue;

            // Дедуп: один и тот же человек + одна и та же работа = одна запись
            if (!seen.Add((msg.Author.Id, workUrl))) continue;

            string messageUrl = msg.JumpLink?.ToString() ?? "";
            string displayName = await ResolveDisplayNameAsync(guild, msg.Author.Id, msg.Author.Username);

            participants.Add(new ParticipantInfo
            {
                UserId = msg.Author.Id,
                DisplayName = displayName,
                WorkUrl = workUrl,
                MessageUrl = messageUrl,
                MessageId = msg.Id,
                ChannelId = channelId
            });
        }

        // === Второй проход: соавторы по упоминаниям ===
        foreach (var msg in ordered)
        {
            if (msg.Timestamp < cutoff) continue;
            bool isOurBot = msg.Author.Id == _client.CurrentUser.Id;
            if (msg.Author.IsBot && !isOurBot) continue;

            var mentionedIds = GetMentionedUserIds(msg.Content);
            if (mentionedIds.Count == 0) continue;

            string workUrl = ExtractWorkUrl(msg);
            if (string.IsNullOrEmpty(workUrl)) continue;

            string messageUrl = msg.JumpLink?.ToString() ?? "";

            foreach (var userId in mentionedIds)
            {
                if (userId == msg.Author.Id) continue;
                if (!seen.Add((userId, workUrl))) continue;

                DiscordUser? user = null;
                try { user = await _client.GetUserAsync(userId); } catch { }
                if (user == null || user.IsBot) continue;

                string displayName = await ResolveDisplayNameAsync(guild, userId, user.Username);

                participants.Add(new ParticipantInfo
                {
                    UserId = userId,
                    DisplayName = displayName,
                    WorkUrl = workUrl,
                    MessageUrl = messageUrl,
                    MessageId = msg.Id,
                    ChannelId = channelId
                });
            }
        }

        Console.WriteLine($"Собрано участников: {participants.Count}");
        return participants;
    }

    private static string ExtractWorkUrl(DiscordMessage msg)
    {
        if (msg.Attachments?.Any() == true)
            return msg.Attachments.First().Url?.ToString() ?? "";

        if (msg.Embeds?.Any() == true)
            return msg.Embeds.First().Url?.ToString() ?? "";

        if (msg.Content?.Contains("http") == true)
        {
            var words = msg.Content.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return words.FirstOrDefault(w => w.StartsWith("http")) ?? "";
        }

        return "";
    }

    private static async Task<string> ResolveDisplayNameAsync(DiscordGuild? guild, ulong userId, string fallback)
    {
        if (guild == null) return fallback;
        try
        {
            var member = await guild.GetMemberAsync(userId);
            if (member != null && !string.IsNullOrEmpty(member.DisplayName))
                return member.DisplayName;
        }
        catch { }
        return fallback;
    }

    private static List<ulong> GetMentionedUserIds(string content)
    {
        var result = new List<ulong>();
        if (string.IsNullOrEmpty(content)) return result;

        foreach (Match m in Regex.Matches(content, @"<@!?(\d+)>"))
        {
            if (ulong.TryParse(m.Groups[1].Value, out var id))
                result.Add(id);
        }
        return result;
    }
    private string FormatMention(string displayName, List<ParticipantInfo> participants)
    {
        var info = participants.FirstOrDefault(p => p.DisplayName == displayName);
        if (info != null && info.UserId != 0)
            return $"<@{info.UserId}>"; // правильное упоминание
        return "@" + displayName; // fallback, если ID нет
    }
    public async Task<ulong> SendMessageWithMentionsAsync(ulong channelId, string content, IEnumerable<ulong> userIds)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var mentions = userIds
            .Where(id => id != 0)
            .Select(id => (IMention)new UserMention(id))
            .ToArray();

        var builder = new DiscordMessageBuilder()
            .WithContent(content);

        if (mentions.Length > 0)
            builder.WithAllowedMentions(mentions);

        var message = await builder.SendAsync(channel);
        return message.Id;
    }
    public async Task<ulong> SendCustomPollAsync(
    ulong channelId, string question, List<string> options, int durationHours, bool allowMulti = false)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        if (string.IsNullOrWhiteSpace(question))
            throw new InvalidOperationException("Не задан вопрос опроса — проверьте заголовок голосования.");
        if (options == null || options.Count < 2)
            throw new InvalidOperationException("Для опроса нужно минимум 2 варианта ответа.");

        // Discord: вопрос до 300 символов, ответ до 100, всего до 10 ответов.
        var safeQuestion = question.Length <= 300 ? question : question[..300];
        var safeOptions = options.Take(10)
            .Select(o => string.IsNullOrWhiteSpace(o)
                ? "—"
                : (o.Length <= 100 ? o : o[..100]))
            .ToList();

        var poll = new DiscordPollBuilder()
            .WithQuestion(safeQuestion)
            .WithDuration(durationHours)
            .AsMultipleChoice(allowMulti);

        foreach (var opt in safeOptions)
            poll.AddOption(opt);

        var builder = new DiscordMessageBuilder().WithPoll(poll);
        var message = await builder.SendAsync(channel);

        return message.Id;
    }

    public class PollAnswerResult
    {
        public int AnswerId { get; set; }
        public int Count { get; set; }
        public string Text { get; set; } = "";
    }

    public class PollResults
    {
        public List<PollAnswerResult> Answers { get; set; } = new();
    }

    // Получает результаты опроса (answer_counts + тексты ответов)
    public async Task<PollResults?> GetPollResultsAsync(ulong channelId, ulong messageId)
    {
        using var http = new HttpClient();
        var token = _config["Discord:BotToken"];
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", token);

        var url = $"https://discord.com/api/v10/channels/{channelId}/messages/{messageId}";
        var json = await http.GetStringAsync(url);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("poll", out var pollEl)) return null;

        var result = new PollResults();

        // Тексты вариантов
        var texts = new Dictionary<int, string>();
        foreach (var a in pollEl.GetProperty("answers").EnumerateArray())
        {
            int id = a.GetProperty("answer_id").GetInt32();
            string text = a.GetProperty("poll_media").GetProperty("text").GetString() ?? "";
            texts[id] = text;
        }

        // Счётчики голосов (могут отсутствовать, если опрос ещё идёт)
        if (pollEl.TryGetProperty("results", out var resultsEl) &&
            resultsEl.TryGetProperty("answer_counts", out var countsEl))
        {
            foreach (var c in countsEl.EnumerateArray())
            {
                int id = c.GetProperty("id").GetInt32();
                int count = c.GetProperty("count").GetInt32();
                result.Answers.Add(new PollAnswerResult
                {
                    AnswerId = id,
                    Count = count,
                    Text = texts.GetValueOrDefault(id, "")
                });
            }
        }

        return result;
    }

    // Получает список user_id, проголосовавших за конкретный ответ
    public async Task<List<ulong>> GetVotersAsync(ulong channelId, ulong messageId, int answerId)
    {
        using var http = new HttpClient();
        var token = _config["Discord:BotToken"];
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", token);

        var url = $"https://discord.com/api/v10/channels/{channelId}/polls/{messageId}/answers/{answerId}";
        var json = await http.GetStringAsync(url);

        using var doc = JsonDocument.Parse(json);
        var voters = new List<ulong>();

        if (doc.RootElement.TryGetProperty("users", out var usersEl))
        {
            foreach (var u in usersEl.EnumerateArray())
            {
                if (u.TryGetProperty("id", out var idEl) &&
                    ulong.TryParse(idEl.GetString(), out ulong id))
                {
                    voters.Add(id);
                }
            }
        }

        return voters;
    }

    // Отправляет сообщение с текстом и списком медиа-ссылок (по одному на строку)
    public async Task SendWinnersAnnouncementAsync(ulong channelId, string text)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        await channel.SendMessageAsync(text);
    }
    public async Task<ulong?> FindUserIdByDisplayNameAsync(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;

        var guild = _client.Guilds.Values.FirstOrDefault();
        if (guild == null) return null;

        var trimmed = displayName.Trim();

        // 1. Точное совпадение по DisplayName (серверный ник)
        var member = guild.Members.Values.FirstOrDefault(m =>
            string.Equals(m.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
        if (member != null) return member.Id;

        // 2. Точное совпадение по Username (глобальный)
        member = guild.Members.Values.FirstOrDefault(m =>
            string.Equals(m.Username, trimmed, StringComparison.OrdinalIgnoreCase));
        if (member != null) return member.Id;

        // 3. Частичное совпадение (начинается с ...), если точного нет
        member = guild.Members.Values.FirstOrDefault(m =>
            m.DisplayName.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase));
        if (member != null) return member.Id;

        return null;
    }
    public ulong? FindUserIdByDisplayName(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;

        var guild = _client.Guilds.Values.FirstOrDefault();
        if (guild == null) return null;

        var trimmed = displayName.Trim();

        // 1. Точное совпадение по DisplayName (серверный ник)
        var member = guild.Members.Values.FirstOrDefault(m =>
            string.Equals(m.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
        if (member != null) return member.Id;

        // 2. Точное совпадение по Username (глобальный)
        member = guild.Members.Values.FirstOrDefault(m =>
            string.Equals(m.Username, trimmed, StringComparison.OrdinalIgnoreCase));
        if (member != null) return member.Id;

        // 3. Частичное совпадение — ник начинается с введённого текста
        member = guild.Members.Values.FirstOrDefault(m =>
            m.DisplayName.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase));
        if (member != null) return member.Id;

        return null;
    }

    private static readonly string[] AttachmentExtensions =
    { ".mp4", ".gif", ".webm", ".mov", ".png", ".jpg", ".jpeg", ".webp", ".avif" };

    public static bool IsAttachmentUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var lower = url.ToLowerInvariant();
        return AttachmentExtensions.Any(ext => lower.Contains(ext));
    }

    public static string GetFileNameFromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            var name = Path.GetFileName(uri.AbsolutePath);
            if (string.IsNullOrEmpty(name)) return "work.mp4";
            return Uri.UnescapeDataString(name);
        }
        catch
        {
            return "work.mp4";
        }
    }

    // Путь без query-строки: подписанные CDN-ссылки Discord меняются (?ex=…&hm=…),
    // а путь к файлу остаётся тем же. Удобно для сравнения «одна ли это работа».
    public static string GetUrlPath(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var trimmed = url.Trim();
        var q = trimmed.IndexOf('?');
        if (q >= 0) trimmed = trimmed.Substring(0, q);
        return trimmed.TrimEnd('/');
    }

    // Скачивает файл в память. Возвращает null, если файл слишком большой или произошла ошибка.
    public async Task<Stream?> DownloadFileAsync(string url)
    {
        try
        {
            using var http = new HttpClient();
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            // Лимит зависит от уровня бустов сервера, а не от старого «10 МБ для ботов».
            if (response.Content.Headers.ContentLength > GetMaxFileSizeBytes())
                return null;

            var memory = new MemoryStream();
            await response.Content.CopyToAsync(memory);
            memory.Position = 0;
            return memory;
        }
        catch
        {
            return null;
        }
    }

    // Отправляет сообщение с текстом, опциональным вложением и упоминаниями
    public async Task<ulong> SendMessageWithFileAndMentionsAsync(
        ulong channelId,
        string content,
        string? fileName,
        Stream? fileStream,
        IEnumerable<ulong> userIds)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var mentions = userIds
            .Where(id => id != 0)
            .Select(id => (IMention)new UserMention(id))
            .ToArray();

        var builder = new DiscordMessageBuilder().WithContent(content);

        if (fileStream != null && !string.IsNullOrEmpty(fileName))
            builder.AddFile(fileName, fileStream);

        if (mentions.Length > 0)
            builder.WithAllowedMentions(mentions);

        var message = await builder.SendAsync(channel);
        return message.Id;
    }
    public async Task SendMessageWithFilesAsync(
    ulong channelId, string content, IEnumerable<(string FileName, Stream Stream)> files)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var builder = new DiscordMessageBuilder().WithContent(content ?? "");

        foreach (var f in files)
            builder.AddFile(f.FileName, f.Stream);

        await builder.SendAsync(channel);
    }
    /// <summary>
    /// Возвращает максимальный размер одного файла в байтах для текущего сервера.
    /// Основано на уровне буста (PremiumTier).
    /// </summary>
    public long GetMaxFileSizeBytes()
    {
        var guild = _client.Guilds.Values.FirstOrDefault();
        if (guild == null) return 20_000_000;

        return guild.PremiumTier switch
        {
            DiscordPremiumTier.Tier_3 => 100_000_000,   // 100 МБ
            DiscordPremiumTier.Tier_2 => 50_000_000,    // 50 МБ
            DiscordPremiumTier.Tier_1 => 20_000_000,    // 20 МБ
            _ => 20_000_000                              // (без бустов)
        };
    }

    public int GetMaxFileSizeMb() => (int)(GetMaxFileSizeBytes() / 1_000_000);
    // Возвращает множество уникальных user_id, поставивших реакции на сообщение
    public async Task<HashSet<ulong>> GetUniqueReactorsAsync(ulong channelId, ulong messageId)
    {
        var reactors = new HashSet<ulong>();

        using var http = new HttpClient();
        var token = _config["Discord:BotToken"];
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", token);

        // 1. Получаем список эмодзи из сообщения
        var messageUrl = $"https://discord.com/api/v10/channels/{channelId}/messages/{messageId}";
        string messageJson;

        try
        {
            var response = await http.GetAsync(messageUrl);
            if (!response.IsSuccessStatusCode) return reactors;
            messageJson = await response.Content.ReadAsStringAsync();
        }
        catch
        {
            return reactors;
        }

        using var msgDoc = JsonDocument.Parse(messageJson);
        if (!msgDoc.RootElement.TryGetProperty("reactions", out var reactionsArr))
            return reactors;

        var emojis = new List<string>();
        foreach (var r in reactionsArr.EnumerateArray())
        {
            if (!r.TryGetProperty("emoji", out var emojiEl)) continue;

            string? emojiId = null;
            if (emojiEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                emojiId = idEl.GetString();

            string name = emojiEl.TryGetProperty("name", out var nameEl)
                ? nameEl.GetString() ?? ""
                : "";

            if (!string.IsNullOrEmpty(emojiId))
                emojis.Add($"{name}:{emojiId}");
            else
                emojis.Add(Uri.EscapeDataString(name));
        }

        // 2. Для каждого эмодзи получаем список пользователей
        foreach (var emoji in emojis)
        {
            string? after = null;
            int safetyCounter = 0;

            while (true)
            {
                if (safetyCounter++ > 50) break; // защита

                var url = $"https://discord.com/api/v10/channels/{channelId}/messages/{messageId}/reactions/{emoji}?limit=100";
                if (after != null) url += $"&after={after}";

                HttpResponseMessage response;
                try
                {
                    response = await http.GetAsync(url);
                    if (!response.IsSuccessStatusCode) break;
                }
                catch { break; }

                var json = await response.Content.ReadAsStringAsync();
                using var usersDoc = JsonDocument.Parse(json);
                if (usersDoc.RootElement.ValueKind != JsonValueKind.Array) break;

                int count = 0;
                ulong lastId = 0;

                foreach (var u in usersDoc.RootElement.EnumerateArray())
                {
                    if (u.TryGetProperty("id", out var idEl) &&
                        ulong.TryParse(idEl.GetString(), out ulong uid))
                    {
                        bool isBot = u.TryGetProperty("bot", out var botEl) && botEl.GetBoolean();
                        if (!isBot)
                            reactors.Add(uid);

                        lastId = uid;
                        count++;
                    }
                }

                if (count < 100) break;

                string newAfter = lastId.ToString();
                if (after == newAfter) break; // защита от зацикливания
                after = newAfter;
            }
        }

        return reactors;
    }
    public async Task<string?> GetFreshAttachmentUrlAsync(
        ulong channelId, ulong messageId, string? preferredUrl = null)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null) return null;

        var message = await channel.GetMessageAsync(messageId);
        if (message == null) return null;

        // 1. Обычное вложение. Если известно, какая именно работа нужна,
        // выбираем вложение с тем же именем/путём (в сообщении их может быть несколько).
        var attachments = message.Attachments?
            .Where(a => a.Url != null)
            .ToList() ?? new List<DiscordAttachment>();

        if (attachments.Count > 0)
        {
            DiscordAttachment? chosen = null;

            if (!string.IsNullOrWhiteSpace(preferredUrl))
            {
                var preferredName = GetFileNameFromUrl(preferredUrl);
                var preferredPath = GetUrlPath(preferredUrl);

                chosen = attachments.FirstOrDefault(a =>
                             string.Equals(a.FileName, preferredName, StringComparison.OrdinalIgnoreCase))
                         ?? attachments.FirstOrDefault(a =>
                             string.Equals(GetUrlPath(a.Url.ToString()), preferredPath, StringComparison.OrdinalIgnoreCase));
            }

            chosen ??= attachments[0];

            var s = chosen.Url.ToString();
            if (!string.IsNullOrEmpty(s)) return s;
        }

        // 2. Embed image (GIF из Tenor/Giphy и т.п.)
        var embed = message.Embeds?.FirstOrDefault();
        if (embed != null)
        {
            var img = embed.Image?.Url;
            if (img != null)
            {
                var s = img.ToString();
                if (!string.IsNullOrEmpty(s)) return s;
            }

            var thumb = embed.Thumbnail?.Url;
            if (thumb != null)
            {
                var s = thumb.ToString();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }

        return null;
    }


    public async Task<ulong> SendRoleMentionsAsync(ulong channelId, IEnumerable<ulong> roleIds, string message = "")
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var mentions = roleIds
            .Where(id => id != 0)
            .Select(id => (IMention)new RoleMention(id))
            .ToArray();

        var content = string.IsNullOrWhiteSpace(message)
            ? string.Join(" ", roleIds.Select(id => $"<@&{id}>"))
            : message;

        var builder = new DiscordMessageBuilder().WithContent(content);

        if (mentions.Length > 0)
            builder.WithAllowedMentions(mentions);

        var msg = await builder.SendAsync(channel);
        return msg.Id;
    }



    // Отправляет или редактирует сообщения с правилами.
    // Возвращает список ID всех сообщений в порядке отправки.
    public async Task<List<ulong>> PublishRulesAsync(
        ulong channelId, string content, List<ulong>? existingMessageIds = null)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var chunks = SplitIntoChunks(content, RulesConstants.MaxMessageLength);
        var resultIds = new List<ulong>();

        existingMessageIds ??= new List<ulong>();

        for (int i = 0; i < chunks.Count; i++)
        {
            ulong msgId;

            if (i < existingMessageIds.Count)
            {
                // Редактируем существующее
                var msg = await channel.GetMessageAsync(existingMessageIds[i]);
                if (msg != null)
                {
                    await msg.ModifyAsync(chunks[i]);
                    msgId = msg.Id;
                }
                else
                {
                    var newMsg = await channel.SendMessageAsync(chunks[i]);
                    msgId = newMsg.Id;
                }
            }
            else
            {
                // Создаём новое
                var newMsg = await channel.SendMessageAsync(chunks[i]);
                msgId = newMsg.Id;
            }

            resultIds.Add(msgId);
        }

        // Если старых сообщений было больше — удаляем лишние
        for (int i = chunks.Count; i < existingMessageIds.Count; i++)
        {
            try
            {
                var msg = await channel.GetMessageAsync(existingMessageIds[i]);
                if (msg != null) await msg.DeleteAsync();
            }
            catch { }
        }

        return resultIds;
    }

    public class RulesChunk
    {
        public string Text { get; set; } = "";
        public List<AnimatorsWeb.Models.RuleAttachment> Files { get; set; } = new();
    }

    /// <summary>
    /// Публикует правила по готовым чанкам (разделы уже сгруппированы).
    /// Файлы берутся из wwwroot/uploads/rules/{StoredName}.
    /// Если у чанка есть файлы — сообщение пересоздаётся (Discord не позволяет добавлять файлы в существующее сообщение).
    /// </summary>
    public async Task<List<ulong>> PublishRulesChunksWithFilesAsync(
        ulong channelId,
        List<RulesChunk> chunks,
        List<ulong>? existingMessageIds = null)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var resultIds = new List<ulong>();
        existingMessageIds ??= new List<ulong>();

        for (int i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            ulong msgId;

            // Открываем стримы файлов
            var streams = new List<(string FileName, Stream Stream)>();
            try
            {
                foreach (var f in chunk.Files)
                {
                    var path = Path.Combine(_env.WebRootPath, "uploads", "rules", f.StoredName);
                    if (!System.IO.File.Exists(path)) continue;
                    streams.Add((f.FileName, System.IO.File.OpenRead(path)));
                }

                bool hasFiles = streams.Count > 0;
                bool hasOld = i < existingMessageIds.Count && existingMessageIds[i] != 0;

                if (hasOld)
                {
                    var oldMsg = await channel.GetMessageAsync(existingMessageIds[i]);

                    if (oldMsg != null)
                    {
                        if (hasFiles)
                        {
                            // С файлами — пересоздаём
                            await oldMsg.DeleteAsync();
                            var newMsg = await SendChunkAsync(channel, chunk.Text, streams);
                            msgId = newMsg.Id;
                        }
                        else
                        {
                            // Только текст — редактируем
                            await oldMsg.ModifyAsync(chunk.Text);
                            msgId = oldMsg.Id;
                        }
                    }
                    else
                    {
                        var newMsg = await SendChunkAsync(channel, chunk.Text, streams);
                        msgId = newMsg.Id;
                    }
                }
                else
                {
                    var newMsg = await SendChunkAsync(channel, chunk.Text, streams);
                    msgId = newMsg.Id;
                }
            }
            finally
            {
                foreach (var s in streams) s.Stream.Dispose();
            }

            resultIds.Add(msgId);
        }

        // Удалить лишние старые сообщения
        for (int i = chunks.Count; i < existingMessageIds.Count; i++)
        {
            try
            {
                var msg = await channel.GetMessageAsync(existingMessageIds[i]);
                if (msg != null) await msg.DeleteAsync();
            }
            catch { }
        }

        return resultIds;
    }

    private async Task<DiscordMessage> SendChunkAsync(
        DiscordChannel channel, string text, List<(string FileName, Stream Stream)> files)
    {
        var builder = new DiscordMessageBuilder().WithContent(text ?? "");
        foreach (var f in files) builder.AddFile(f.FileName, f.Stream);
        return await builder.SendAsync(channel);
    }

    // Разбивает текст на куски по maxLen, не разрезая слова/строки
    private static List<string> SplitIntoChunks(string text, int maxLen)
    {
        var chunks = new List<string>();
        if (string.IsNullOrEmpty(text)) return chunks;

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var current = new System.Text.StringBuilder();

        foreach (var line in lines)
        {
            // Если строка сама больше maxLen — режем её жёстко
            if (line.Length > maxLen)
            {
                if (current.Length > 0)
                {
                    chunks.Add(current.ToString().TrimEnd());
                    current.Clear();
                }

                for (int i = 0; i < line.Length; i += maxLen)
                {
                    int len = Math.Min(maxLen, line.Length - i);
                    chunks.Add(line.Substring(i, len));
                }
                continue;
            }

            // Если добавление строки превысит лимит — закрываем текущий чанк
            if (current.Length + line.Length + 1 > maxLen)
            {
                chunks.Add(current.ToString().TrimEnd());
                current.Clear();
            }

            if (current.Length > 0) current.Append('\n');
            current.Append(line);
        }

        if (current.Length > 0)
            chunks.Add(current.ToString().TrimEnd());

        return chunks;
    }

    // Ставит реакцию ✅ под сообщением
    public async Task AddAcceptReactionAsync(ulong channelId, ulong messageId)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null) return;

        var msg = await channel.GetMessageAsync(messageId);
        if (msg == null) return;

        await msg.CreateReactionAsync(DiscordEmoji.FromUnicode(RulesConstants.AcceptEmoji));
    }
    
    public async Task RemoveOwnAcceptReactionAsync(ulong channelId, ulong messageId)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null) return;

        var msg = await channel.GetMessageAsync(messageId);
        if (msg == null) return;

        try
        {
            await msg.DeleteOwnReactionAsync(DiscordEmoji.FromUnicode(RulesConstants.AcceptEmoji));
        }
        catch { }
    }

    // Получает список user_id, поставивших ✅
    public async Task<List<ulong>> GetAcceptReactorsAsync(ulong channelId, ulong messageId)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null) return new List<ulong>();

        var msg = await channel.GetMessageAsync(messageId);
        if (msg == null) return new List<ulong>();

        var result = new List<ulong>();

        await foreach (var user in msg.GetReactionsAsync(DiscordEmoji.FromUnicode(RulesConstants.AcceptEmoji)))
        {
            if (user.IsBot) continue;
            result.Add(user.Id);
        }

        return result;
    }

    // Удаляет реакцию конкретного пользователя
    public async Task RemoveAcceptReactionAsync(ulong channelId, ulong messageId, ulong userId)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null) return;

        var msg = await channel.GetMessageAsync(messageId);
        if (msg == null) return;

        var user = await _client.GetUserAsync(userId);
        if (user == null) return;

        try
        {
            await msg.DeleteReactionAsync(DiscordEmoji.FromUnicode(RulesConstants.AcceptEmoji), user);
        }
        catch { }
    }

    // Выдаёт роль пользователю
    public async Task GrantRoleAsync(ulong guildId, ulong userId, ulong roleId)
    {
        var guild = await _client.GetGuildAsync(guildId);
        if (guild == null)
        {
            Console.WriteLine($"[GrantRole] guild {guildId} не найден");
            return;
        }

        var member = await guild.GetMemberAsync(userId);
        if (member == null)
        {
            Console.WriteLine($"[GrantRole] member {userId} не найден в guild {guildId}");
            return;
        }

        if (member.Roles.Any(r => r.Id == roleId))
        {
            Console.WriteLine($"[GrantRole] {userId} уже имеет роль {roleId}");
            return;
        }

        var role = await guild.GetRoleAsync(roleId);
        if (role == null)
        {
            Console.WriteLine($"[GrantRole] роль {roleId} не найдена на сервере");
            return;
        }

        try
        {
            await member.GrantRoleAsync(role);
            Console.WriteLine($"[GrantRole] {userId} → роль {role.Name} выдана");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GrantRole] ошибка выдачи {userId}: {ex.Message}");
        }
    }
    public ulong GetFirstGuildId()
    {
        return _client.Guilds.Values.FirstOrDefault()?.Id ?? 0;
    }
    public async Task<HashSet<ulong>> FilterUsersWithRoleAsync(IEnumerable<ulong> userIds, ulong roleId)
    {
        var result = new HashSet<ulong>();
        var guild = _client.Guilds.Values.FirstOrDefault();
        if (guild == null || roleId == 0) return result;

        foreach (var userId in userIds.Distinct())
        {
            // 1. Пробуем кэш
            if (guild.Members.TryGetValue(userId, out var cached) && cached != null)
            {
                if (cached.Roles.Any(r => r.Id == roleId))
                    result.Add(userId);
                continue;
            }

            // 2. Fallback — REST
            try
            {
                var member = await guild.GetMemberAsync(userId);
                if (member != null && member.Roles.Any(r => r.Id == roleId))
                    result.Add(userId);
            }
            catch { }
        }

        return result;
    }
    /// <summary>
    /// Полная приборка правил:
    /// - собирает всех, кто ставил ✅ на любое сообщение правил;
    /// - при grantRoles=true выдаёт им роль (если нет);
    /// - удаляет все реакции ✅ со всех сообщений правил (включая ушедших с сервера);
    /// - ставит свою ✅ на последнем сообщении.
    /// </summary>
    public async Task CleanupRulesReactionsAsync(
        ulong channelId,
        IReadOnlyCollection<ulong> ruleMessageIds,
        ulong lastMessageId,
        ulong roleId,
        bool grantRoles)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null) return;

        var emoji = DiscordEmoji.FromUnicode(RulesConstants.AcceptEmoji);
        var guild = _client.Guilds.Values.FirstOrDefault();

        // 1. Собираем всех реакторов со всех сообщений правил
        var allReactors = new HashSet<ulong>();
        foreach (var msgId in ruleMessageIds)
        {
            try
            {
                var msg = await channel.GetMessageAsync(msgId);
                if (msg == null) continue;

                await foreach (var user in msg.GetReactionsAsync(emoji))
                {
                    if (!user.IsBot) allReactors.Add(user.Id);
                }
            }
            catch { }
        }

        Console.WriteLine($"Правила: найдено реакторов {allReactors.Count}");

        // 2. Выдаём роли (только при catch-up)
        if (grantRoles && roleId != 0 && guild != null)
        {
            foreach (var userId in allReactors)
            {
                try
                {
                    await GrantRoleAsync(guild.Id, userId, roleId);
                }
                catch { }
                await Task.Delay(200);
            }
        }

        // 3. Удаляем все реакции ✅ со всех сообщений правил
        //    (DeleteReactionsEmojiAsync удаляет и реакции ушедших с сервера)
        foreach (var msgId in ruleMessageIds)
        {
            try
            {
                var msg = await channel.GetMessageAsync(msgId);
                if (msg == null) continue;

                await msg.DeleteReactionsEmojiAsync(emoji);
                await Task.Delay(300);
            }
            catch { }
        }

        // 4. Ставим свою ✅ на последнее
        if (lastMessageId != 0)
        {
            try
            {
                var lastMsg = await channel.GetMessageAsync(lastMessageId);
                if (lastMsg != null)
                    await lastMsg.CreateReactionAsync(emoji);
            }
            catch { }
        }
    }


    public async Task<List<(string FileName, string Url)>> GetFreshAttachmentsAsync(string messageUrl)
    {
        var (chId, msgId) = DiscordLinkParser.ParseMessageUrl(messageUrl);
        if (chId == null || msgId == null) return new List<(string, string)>();

        try
        {
            var channel = await _client.GetChannelAsync(chId.Value);
            if (channel == null) return new List<(string, string)>();

            var msg = await channel.GetMessageAsync(msgId.Value);
            if (msg?.Attachments == null) return new List<(string, string)>();

            return msg.Attachments
                .Where(a => a.Url != null)
                .Select(a => (a.FileName ?? "file", a.Url.ToString()))
                .ToList();
        }
        catch { return new List<(string, string)>(); }
    }
    public async Task<ulong> SendMessageWithFilesAndMentionsAsync(
    ulong channelId,
    string content,
    List<(string FileName, Stream Stream)> files,
    IEnumerable<ulong> userIds)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var mentions = userIds
            .Where(id => id != 0)
            .Select(id => (IMention)new UserMention(id))
            .ToArray();

        var builder = new DiscordMessageBuilder().WithContent(content ?? "");

        foreach (var f in files)
            builder.AddFile(f.FileName, f.Stream);

        if (mentions.Length > 0)
            builder.WithAllowedMentions(mentions);

        var message = await builder.SendAsync(channel);
        return message.Id;
    }
    public async Task<Dictionary<string, HashSet<ulong>>> CollectVotesByWorkAsync(
    List<(ulong ChannelId, ulong MessageId)> pollMessages,
    List<PollTeam> savedTeams)
    {
        var votes = new Dictionary<string, HashSet<ulong>>();

        foreach (var msg in pollMessages)
        {
            var results = await GetPollResultsAsync(msg.ChannelId, msg.MessageId);
            if (results == null) continue;

            foreach (var ans in results.Answers)
            {
                if (ans.Text == "#голосую в другом опросе") continue;

                var voters = await GetVotersAsync(msg.ChannelId, msg.MessageId, ans.AnswerId);

                var team = savedTeams.FirstOrDefault(t =>
                    FormatTeamNamesStatic(t.Participants.Select(p => p.DisplayName).ToList()) == ans.Text);

                var authorIds = team?.Participants
                    .Where(p => p.DiscordUserId != 0)
                    .Select(p => p.DiscordUserId)
                    .ToHashSet() ?? new HashSet<ulong>();

                if (!votes.TryGetValue(ans.Text, out var set))
                {
                    set = new HashSet<ulong>();
                    votes[ans.Text] = set;
                }

                foreach (var voter in voters)
                {
                    if (authorIds.Contains(voter)) continue;  // самоголосование
                    set.Add(voter);
                }
            }
        }

        return votes;
    }

    private static string FormatTeamNamesStatic(List<string> names)
    {
        if (names.Count == 0) return "";
        if (names.Count == 1) return names[0];
        if (names.Count == 2) return $"{names[0]} и {names[1]}";
        return string.Join(", ", names.Take(names.Count - 1)) + " и " + names.Last();
    }
    public async Task<ulong> SendMessageAsyncReturnId(ulong channelId, string message)
    {
        var channel = await _client.GetChannelAsync(channelId);
        if (channel == null)
            throw new InvalidOperationException($"Канал {channelId} не найден.");

        var msg = await channel.SendMessageAsync(message);
        return msg.Id;
    }

}