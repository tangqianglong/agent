using System.Collections.Concurrent;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class ProcessCleanupAdmissionGateTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65)]
    public void Constructor_RejectsCapacityOutsideHardLimit(int capacity) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProcessCleanupAdmissionGate(capacity));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(64)]
    public void TryAcquire_IsBoundedWithoutWaitersAndRecovers(int capacity)
    {
        var gate = new ProcessCleanupAdmissionGate(capacity);
        var leases = Enumerable.Range(0, capacity).Select(_ => gate.TryAcquire()).ToArray();
        Assert.All(leases, lease => Assert.NotNull(lease));
        Assert.Null(gate.TryAcquire());
        Assert.Equal(0, gate.AvailableSlots);
        foreach (var lease in leases) lease!.Dispose();
        Assert.Equal(capacity, gate.AvailableSlots);
        using var recovered = gate.TryAcquire();
        Assert.NotNull(recovered);
    }

    [Fact]
    public void TransferToSettlement_PreventsDispatchDisposalFromReleasingCapacity()
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        var dispatch = gate.TryAcquire()!;
        var settlement = dispatch.TransferToSettlement();
        dispatch.Dispose();
        dispatch.Dispose();
        Assert.Null(gate.TryAcquire());
        Assert.Throws<InvalidOperationException>(() => dispatch.TransferToSettlement());
        settlement.Dispose();
        settlement.Dispose();
        Assert.Equal(1, gate.AvailableSlots);
    }

    [Fact]
    public void ConcurrentAcquire_RespectsCapacityAcrossAllCallers()
    {
        var gate = new ProcessCleanupAdmissionGate(4);
        var owners = new ConcurrentBag<ProcessCleanupAdmissionGate.Lease>();
        Parallel.For(0, 256, _ =>
        {
            var lease = gate.TryAcquire();
            if (lease is not null) owners.Add(lease);
        });
        Assert.Equal(4, owners.Count);
        Assert.Equal(0, gate.AvailableSlots);
        Parallel.ForEach(owners, lease => lease.Dispose());
        Assert.Equal(4, gate.AvailableSlots);
    }

    [Fact]
    public void ConcurrentDispose_ReleasesExactlyOnce()
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        var lease = gate.TryAcquire()!;
        Parallel.For(0, 256, _ => lease.Dispose());
        Assert.Equal(1, gate.AvailableSlots);
    }

    [Fact]
    public void TransferRacingDispose_NeverDuplicatesReleaseAuthority()
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        for (var i = 0; i < 100; i++)
        {
            var dispatch = gate.TryAcquire()!;
            ProcessCleanupAdmissionGate.Lease? settlement = null;
            Parallel.Invoke(dispatch.Dispose, () =>
            {
                try { settlement = dispatch.TransferToSettlement(); }
                catch (InvalidOperationException) { }
            });
            settlement?.Dispose();
            Assert.Equal(1, gate.AvailableSlots);
        }
    }
}
