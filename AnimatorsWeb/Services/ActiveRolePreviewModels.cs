namespace AnimatorsWeb.Models
{
    public enum ActiveRoleAction
    {
        NoChange = 0,
        Grant = 1,
        Revoke = 2
    }

    public class ActiveRolePreviewItem
    {
        public ulong DiscordUserId { get; set; }
        public string DisplayName { get; set; } = "";
        public ActiveRoleAction Action { get; set; }

        public bool HasRoleNow { get; set; }
        public bool ShouldHaveRole { get; set; }

        public bool MessageCondition { get; set; }
        public bool VoiceCondition { get; set; }
        public bool EventCondition { get; set; }

        public int MessageDays { get; set; }
        public int VoiceDays { get; set; }
        public int EventCount { get; set; }
        public bool HasPassiveRole { get; set; }

        /// <summary>За что человек получает/уже имеет роль.</summary>
        public string Reason { get; set; } = "";
    }

    public class ActiveRolePreviewResult
    {
        public bool Success { get; set; }
        public string? Error { get; set; }

        /// <summary>
        /// true — Discord недоступен, расчёт сделан только по данным БД.
        /// Ники заменены ID, текущее наличие роли неизвестно, применение запрещено.
        /// </summary>
        public bool IsDbOnly { get; set; }

        /// <summary>
        /// Предупреждение, не мешающее предпросмотру: например, бот не сможет
        /// управлять ролью из-за прав или позиции в иерархии.
        /// </summary>
        public string? Warning { get; set; }

        public bool IsFirstRun { get; set; }
        public int TotalMembers { get; set; }
        public int WillGrant { get; set; }
        public int WillRevoke { get; set; }
        public int NoChange { get; set; }
        public List<ActiveRolePreviewItem> Items { get; set; } = new();

        /// <summary>Сколько ролей реально выдано при применении.</summary>
        public int AppliedGranted { get; set; }

        /// <summary>Сколько ролей реально снято при применении.</summary>
        public int AppliedRevoked { get; set; }

        /// <summary>Сколько участников пропущено (вышли из гильдии и т.п.).</summary>
        public int Skipped { get; set; }

        /// <summary>Сколько действий завершилось ошибкой.</summary>
        public int ApplyErrors { get; set; }

        /// <summary>Первая ошибка применения — чтобы показать её модератору.</summary>
        public string? ApplyError { get; set; }

        /// <summary>
        /// Понятные человеку причины, по которым часть участников пропущена
        /// или не изменилась (нет прав, роль выше бота, участник вышел и т.п.).
        /// </summary>
        public List<string> Problems { get; set; } = new();
    }
}