using AnimatorsWeb.Data;
using AnimatorsWeb.Services;
using DSharpPlus;
using DSharpPlus.Clients;
using DSharpPlus.EventArgs;
using Microsoft.Extensions.DependencyInjection;

public class DiscordBotService : BackgroundService
{
    private readonly DiscordClient _client;
    private readonly IEventDispatcher _dispatcher;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostEnvironment _environment;

    public DiscordBotService(
        DiscordClient client,
        IEventDispatcher dispatcher,
        IServiceScopeFactory scopeFactory,
        IHostEnvironment environment)
    {
        _client = client;
        _dispatcher = dispatcher;
        _scopeFactory = scopeFactory;
        _environment = environment;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Локальная разработка: сайт должен запускаться без валидного токена бота.
        if (!_environment.IsProduction())
        {
            Console.WriteLine($"[DiscordBot] пропуск подключения в среде '{_environment.EnvironmentName}'");
            await Task.Delay(Timeout.Infinite, stoppingToken);
            return;
        }

        await _client.ConnectAsync();

        // Догоняем реакции, пропущенные во время офлайна
        _ = Task.Run(() => CatchUpReactionsAsync(stoppingToken), stoppingToken);

        // Watchdog: если gateway умер и не оживает — принудительный рестарт контейнера
        _ = Task.Run(() => WatchdogAsync(stoppingToken), stoppingToken);


        await Task.Delay(Timeout.Infinite, stoppingToken);
        await _client.DisconnectAsync();
    }
    private async Task CatchUpReactionsAsync(CancellationToken ct)
    {
        // Небольшая задержка, чтобы бот точно был готов
        await Task.Delay(3000, ct);

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var discord = scope.ServiceProvider.GetRequiredService<DiscordMessageService>();

            var settings = db.RulesSettings.FirstOrDefault();
            if (settings == null || settings.LastMessageId == 0)
            {
                Console.WriteLine("Догоняющая проверка правил: настройки не найдены, пропуск");
                return;
            }

            // Парсим AllMessageIds — все сообщения правил
            var messageIds = (settings.AllMessageIds ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => ulong.TryParse(s.Trim(), out var id) ? id : 0)
                .Where(id => id != 0)
                .ToList();

            // Если AllMessageIds пуст — fallback на LastMessageId
            if (messageIds.Count == 0)
                messageIds.Add(settings.LastMessageId);

            Console.WriteLine($"Догоняющая проверка правил: сообщений {messageIds.Count}");

            // Полная приборка: выдать роли всем, кто ставил ✅,
            // удалить все реакции ✅ со всех сообщений,
            // поставить свою ✅ на последнее
            await discord.CleanupRulesReactionsAsync(
                settings.ChannelId,
                messageIds,
                settings.LastMessageId,
                settings.RoleId,
                grantRoles: true);

            Console.WriteLine("Догоняющая проверка правил завершена");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ошибка catch-up правил: {ex.Message}");
        }
    }
    private async Task WatchdogAsync(CancellationToken ct)
    {
        // Grace period: даём gateway инициализироваться
        try { await Task.Delay(TimeSpan.FromMinutes(5), ct); }
        catch (OperationCanceledException) { return; }

        DateTime? disconnectedSince = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);

                bool isConnected;
                try { isConnected = _client.AllShardsConnected; }
                catch { isConnected = false; }

                if (!isConnected)
                {
                    disconnectedSince ??= DateTime.UtcNow;
                    var offlineMin = (DateTime.UtcNow - disconnectedSince.Value).TotalMinutes;

                    if (offlineMin > 5)
                    {
                        Console.WriteLine(
                            $"[watchdog] gateway не подключён {offlineMin:F1} мин. Рестарт контейнера.");
                        Environment.Exit(1);
                    }
                }
                else
                {
                    disconnectedSince = null;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Console.WriteLine($"[watchdog] ошибка: {ex.Message}"); }
        }
    }
}