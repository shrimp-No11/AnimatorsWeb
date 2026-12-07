using AnimatorsWeb.Data;
using AnimatorsWeb.Services;
using AspNet.Security.OAuth.Discord;
using DSharpPlus;
using DSharpPlus.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;



var builder = WebApplication.CreateBuilder(args);

// Локальная разработка: подхватываем .env (например, скопированный с сервера),
// чтобы не хранить секреты в appsettings.json. В git .env не попадает.
if (builder.Environment.IsDevelopment())
{
    var envValues = DotEnvLoader.Load(
        builder.Environment.ContentRootPath,
        Directory.GetCurrentDirectory(),
        AppContext.BaseDirectory);

    var discordValues = new Dictionary<string, string?>();

    foreach (var (key, value) in envValues)
    {
        if (string.IsNullOrWhiteSpace(value)) continue;

        var mapped = key.ToUpperInvariant() switch
        {
            "DISCORD_CLIENT_ID" => "Discord:ClientId",
            "DISCORD_CLIENT_SECRET" => "Discord:ClientSecret",
            "DISCORD_BOT_TOKEN" => "Discord:BotToken",
            "DISCORD_INVITE_URL" => "Discord:InviteUrl",
            _ when key.StartsWith("Discord__", StringComparison.OrdinalIgnoreCase)
                => key.Replace("__", ":"),
            _ => null
        };

        if (mapped == null) continue;

        // .env заполняет только заглушки; user secrets и переменные окружения
        // имеют приоритет, если уже заданы реальные значения.
        var current = builder.Configuration[mapped];
        if (string.IsNullOrWhiteSpace(current) ||
            current.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase))
        {
            discordValues[mapped] = value;
        }
    }

    if (discordValues.Count > 0)
    {
        builder.Configuration.AddInMemoryCollection(discordValues);
        Console.WriteLine($"[env] загружены Discord-настройки из .env ({discordValues.Count})");
    }
}

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});
builder.Services.AddControllersWithViews();

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

var token = builder.Configuration["Discord:BotToken"]
    ?? throw new InvalidOperationException("Токен бота не найден");


// Регистрируем фоновый сервис, который будет использовать клиент
builder.Services.AddHostedService<DiscordBotService>();
builder.Services.AddScoped<DiscordMessageService>();
builder.Services.AddDiscordClient(
    token,
    DiscordIntents.AllUnprivileged
        | DiscordIntents.MessageContents
        | DiscordIntents.GuildMembers
        | DiscordIntents.GuildMessageReactions
);
builder.Services.AddHostedService<ThumbnailCleanupService>();

builder.Services.ConfigureEventHandlers(handling => handling
    .AddEventHandlers<BotStartedHandler>(ServiceLifetime.Singleton)
    .AddEventHandlers<RulesReactionHandler>(ServiceLifetime.Transient)
    .AddEventHandlers<ActivityTrackingHandler>(ServiceLifetime.Transient)
    .AddEventHandlers<ScheduledEventSyncHandler>(ServiceLifetime.Transient)
);

builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = DiscordAuthenticationDefaults.AuthenticationScheme;
})
    .AddCookie(options =>
    {
        // Роль могли выдать уже после логина. Раз в день (при первом заходе) перепроверяем
        // Discord и обновляем клейм в cookie — перелогиняться не нужно.
        options.Events.OnValidatePrincipal = async context =>
        {
            var principal = context.Principal;
            if (principal?.Identity?.IsAuthenticated != true) return;

            string today = DateTime.Today.ToString(ModeratorRoleService.CheckDateFormat);
            if (context.HttpContext.Request.Cookies[ModeratorRoleService.CheckDateCookie] == today)
                return;

            var discordId = principal.FindFirst(ModeratorRoleService.DiscordIdClaim)?.Value;
            var accessToken = context.Properties.GetTokenValue("access_token");
            if (string.IsNullOrEmpty(discordId) || string.IsNullOrEmpty(accessToken)) return;

            var checker = context.HttpContext.RequestServices.GetRequiredService<ModeratorRoleService>();
            var isModerator = await checker.CheckAsync(accessToken, discordId);
            if (isModerator == null) return; // Discord недоступен — повторим при следующем заходе

            if (ModeratorRoleService.IsModerator(principal) != isModerator.Value)
            {
                ModeratorRoleService.Apply(principal, isModerator.Value);
                context.ReplacePrincipal(principal);
                context.ShouldRenew = true;
            }

            context.HttpContext.Response.Cookies.Append(
                ModeratorRoleService.CheckDateCookie,
                today,
                new CookieOptions
                {
                    Expires = DateTime.Today.AddDays(1).AddSeconds(-1),
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    Secure = context.HttpContext.Request.IsHttps
                });
        };
    })
    .AddDiscord(options =>
    {
        options.ClientId = builder.Configuration["Discord:ClientId"];
        options.ClientSecret = builder.Configuration["Discord:ClientSecret"];
        options.Scope.Add("identify");
        options.Scope.Add("guilds.members.read"); // Для проверки ролей
        options.SaveTokens = true; // Сохраняем токен, он понадобится для запросов к API
        options.Events.OnCreatingTicket = async context =>
        {
            var checker = context.HttpContext.RequestServices.GetRequiredService<ModeratorRoleService>();

            var userId = context.User.GetProperty("id").GetString();
            bool isModerator = false;
            if (!string.IsNullOrEmpty(userId) && !string.IsNullOrEmpty(context.AccessToken))
                isModerator = await checker.CheckAsync(context.AccessToken, userId) ?? false;

            context.Identity.AddClaim(new Claim(ModeratorRoleService.ModeratorClaim, isModerator ? "true" : "false"));

            if (!string.IsNullOrEmpty(userId))
                context.Identity.AddClaim(new Claim(ModeratorRoleService.DiscordIdClaim, userId));

            var username = context.User.GetProperty("username").GetString();
            if (!string.IsNullOrEmpty(username))
                context.Identity.AddClaim(new Claim(ClaimTypes.Name, username));
        };
    });

// настройка политики
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("ModeratorOnly", policy =>
        policy.RequireClaim(ModeratorRoleService.ModeratorClaim, "true"));
});

builder.Services.AddHttpClient();
builder.Services.AddScoped<ModeratorRoleService>();
builder.Services.AddScoped<ChannelSettingsService>();
builder.Services.AddScoped<RulesService>();

builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<PaletteExtractionService>();
builder.Services.AddScoped<DesignSettingsService>();
builder.Services.AddSingleton<FeaturedThumbnailService>();

builder.Services.AddScoped<ActiveRoleService>();
builder.Services.AddHostedService<ActiveRoleBackgroundService>();

builder.Services.AddScoped<PatternMaterializationService>();
builder.Services.AddHostedService<PatternExtendBackgroundService>();
builder.Services.AddHostedService<DiscordCalendarPullBackgroundService>();
builder.Services.AddScoped<DiscordCalendarSyncService>();
builder.Services.AddScoped<DiscordCalendarApplyService>();
builder.Services.AddHttpClient("DiscordApi");
builder.Services.AddScoped<DiscordRecurringEventClient>();
builder.Services.AddScoped<RecurrenceRuleBuilder>();
builder.Services.AddScoped<EventPresetCleanupService>();
builder.Services.AddScoped<SeriesOccurrenceExtender>();


var app = builder.Build();

// Путь к trace-логу фиксируем от content root: иначе при запуске из разных
// каталогов лог оказывался в разных местах (и казался пустым).
CalendarTrace.Initialize(app.Environment.ContentRootPath);
Console.WriteLine($"[CALENDAR] trace log: {CalendarTrace.PathValue}");


app.UseMiddleware<NoIndexMiddleware>(); 
app.UseForwardedHeaders();

// Применяем миграции EF Core при старте (нужно для Docker / чистого сервера)
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();

    // Разовая уборка артефактов старого механизма переноса вхождений.
    var cleanup = scope.ServiceProvider.GetRequiredService<EventPresetCleanupService>();
    var removed = await cleanup.RemoveDetachedArtifactsAsync();
    if (removed > 0)
        Console.WriteLine($"[CALENDAR] removed {removed} legacy detached calendar cards");
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();

// YouTube-embed'ы с 2025 года требуют Referer; без этого заголовка плеер
// отдаёт «Error 153 / неправильные настройки видеопроигрывателя».
app.Use(async (context, next) =>
{
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    await next();
});

app.UseStaticFiles();
app.UseRouting();

app.UseAuthentication();     
app.UseAuthorization();


app.MapStaticAssets();
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();


app.Run();
