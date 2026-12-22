namespace ErpDashboard.Api.Features.Shipping.Shipments;

public interface IShipmentService
{
    Task<ShipmentResponse> BookAsync(Guid orderId, BookShipmentRequest request, Guid userId, CancellationToken ct);
    Task<ShipmentResponse> GetForOrderAsync(Guid orderId, CancellationToken ct);
    Task<PagedResult<AwaitingShipmentResponse>> AwaitingAsync(PageQuery query, CancellationToken ct);
}