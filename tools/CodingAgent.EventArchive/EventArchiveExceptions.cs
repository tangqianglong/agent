namespace CodingAgent.EventArchive;

internal sealed class EventArchiveIntegrityException : Exception
{
    public EventArchiveIntegrityException(string message) : base(message) { }
    public EventArchiveIntegrityException(string message, Exception innerException) : base(message, innerException) { }
}

internal sealed class EventArchiveReadWriteException : Exception
{
    public EventArchiveReadWriteException(string message) : base(message) { }
    public EventArchiveReadWriteException(string message, Exception innerException) : base(message, innerException) { }
}

internal sealed class EventArchiveAuthenticationException : Exception
{
    public EventArchiveAuthenticationException(string message, Exception innerException) : base(message, innerException) { }
}
