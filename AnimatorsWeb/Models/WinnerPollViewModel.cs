using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace AnimatorsWeb.Models
{
    public enum WinnerPollMode
    {
        Combined,
        TwoNominations
    }

    public class WinnerPollViewModel
    {
        public int AnimJamNumber { get; set; }
        public WinnerPollMode Mode { get; set; } = WinnerPollMode.TwoNominations;

        // Могут быть пустыми: при публикации подставляется заголовок по умолчанию.
        [ValidateNever] public string PollTitle { get; set; } = "";
        [ValidateNever] public string IdeaTitle { get; set; } = "";
        [ValidateNever] public string TechnicalTitle { get; set; } = "";

        public ulong ChannelId { get; set; }
        public int DurationHours { get; set; } = 24;

        public List<PollSection> Sections { get; set; } = new();

        [ValidateNever] public SelectList ChannelList { get; set; }
        [ValidateNever] public string? Message { get; set; }

        // Для автозаполнения имён
        [ValidateNever] public List<GuildMemberOption> GuildMembers { get; set; } = new();

        /// <summary>Общая страница голосования: AniJam или ArtJam.</summary>
        [ValidateNever] public EventType EventType { get; set; } = EventType.AniJam;

        /// <summary>ArtJam голосует за несколько работ сразу.</summary>
        public bool AllowMultiSelect { get; set; }
    }

    public class PollSection
    {
        public NominationType Nomination { get; set; }
        [ValidateNever] public string NominationDisplay { get; set; } = "";
        public List<PollTeam> Teams { get; set; } = new();
    }

    public class PollTeam
    {
        // Пустые ссылки допустимы — работы можно заполнять вручную.
        [ValidateNever] public string WorkUrl { get; set; } = "";
        [ValidateNever] public string MessageUrl { get; set; } = "";
        public List<PollParticipant> Participants { get; set; } = new();
    }

    public class PollParticipant
    {
        public ulong DiscordUserId { get; set; }
        [ValidateNever] public string DisplayName { get; set; } = "";
    }

    public class GuildMemberOption
    {
        public ulong Id { get; set; }
        public string Name { get; set; } = "";
    }
}