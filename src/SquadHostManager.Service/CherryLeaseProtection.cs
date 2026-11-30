using SquadHostManager.Core;

namespace SquadHostManager.Service;

public sealed partial class PoolCoordinator
{
    private CherryLease? CurrentLease => state.Provider == "cherry" && state.Lease?.HostId == state.HostId ? state.Lease : null;

    public DateTimeOffset ExtendLease(User user, ExtendLeaseRequest request)
    {
        lock (gate)
        {
            var lease = CurrentLease ?? throw new InvalidOperationException("Аренда не найдена.");
            if (!user.IsAdmin && lease.OwnerId != user.Id) throw new UnauthorizedAccessException();
            if (lease.HostId != request.HostId || lease.End != request.ExpectedEnd || lease.Closing || lease.End <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Обновите состояние аренды.");
            lease.End = lease.End.AddHours(1);
            lease.Warned = false;
            Save();
            return lease.End;
        }
    }

    private async Task<bool> MaintainCherryLease(CancellationToken ct)
    {
        CherryLease lease;
        lock (gate)
        {
            if (CurrentLease is not {} current || releaseDisabled) return false;
            lease = current;
            var now = DateTimeOffset.UtcNow;
            if (!lease.Closing && now < lease.End)
            {
                if (!lease.Warned && lease.End - now <= TimeSpan.FromMinutes(15))
                {
                    foreach (var owner in state.Instances.Where(Occupied).Select(i => i.OwnerId).Append(lease.OwnerId).Distinct())
                        Notify(owner,"leaseWarning",null,lease.End.ToString("u"));
                    lease.Warned = true;
                    Save();
                }
                return false;
            }
            if (lease.RetryAfter > now) return true;
            lease.Closing = true;
            state.HostPhase = "deleting";
            Save();
        }
        try { await FinishCherryLease(lease,ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            lock (gate)
            {
                if (lease.RetryAfter == null) Notify(lease.OwnerId,"leaseReleasePending",null,e.Message);
                lease.RetryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
                state.HostError = "Отмена аренды Cherry не подтверждена. Повтор через минуту. " + e.Message;
                Save();
            }
        }
        return true;
    }

    private void MarkCancellationRequested()
    {
        if(state.Rentals.Find(r=>r.Id==state.HostId) is {} rental)rental.CancellationRequestedAt??=DateTimeOffset.UtcNow;
    }

    private async Task FinishCherryLease(CherryLease lease,CancellationToken ct)
    {
        lock(gate){MarkCancellationRequested();Save();}
        var host = await infra.GetHost(lease.HostId,ct);
        if (host != null)
        {
            if (lease.GameStartAttempted)
            {
                var ip = host.Ip ?? throw new IOException("Адрес хоста недоступен.");
                var running = (await infra.Inventory(host.Id,ip,ct)).Where(i=>i.Running).ToList();
                if (running.Any(r=>state.Instances.All(i=>i.Id!=r.Id))) throw new IOException("На хосте есть посторонний контейнер.");
                foreach (var instance in state.Instances.Where(Occupied).ToList())
                {
                    try { await PreserveMatchArchive(instance,Guid.NewGuid().ToString("N"),ct); }
                    catch (IOException e) { lock(gate){Notify(instance.OwnerId,"leaseArchiveFailed",instance.Id,e.Message);Save();} }
                    if (running.Any(r=>r.Id==instance.Id)) await infra.Stop(host.Id,ip,instance.Id,ct);
                }
                if ((await infra.Inventory(host.Id,ip,ct)).Any(i=>i.Running)) throw new IOException("Ожидается остановка серверов.");
            }
            await infra.Delete(host.Id,ct);
            if (await infra.GetHost(host.Id,ct)!=null) throw new IOException("Cherry ещё показывает хост.");
        }
        lock (gate)
        {
            foreach (var op in state.Operations.Where(o=>o.Phase is "queued" or "running"))
            {
                op.Phase = op.Kind=="stop" ? "done" : "failed";
                if(op.Kind!="stop")op.Error="Аренда завершена.";
            }
            EndRental(false);
            state.HostId=null; state.Ip=null; state.Lease=null; state.HostPhase="empty"; state.HostError=null;
            state.Instances.Clear(); state.Marker="shm-"+Guid.NewGuid().ToString("N")[..16];
            state.LastEvent="Cherry подтвердил завершение аренды"; Save();
        }
    }
}
