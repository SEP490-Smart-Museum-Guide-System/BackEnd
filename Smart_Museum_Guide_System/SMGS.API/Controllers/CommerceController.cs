using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SMGS.Application.DTOs.Commerce;
using SMGS.Application.DTOs.Common;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;

namespace SMGS.API.Controllers;

// Shared by the content routes so access failures use the project's response envelope.
public class CommerceExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is CommerceException e)
        {
            context.Result = new ObjectResult(ResponseDto<object>.Fail(e.Message, e.StatusCode)) { StatusCode = e.StatusCode };
            context.ExceptionHandled = true;
        }
        else if (context.Exception is Microsoft.EntityFrameworkCore.DbUpdateException db &&
                 db.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            context.Result = new ConflictObjectResult(ResponseDto<object>.Fail("Dữ liệu trùng hoặc vừa được xử lý. Vui lòng tải lại.", 409));
            context.ExceptionHandled = true;
        }
    }
}

[ApiController]
[Route("api/commerce")]
[Authorize]
[TypeFilter(typeof(CommerceExceptionFilter))]
public class CommerceController(ICommerceService service) : ControllerBase
{
    private const string Managers = RoleNames.Admin + "," + RoleNames.MuseumStaff;
    private Guid UserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
        ? id : throw new CommerceException("Vui lòng đăng nhập.", 401);
    private bool Admin => User.IsInRole(RoleNames.Admin);
    private IActionResult Result<T>(T data, int status = 200) => StatusCode(status, ResponseDto<T>.Success(data, statusCode: status));

    [AllowAnonymous, HttpGet("museums/{museumId:int}/admission-offers")]
    public async Task<IActionResult> AdmissionOffers(int museumId) => Result(await service.AdmissionOffers(museumId, null, false));

    [Authorize(Roles = Managers), HttpGet("museums/{museumId:int}/admission-offers/manage")]
    public async Task<IActionResult> ManageAdmissionOffers(int museumId) => Result(await service.AdmissionOffers(museumId, UserId, Admin));

    [Authorize(Roles = Managers), HttpPost("museums/{museumId:int}/admission-offers")]
    public async Task<IActionResult> CreateAdmissionOffer(int museumId, AdmissionOfferRequest request) =>
        Result(await service.SaveAdmissionOffer(museumId, null, request, UserId, Admin), 201);

    [Authorize(Roles = Managers), HttpPut("museums/{museumId:int}/admission-offers/{id:int}")]
    public async Task<IActionResult> UpdateAdmissionOffer(int museumId, int id, AdmissionOfferRequest request) =>
        Result(await service.SaveAdmissionOffer(museumId, id, request, UserId, Admin));

    [HttpPost("museums/{museumId:int}/admission-orders")]
    public async Task<IActionResult> CreateAdmissionOrder(int museumId, AdmissionOrderRequest request) =>
        Result(await service.CreateAdmissionOrder(museumId, request, UserId), 201);

    [HttpGet("orders/{orderId:guid}/admission-ticket")]
    public async Task<IActionResult> AdmissionTicket(Guid orderId) => Result(await service.AdmissionTicketForBuyer(orderId, UserId));

    [HttpGet("orders/{orderId:guid}/items")]
    public async Task<IActionResult> AdmissionDetails(Guid orderId) => Result(await service.AdmissionDetails(orderId, UserId));

    [HttpPost("orders/{orderId:guid}/items/{item}/cancel")]
    public async Task<IActionResult> CancelAdmissionItem(Guid orderId, string item) =>
        Result(await service.CancelAdmissionItem(orderId, item, UserId));

    [Authorize(Roles = Managers), HttpPost("museums/{museumId:int}/admission/inspect")]
    public async Task<IActionResult> InspectAdmission(int museumId, AdmissionScanRequest request) =>
        Result(await service.InspectAdmission(museumId, request.Code, UserId, Admin));

    [Authorize(Roles = Managers), HttpPost("museums/{museumId:int}/admission/check-in")]
    public async Task<IActionResult> CheckInAdmission(int museumId, AdmissionCheckInRequest request) =>
        Result(await service.CheckInAdmission(museumId, request, UserId, Admin));

    [AllowAnonymous, HttpGet("museums/{museumId:int}/resources")]
    public async Task<IActionResult> Resources(int museumId) => Result(await service.Resources(museumId));

    [Authorize(Roles = Managers), HttpPost("museums/{museumId:int}/resources")]
    public async Task<IActionResult> CreateResource(int museumId, ResourceRequest request) =>
        Result(await service.ConfigureResource(museumId, null, request, UserId, Admin), 201);

    [Authorize(Roles = Managers), HttpPut("museums/{museumId:int}/resources/{id:int}")]
    public async Task<IActionResult> UpdateResource(int museumId, int id, ResourceRequest request) =>
        Result(await service.ConfigureResource(museumId, id, request, UserId, Admin));

    [AllowAnonymous, HttpGet("museums/{museumId:int}/products")]
    public async Task<IActionResult> Products(int museumId) => Result(await service.Products(museumId, false, null, false));

    [Authorize(Roles = Managers), HttpGet("museums/{museumId:int}/products/manage")]
    public async Task<IActionResult> ManageProducts(int museumId) => Result(await service.Products(museumId, true, UserId, Admin));

    [Authorize(Roles = Managers), HttpPost("museums/{museumId:int}/products")]
    public async Task<IActionResult> CreateProduct(int museumId, ProductRequest request) =>
        Result(await service.ConfigureProduct(museumId, null, request, UserId, Admin), 201);

    [Authorize(Roles = Managers), HttpPut("museums/{museumId:int}/products/{id:int}")]
    public async Task<IActionResult> UpdateProduct(int museumId, int id, ProductRequest request) =>
        Result(await service.ConfigureProduct(museumId, id, request, UserId, Admin));

