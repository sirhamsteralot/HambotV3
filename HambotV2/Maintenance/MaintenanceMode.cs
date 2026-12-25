namespace HambotV2.Maintenance
{
    internal interface IMaintenanceMode
    {
        /// <summary>True while a backup restore is replacing the live database: commands decline, scheduled deliveries defer.</summary>
        bool IsActive { get; }

        void Enter();

        void Exit();
    }

    /// <summary>
    /// Set around an in-bot backup restore; while active the pipeline replies with a maintenance notice and scheduled deliveries skip their passes, so a restore never exhausts a reminder's retry budget.
    /// </summary>
    internal sealed class MaintenanceMode : IMaintenanceMode
    {
        private int _active;

        public bool IsActive => Volatile.Read(ref _active) != 0;

        public void Enter() => Volatile.Write(ref _active, 1);

        public void Exit() => Volatile.Write(ref _active, 0);
    }
}
