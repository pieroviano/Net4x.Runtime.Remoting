using System.Runtime.Serialization;

namespace System.Runtime.Remoting
{
    /// <summary>
    /// The exception thrown when something goes wrong during remoting.
    /// </summary>
    /// <remarks>
    /// Spike 0.1 confirmed this type does not exist on netstandard2.0 or net8/9/10, so we are free to
    /// define it. <see cref="ObjectHandle"/> is the one type in this namespace the platform already
    /// owns, and this library never defines it.
    /// </remarks>
    [Serializable]
    public class RemotingException : Exception
    {
        public RemotingException() : base("A remoting error occurred.") { }
        public RemotingException(string? message) : base(message) { }
        public RemotingException(string? message, Exception? innerException) : base(message, innerException) { }
        protected RemotingException(SerializationInfo info, StreamingContext context) : base(info, context) { }
    }

    /// <summary>
    /// The exception thrown when the connection carrying a call fails.
    /// </summary>
    /// <remarks>
    /// Distinct from its base so a caller can tell a dead peer from a call that reached one and was
    /// refused — the two want different handling, and only one of them is worth waiting to confirm.
    /// A dispatch failure ("no object is published at …") arrives as a plain
    /// <see cref="RemotingException"/> and means the far side is alive.
    /// </remarks>
    [Serializable]
    public class RemotingConnectionException : RemotingException
    {
        public RemotingConnectionException() : base("The remoting connection failed.") { }
        public RemotingConnectionException(string? message) : base(message) { }
        public RemotingConnectionException(string? message, Exception? innerException) : base(message, innerException) { }
        protected RemotingConnectionException(SerializationInfo info, StreamingContext context) : base(info, context) { }
    }

    /// <summary>
    /// The exception thrown when a remote call does not complete within the configured timeout.
    /// </summary>
    [Serializable]
    public class RemotingTimeoutException : RemotingException
    {
        public RemotingTimeoutException() : base("The remote call timed out.") { }
        public RemotingTimeoutException(string? message) : base(message) { }
        public RemotingTimeoutException(string? message, Exception? innerException) : base(message, innerException) { }
        protected RemotingTimeoutException(SerializationInfo info, StreamingContext context) : base(info, context) { }
    }

    /// <summary>
    /// The exception thrown to wrap a server-side failure that could not be marshalled back to the
    /// client as its original type.
    /// </summary>
    [Serializable]
    public class ServerException : Exception
    {
        public ServerException() : base("The server threw an exception.") { }
        public ServerException(string? message) : base(message) { }
        public ServerException(string? message, Exception? innerException) : base(message, innerException) { }
        protected ServerException(SerializationInfo info, StreamingContext context) : base(info, context) { }
    }
}
