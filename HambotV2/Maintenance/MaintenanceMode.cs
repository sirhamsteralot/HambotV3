namespace HambotV2.Maintenance
{
    internal interface IMaintenanceMode
    {
        /// <summary>True while a backup restore is replacing the live database: commands decline, scheduled deliveries defer.</summary>
        bool IsActive { get; }

        /// <summary>Enters maintenance mode. False when a restore already holds it, so a second restore is refused.</summary>
        bool TryEnter();

        void Exit();
    }

    /// <summary>
    /// Set around a backup restore; while active the pipeline replies with a maintenance notice and scheduled deliveries skip their passes, so a restore never exhausts a reminder's retry budget.
    /// </summary>
    internal sealed class MaintenanceMode : IMaintenanceMode
    {
        private int _active;

        public bool IsActive => Volatile.Read(ref _active) != 0;

        public bool TryEnter() => Interlocked.CompareExchange(ref _active, 1, 0) == 0;

        public void Exit() => Volatile.Write(ref _active, 0);
    }
}
