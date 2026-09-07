using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

internal interface IEventArchiveRestoreTarget : IAsyncDisposable
{
    EventArchiveRestoreTargetProvider Provider { get; }
    string IdentityHmacSha256 { get; }
    string IntentMarkerSha256 { get; }
    bool Transactional { get; }
    bool AtomicPublish { get; }

    Task InitializeAsync(EventArchiveManifest manifest, CancellationToken cancellationToken);
    Task WriteAsync(EventArchiveEnvelope envelope, CancellationToken cancellationToken);
    Task<EventArchiveRestoreTargetReadback> ReadBackAsync(
        byte[] evidenceKey,
        CancellationToken cancellationToken);
    Task CommitAsync(CancellationToken cancellationToken);
}
