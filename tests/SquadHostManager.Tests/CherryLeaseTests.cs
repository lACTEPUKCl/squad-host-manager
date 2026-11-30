using SquadHostManager.Service;

namespace SquadHostManager.Tests;

public class CherryLeaseTests
{
    [Fact]
    public async Task FailedPreparationReleasesAfterCoordinatorRestartWithoutArchive()
    {
        using var f = new Fixture();
        f.Infra.FailPrepare = f.Infra.FailArchive = true;
        f.Start(1);
        await f.Drain(1);
        Assert.NotNull(f.Infra.Host);
        var recovered = new PoolCoordinator(f.Store,f.Infra);
        await recovered.ProcessNext(default);
        Assert.Null(f.Infra.Host);
        Assert.Empty(f.Infra.ArchiveOrder);
        Assert.Null(recovered.Snapshot(Fixture.User(1)).Host.Id);
    }

    [Fact]
    public async Task SkippingFailedArchivePreservesNeighbouringMatch()
    {
        using var f = new Fixture();
        f.Start(1); f.Start(2);
        await f.Drain(2);
        var id = f.Pool.Snapshot(Fixture.User(1)).Instances.Single().Id;
        f.Infra.FailArchive = true;
        f.Pool.Stop(Fixture.User(1),new(Guid.NewGuid(),true,id));
        await f.Drain(1);
        Assert.Equal(0,f.Infra.Stops);
        f.Pool.Stop(Fixture.User(1),new(Guid.NewGuid(),true,id,true));
        await f.Drain(1);
        Assert.Single(f.Infra.Containers);
        Assert.Equal(0,f.Infra.Deletes);
    }

    [Fact]
    public async Task ExpiryAndRenewalSurviveRestart()
    {
        using var f = new Fixture();
        f.Start(1); await f.Drain(1);
        var view=f.Pool.Snapshot(Fixture.User(1)).Host;
        var end=view.LeaseEnd!.Value;
        Assert.Throws<UnauthorizedAccessException>(()=>f.Pool.ExtendLease(Fixture.User(2),new(view.Id!,end)));
        Assert.Equal(end.AddHours(1),f.Pool.ExtendLease(Fixture.User(1),new(view.Id!,end)));
        var state=f.Store.Load<PoolState>("pool")!;
        Assert.Equal(end.AddHours(1),state.Lease!.End);
        state.Lease.End=DateTimeOffset.UtcNow.AddMinutes(-1); f.Store.Save("pool",state);
        var recovered=new PoolCoordinator(f.Store,f.Infra);
        await recovered.ProcessNext(default);
        Assert.Null(f.Infra.Host); Assert.Equal(1,f.Infra.Deletes); Assert.Equal(1,f.Infra.Stops);
    }
    [Fact]
    public async Task ProviderFailureKeepsHostAndRetriesAfterRestart()
    {
        using var f=new Fixture();
        f.Infra.FailPrepare=true; f.Infra.FailDelete=true;
        f.Start(1); await f.Drain(2);
        var state=f.Store.Load<PoolState>("pool")!;
        Assert.NotNull(state.HostId); Assert.True(state.Lease!.Closing);
        Assert.NotNull(state.Lease.RetryAfter);
        state.Lease.RetryAfter=DateTimeOffset.UtcNow.AddSeconds(-1);f.Store.Save("pool",state);
        f.Infra.FailDelete=false;
        var recovered=new PoolCoordinator(f.Store,f.Infra);
        await recovered.ProcessNext(default);
        Assert.Null(f.Infra.Host); Assert.Equal(2,f.Infra.Deletes);
    }
    [Fact]
    public async Task LostOrderResponseIsRecoveredWithoutASecondRental()
    {
        using var fixture = new Fixture();
        fixture.Infra.FailRentAfterCreating = true;
        fixture.Start(1);
        await fixture.Drain(1);
        var restored = new PoolCoordinator(fixture.Store, fixture.Infra);
        await restored.Reconcile(default);
        var state = fixture.Store.Load<PoolState>("pool")!;
        Assert.Equal(fixture.Infra.Host!.Id, state.Lease!.HostId);
        Assert.True(state.Lease.Closing);
        await restored.ProcessNext(default);
        Assert.Equal(1, fixture.Infra.Rents);
        Assert.Equal(1, fixture.Infra.Deletes);
        Assert.Null(fixture.Infra.Host);
    }
}
