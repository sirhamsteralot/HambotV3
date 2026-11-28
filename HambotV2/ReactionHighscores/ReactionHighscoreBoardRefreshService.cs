using HambotV2.Maintenance;
using HambotV2.Scheduling;

namespace HambotV2.ReactionHighscores
{
    /// <summary>
    /// The permanent reaction-highscore board's timed safety net (design §3.25): one job on the shared
    /// <see cref="PeriodicJobHost"/> at <c>ReactionHighscores:BoardRefreshIntervalMinutes</c>. Board updates are
    /// event-driven (every tracked-emoji reaction event and admin change calls <c>RenderBoardAsync</c>); this loop
    /// only re-creates a board post that was deleted without a later event. A failing tick is logged and re-armed
    /// by the host, never a crash.
    /// </summary>
    internal sealed class ReactionHighscoreBoardRefreshService : BackgroundService
    {
        private readonly ReactionHighscoreService _service;
        private readonly ReactionHighscoresSettings _settings;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<ReactionHighscoreBoardRefreshService> _logger;
        private readonly IMaintenanceMode? _maintenanceMode;

        public ReactionHighscoreBoardRefreshService(
            ReactionHighscoreService service,
            ReactionHighscoresSettings settings,
            TimeProvider timeProvider,
            ILogger<ReactionHighscoreBoardRefreshService> logger,
            IMaintenanceMode? maintenanceMode = null)
        {
            _service = service;
            _settings = settings;
            _timeProvider = timeProvider;
            _logger = logger;
            _maintenanceMode = maintenanceMode;
        }

        /// <summary>The refresh loop lives on the shared periodic-job host; exposed so tests drive it over FakeTimeProvider.</summary>
        internal PeriodicJobHost CreateJobHost() => new(
            "reaction-highscores-board-refresh",
            () => _settings.BoardRefreshInterval,
            (now, cancellationToken) => _service.RefreshBoardsAsync(cancellationToken),
            _timeProvider,
            _logger,
            _maintenanceMode);

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => CreateJobHost().RunAsync(stoppingToken);
    }
}
