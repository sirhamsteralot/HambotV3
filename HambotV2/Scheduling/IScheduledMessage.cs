namespace HambotV2.Scheduling
{
    /// <summary>
    /// A pending scheduled message; the delivery engine is generic over the message kind, and each kind's sender knows the rest (recipient, transport, message text).
    /// </summary>
    internal interface IScheduledMessage
    {
        /// <summary>Log-safe identity without any message text — user text never reaches the logs.</summary>
        string LogIdentity { get; }
    }
}
