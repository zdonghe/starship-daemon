using System;

namespace StarshipDaemon.Client
{
    /// <summary>
    /// Error raised by daemon management operations with a user-facing message.
    /// </summary>
    public sealed class StarshipDaemonException : Exception
    {
        public StarshipDaemonException(string message)
            : base(message)
        {
        }

        public StarshipDaemonException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
