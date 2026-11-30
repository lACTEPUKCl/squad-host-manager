using SquadHostManager.Core;
namespace SquadHostManager.Service;

public sealed partial class PoolCoordinator
{
    private static bool RejectedWithoutAllocation(Store store,Instance instance)=>
        store.Load<RespawnManagedServer>("respawn-instance-"+instance.Id)==null &&
        store.Load<System.Text.Json.JsonElement?>("respawn-order-result-"+Guid.Parse(instance.Id))==null &&
        store.Load<string>("respawn-order-"+Guid.Parse(instance.Id))=="rejected";
    private static void ArchiveRejectedRental(Store store,Instance instance)
    {
        store.Save("rejected-rental-record-"+instance.Id,instance);
        store.Save("last-rental-error-respawn-"+instance.OwnerId,instance.Error??"RespawnHost: аренда отклонена.");
    }
    private static void RestoreRejectedRentals(Store store,PoolState state)
    {
        if(state.Provider!="respawn")return;
        foreach (var instance in state.Instances.Where(i => i.Phase == "error").ToList())
        {
            if (!Guid.TryParse(instance.Id, out var order) ||
                state.Operations.Any(o => o.InstanceId == instance.Id && o.Phase is "queued" or "running") ||
                store.Load<RespawnManagedServer>("respawn-instance-" + instance.Id) != null ||
                store.Load<System.Text.Json.JsonElement?>("respawn-order-result-" + order) != null) continue;
            var starts = state.Operations.Where(o => o.InstanceId == instance.Id && o.Kind == "start").ToArray();
            var status = store.Load<string>("respawn-order-" + order);
            var pending = store.Load<string>("respawn-pending-order");
            if (status == "sent" && pending == order.ToString() &&
                starts.LastOrDefault()?.Error == "RespawnHost: HTTP 503. REGION_SOLD_OUT")
            {
                store.Save("respawn-order-"+order,"rejected");
                store.Save("respawn-order-error-"+order, starts.Last().Error!);
                store.Delete("respawn-pending-order");
                instance.Error = starts.Last().Error;
            }
            else if (status == null && pending != order.ToString() && starts.Length > 0 &&
                starts.All(o => o.Phase == "failed" && o.Error == "Заказ уже отправлен или требует сверки в панели RespawnHost. Не повторяйте аренду."))
            {
                ArchiveRejectedRental(store,instance);
                state.Instances.Remove(instance);
            }
        }
        foreach(var instance in state.Instances.Where(i=>i.Phase=="error" && Guid.TryParse(i.Id,out _) && RejectedWithoutAllocation(store,i)).ToList())
        {
            if(state.Operations.Any(o=>o.InstanceId==instance.Id && o.Phase is "queued" or "running"))continue;
            ArchiveRejectedRental(store,instance);state.Instances.Remove(instance);
        }
    }
}
