namespace CodingAgent.Application.ActionJournal;

public class DurableOperationException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public sealed class DurableOperationDeterminismException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);

public sealed class DurableOperationIntegrityException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);

public sealed class DurableOperationUnknownDispatchException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);

public sealed class DurableOperationLeaseRejectedException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);

public sealed class DurableOperationDeadlineExceededException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);
