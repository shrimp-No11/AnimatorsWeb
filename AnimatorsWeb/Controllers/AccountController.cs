using System.Security.Claims;
using AnimatorsWeb.Data;
using AnimatorsWeb.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;

public class AccountController : Controller
{
    private readonly AppDbContext _db;
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _config;

    public AccountController(AppDbContext db, IWebHostEnvironment env, IConfiguration config)
    {
        _db = db;
        _env = env;
        _config = config;
    }

    public IActionResult Stats()
    {
        // Достаём Discord ID из claim
        string? discordId = User.FindFirst("discord_id")?.Value;

        if (discordId == null)
            return RedirectToAction("Login");

        // Здесь можно найти пользователя в БД по discordId и показать его статистику
        // Например: _db.Winners.Where(w => w.DiscordUserId == discordId)

        return View();
    }

    [HttpGet]
    public async Task<IActionResult> Login(string returnUrl = "/")
    {
        // Локально Discord OAuth настроить нечем (в appsettings лежат заглушки).
        // Чтобы разработка не упиралась в «YOUR_CLIENT_ID», в Development входим
        // локальным модератором. Как только появятся реальные ClientId/Secret
        // (например, через .env), этот обход отключается сам.
        if (IsLocalDevAuthAvailable())
            return await DevLogin(returnUrl);

        return Challenge(new AuthenticationProperties { RedirectUri = returnUrl },
            "Discord");
    }

    /// <summary>
    /// Вход без Discord. Работает только в Development и только пока не заданы
    /// реальные Discord ClientId/ClientSecret. В Production недоступен.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> DevLogin(string returnUrl = "/")
    {
        if (!IsLocalDevAuthAvailable())
            return NotFound();

        var discordId = _config["DevAuth:DiscordId"] ?? "0";
        var name = _config["DevAuth:Name"] ?? "Локальный тест";

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, discordId),
            new(ClaimTypes.Name, name),
            new(ModeratorRoleService.DiscordIdClaim, discordId),
            new(ModeratorRoleService.ModeratorClaim, "true"),
            new("dev_auth", "true")
        };

        Console.WriteLine($"[dev-auth] локальный вход без Discord: {name} ({discordId})");

        var identity = new ClaimsIdentity(
            claims, CookieAuthenticationDefaults.AuthenticationScheme);

        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity));

        var target = Url.IsLocalUrl(returnUrl) ? returnUrl : "/";
        return LocalRedirect(target);
    }

    private bool IsLocalDevAuthAvailable()
    {
        if (!_env.IsDevelopment()) return false;

        // Явно выключить обход можно в appsettings.Development.json: "DevAuth": { "Enabled": false }
        if (_config.GetValue<bool?>("DevAuth:Enabled") == false) return false;

        var clientId = _config["Discord:ClientId"];
        var clientSecret = _config["Discord:ClientSecret"];

        return IsPlaceholder(clientId) || IsPlaceholder(clientSecret);
    }

    private static bool IsPlaceholder(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        value.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase);

    [HttpGet]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync();
        return RedirectToAction("Index", "AnimJams");
    }
}
