using SMGS.Application.DTOs.Commerce;
using SMGS.Application.DTOs.Common;
using SMGS.Domain.Entities;

namespace SMGS.Application.Interfaces;

public interface ICommerceService
{
    Task<IReadOnlyList<AdmissionOffer>> AdmissionOffers(int museumId, Guid? staff, bool admin);
    Task<AdmissionOffer> SaveAdmissionOffer(int museumId, int? id, AdmissionOfferRequest request, Guid staff, bool admin);
    Task<OrderResponse> CreateAdmissionOrder(int museumId, AdmissionOrderRequest request, Guid buyer);
    Task<AdmissionTicketResponse> AdmissionTicketForBuyer(Guid orderId, Guid buyer);
    Task<CheckoutDetails> AdmissionDetails(Guid orderId, Guid buyer);
    Task<AdmissionTicketResponse> InspectAdmission(int museumId, string code, Guid staff, bool admin);
    Task<AdmissionCheckInResponse> CheckInAdmission(int museumId, AdmissionCheckInRequest request, Guid staff, bool admin);
    Task<CancellationResponse> CancelAdmissionItem(Guid orderId, string item, Guid buyer);
    Task EnsureMuseumManagement(int museumId, Guid staff, bool admin);
    Task<IReadOnlyList<CommerceResource>> Resources(int museumId);
    Task<CommerceResource> ConfigureResource(int museumId, int? id, ResourceRequest request, Guid staff, bool admin);
    Task<IReadOnlyList<ProductResponse>> Products(int museumId, bool includeInactive, Guid? staff, bool admin);
    Task<ProductResponse> ConfigureProduct(int museumId, int? id, ProductRequest request, Guid staff, bool admin);
    Task<OrderResponse> CreateOrder(OrderRequest request, Guid buyer);
    Task<IReadOnlyList<OrderResponse>> Orders(Guid buyer, int page, int pageSize);
    Task<CancellationResponse> CancelOrder(Guid orderId, Guid buyer);
    Task<WalletResponse> Wallet(Guid user);
    Task<PaymentAttempt> PayWithWallet(Guid orderId, Guid buyer);
    Task<PaymentAttempt> StartPayment(Guid orderId, Guid buyer);
    Task<SePayPaymentResponse> StartSePayPayment(Guid orderId, Guid buyer);
    Task<SePayWebhookResponse> SePayWebhook(byte[] rawBody, string signature, string timestamp);
    Task<IReadOnlyList<PaymentAttempt>> Transactions(Guid orderId, Guid buyer);
    Task<PaymentAttempt> ConfirmPayment(Guid attemptId, ConfirmPaymentRequest request, Guid staff, bool admin);
    Task<GroupKeyResponse> IssueGroupKey(Guid orderId, Guid buyer);
    Task<MuseumPass> Redeem(string key, Guid user);
    Task<IReadOnlyList<PassResponse>> Passes(Guid user, int page, int pageSize);
    Task<IReadOnlyList<OrderResponse>> MuseumOrders(int museumId, Guid staff, bool admin, int page, int pageSize);
    Task<ManagedOrderResponse> ManageOrder(Guid orderId, Guid staff, bool admin);
    Task<PurchaseInvoice> Invoice(Guid orderId, Guid buyer);
    Task<IReadOnlyList<RevenueResponse>> Revenue(int museumId, DateTime from, DateTime to, Guid staff, bool admin);
    Task<PaginatedResponseDto<RevenueSourceOrderDto>> RevenueOrders(int museumId, DateTime from, DateTime to, string? currency, int page, int pageSize, Guid staff, bool admin);
    Task<VisitReportResponse> VisitReport(int museumId, DateTime from, DateTime to, Guid staff, bool admin, int? tourId = null, string? visitStatus = null, string? visitMode = null);
    Task<ExportReportResult> ExportReport(int museumId, ExportReportRequest request, Guid staff, bool admin);
    Task<IReadOnlyList<ReportRequestDto>> GetReportRequests(int museumId, Guid staff, bool admin);
    Task<AccessResponse> Access(int resourceId, Guid? user);
    Task<bool> CanReadArtifact(int artifactId, Guid? user);
    Task<bool> CanUsePremiumArtifactFeatures(int artifactId, Guid? user);
    Task<PaginatedResponseDto<RefundListItemDto>> GetRefundList(int? museumId, DateTime? fromUtc, DateTime? toUtc, string? scope, int page, int pageSize, Guid staff, bool isPrivileged);
    Task<RefundExecutionResponse> ProcessRefund(Guid orderId, Guid staffId, ProcessRefundRequest request);
}