    [HttpPost("orders")]
    public async Task<IActionResult> CreateOrder(OrderRequest request) => Result(await service.CreateOrder(request, UserId), 201);

    [HttpGet("orders/me")]
    public async Task<IActionResult> Orders(int page = 1, int pageSize = 20) => Result(await service.Orders(UserId, page, pageSize));

    [HttpPost("orders/{orderId:guid}/cancel")]
    public async Task<IActionResult> CancelOrder(Guid orderId) => Result(await service.CancelOrder(orderId, UserId));

    [HttpGet("wallet/me")]
    public async Task<IActionResult> Wallet() => Result(await service.Wallet(UserId));

    [HttpPost("orders/{orderId:guid}/payments/wallet")]
    public async Task<IActionResult> PayWithWallet(Guid orderId) => Result(await service.PayWithWallet(orderId, UserId));

    [Authorize(Roles = Managers), HttpGet("museums/{museumId:int}/orders")]
    public async Task<IActionResult> MuseumOrders(int museumId, int page = 1, int pageSize = 20) =>
        Result(await service.MuseumOrders(museumId, UserId, Admin, page, pageSize));

    [Authorize(Roles = Managers), HttpGet("orders/{orderId:guid}/manage")]
    public async Task<IActionResult> ManageOrder(Guid orderId) => Result(await service.ManageOrder(orderId, UserId, Admin));

    [HttpPost("orders/{orderId:guid}/payments")]
    public async Task<IActionResult> StartPayment(Guid orderId) => Result(await service.StartPayment(orderId, UserId));

    [HttpPost("orders/{orderId:guid}/payments/sepay")]
    public async Task<IActionResult> StartSePayPayment(Guid orderId) => Result(await service.StartSePayPayment(orderId, UserId));

    [HttpGet("orders/{orderId:guid}/transactions")]
    public async Task<IActionResult> Transactions(Guid orderId) => Result(await service.Transactions(orderId, UserId));

    [Authorize(Roles = Managers), HttpPost("payments/{attemptId:guid}/confirm")]
    public async Task<IActionResult> ConfirmPayment(Guid attemptId, ConfirmPaymentRequest request) =>
        Result(await service.ConfirmPayment(attemptId, request, UserId, Admin));

    [HttpPost("orders/{orderId:guid}/group-key")]
    public async Task<IActionResult> IssueGroupKey(Guid orderId) => Result(await service.IssueGroupKey(orderId, UserId));

    [HttpPost("passes/redeem")]
    public async Task<IActionResult> Redeem(RedeemKeyRequest request) => Result(await service.Redeem(request.Key, UserId));

    [HttpGet("passes/me")]
    public async Task<IActionResult> Passes(int page = 1, int pageSize = 20) => Result(await service.Passes(UserId, page, pageSize));

    [HttpGet("orders/{orderId:guid}/invoice")]
    public async Task<IActionResult> Invoice(Guid orderId) => Result(await service.Invoice(orderId, UserId));

    [Authorize(Roles = Managers), HttpGet("museums/{museumId:int}/revenue")]
    public async Task<IActionResult> Revenue(int museumId, DateTime from, DateTime to) =>
        Result(await service.Revenue(museumId, from, to, UserId, Admin));

    [Authorize(Roles = Managers), HttpGet("museums/{museumId:int}/revenue/orders")]
    public async Task<IActionResult> RevenueOrders(int museumId, DateTime from, DateTime to,
        [FromQuery] string? currency = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20) =>
        Result(await service.RevenueOrders(museumId, from, to, currency, page, pageSize, UserId, Admin));

    [Authorize(Roles = Managers), HttpGet("museums/{museumId:int}/visits/report")]
    public async Task<IActionResult> VisitReport(int museumId, DateTime from, DateTime to,
        [FromQuery] int? tourId = null, [FromQuery] string? status = null, [FromQuery] string? visitMode = null) =>
        Result(await service.VisitReport(museumId, from, to, UserId, Admin, tourId, status, visitMode));

    [Authorize(Roles = Managers), HttpGet("museums/{museumId:int}/reports/requests")]
    public async Task<IActionResult> ReportRequests(int museumId) =>
        Result(await service.GetReportRequests(museumId, UserId, Admin));

    [Authorize(Roles = Managers), HttpPost("museums/{museumId:int}/reports/export")]
    public async Task<IActionResult> ExportReport(int museumId, [FromBody] ExportReportRequest request)
    {
        var export = await service.ExportReport(museumId, request, UserId, Admin);
        Response.Headers["X-Report-Request-Id"] = export.Request.Id.ToString();
        Response.Headers["X-Report-Request-Status"] = export.Request.Status;
        return File(export.Content, export.ContentType, export.FileName);
    }

    [Authorize(Roles = $"{RoleNames.Admin},{RoleNames.Staff},{RoleNames.MuseumStaff}")]
    [HttpGet("refunds")]
    public async Task<IActionResult> GetRefunds(
        [FromQuery] int? museumId = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? scope = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        var privileged = Admin || User.IsInRole(RoleNames.Staff);
        return Result(await service.GetRefundList(museumId, from, to, scope, page, pageSize, UserId, privileged));
    }

    [Authorize(Roles = $"{RoleNames.Admin},{RoleNames.Staff}")]
    [HttpPost("orders/{orderId:guid}/refund")]
    public async Task<IActionResult> ProcessRefund(Guid orderId, [FromBody] ProcessRefundRequest request) =>
        Result(await service.ProcessRefund(orderId, UserId, request));

    [AllowAnonymous, HttpGet("resources/{resourceId:int}/access")]
    public async Task<IActionResult> Access(int resourceId) => Result(await service.Access(resourceId,
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null));
}
