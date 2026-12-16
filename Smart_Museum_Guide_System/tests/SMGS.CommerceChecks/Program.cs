using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using SMGS.API.Controllers;
using SMGS.Application.DTOs.Commerce;
using SMGS.Application.DTOs.Notification;
using SMGS.Application.Interfaces;
using SMGS.Application.Services;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Domain.Interfaces;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Identity;
using SMGS.Infrastructure.Services;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
}
static bool Valid(object value) => Validator.TryValidateObject(value, new ValidationContext(value), [], true);
Check(!Valid(new ProductRequest { Name = "Test", Price = -1, ResourceIds = [1] }), "Reject negative prices.");
Check(!Valid(new ProductRequest { Name = "Test", Price = 10, Seats = 0, ResourceIds = [1] }), "Reject zero seats.");
Check(!Valid(new ProductRequest { Name = "Test", Price = 10, Kind = "subscription", ResourceIds = [1] }), "Reject subscription product kind.");
Check(Valid(new AdmissionOfferRequest { Name = "Vé nhóm 5 người", Price = 180000, Seats = 5, IsActive = true }), "Accept group admission offer.");
Check(new AdmissionOfferRequest { Name = "Vé cá nhân", Price = 40000 }.Seats == 1, "Admission offer defaults to 1 seat.");
Check(!Valid(new AdmissionOfferRequest { Name = "Vé lỗi", Price = 40000, Seats = 0 }), "Reject zero-seat admission offer.");
Check(!Valid(new AdmissionOfferRequest { Name = "Vé lỗi", Price = 40000, Seats = 1001 }), "Reject admission offer over 1000 seats.");
Check(!Valid(new RedeemKeyRequest { Key = "guess" }), "Reject short keys.");
Check(Valid(new RedeemKeyRequest { Key = "Ab3Cd4Ef5G" }), "Accept ten-character group keys.");
Check(Valid(new RedeemKeyRequest { Key = new string('A', 64) }), "Accept previously issued hex group keys.");
Check(!Valid(new RedeemKeyRequest { Key = "Ab3Cd4Ef5G0" }), "Reject unexpected group key lengths.");
foreach (var name in new[] { nameof(CommerceController.ConfirmPayment), nameof(CommerceController.CreateResource),
    nameof(CommerceController.UpdateResource), nameof(CommerceController.CreateProduct), nameof(CommerceController.UpdateProduct),
    nameof(CommerceController.Revenue), nameof(CommerceController.RevenueOrders), nameof(CommerceController.VisitReport),
    nameof(CommerceController.ReportRequests), nameof(CommerceController.ExportReport), nameof(CommerceController.ManageOrder),
    nameof(CommerceController.ManageAdmissionOffers), nameof(CommerceController.CreateAdmissionOffer),
    nameof(CommerceController.UpdateAdmissionOffer), nameof(CommerceController.InspectAdmission), nameof(CommerceController.CheckInAdmission) })
{
    var auth = typeof(CommerceController).GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>();
    Check(auth?.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff, name + " requires museum managers.");
}
Check(typeof(CommerceController).GetMethod(nameof(CommerceController.GetRefunds))!.GetCustomAttribute<AuthorizeAttribute>()?.Roles == $"{RoleNames.Admin},{RoleNames.Staff},{RoleNames.MuseumStaff}", "GetRefunds requires Admin, Staff or MuseumStaff.");
Check(typeof(CommerceController).GetMethod(nameof(CommerceController.ProcessRefund))!.GetCustomAttribute<AuthorizeAttribute>()?.Roles == $"{RoleNames.Admin},{RoleNames.Staff}", "ProcessRefund requires Admin or Staff.");
Check(typeof(OrderResponse).GetProperty(nameof(OrderResponse.RefundedAmount)) is not null
    && typeof(OrderResponse).GetProperty(nameof(OrderResponse.CancelledAt)) is not null
    && typeof(OrderResponse).GetProperty(nameof(OrderResponse.DigitalCancelledAt)) is not null,
    "OrderResponse includes RefundedAmount, CancelledAt, and DigitalCancelledAt.");
foreach (var name in new[] { "Create", "Update", "Delete", "RegenerateQr" })
    Check(typeof(ArtifactsController).GetMethod(name)!.IsDefined(typeof(AuthorizeAttribute)) &&
        !typeof(ArtifactsController).GetMethod(name)!.IsDefined(typeof(AllowAnonymousAttribute)), "Artifact mutation cannot bypass premium configuration.");
Console.WriteLine("Commerce validation and authorization checks passed.");
var signingTime = DateTimeOffset.UtcNow;
var signingTimestamp = signingTime.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
const string testSecret = "commerce-check-secret";
string Sign(byte[] bytes, string timestamp) => "sha256=" + Convert.ToHexString(HMACSHA256.HashData(
    Encoding.UTF8.GetBytes(testSecret), Encoding.UTF8.GetBytes(timestamp + ".").Concat(bytes).ToArray()));
var signedBody = Encoding.UTF8.GetBytes("{\"content\":\"Thanh toán\"}");
var signature = Sign(signedBody, signingTimestamp);
Check(CommerceService.VerifySePaySignature(signedBody, signature, signingTimestamp, testSecret, signingTime), "Accept signed raw UTF-8 body.");
Check(!CommerceService.VerifySePaySignature(Encoding.UTF8.GetBytes("{}"), signature, signingTimestamp, testSecret, signingTime), "Reject changed body.");
Check(!CommerceService.VerifySePaySignature(signedBody, signature, signingTimestamp, "wrong", signingTime), "Reject wrong secret.");
Check(!CommerceService.VerifySePaySignature(signedBody, signature, signingTimestamp, testSecret, signingTime.AddMinutes(6)), "Reject expired timestamp.");
Check(!CommerceService.VerifySePaySignature(signedBody, signature, signingTimestamp, testSecret, signingTime.AddMinutes(-6)), "Reject future timestamp.");
Check(!CommerceService.VerifySePaySignature(signedBody, "sha256=" + new string('Z', 64), signingTimestamp, testSecret, signingTime), "Reject malformed hex.");
Check(!CommerceService.VerifySePaySignature(signedBody, signature, signingTimestamp, "", signingTime), "Reject missing secret.");
Check(typeof(SePayController).GetMethod("Webhook")!.IsDefined(typeof(AllowAnonymousAttribute)), "SePay webhook authenticates with HMAC, not JWT.");
Check(typeof(NotificationsController).IsDefined(typeof(AuthorizeAttribute))
    && !typeof(NotificationsController).GetMethods().Any(m => m.IsDefined(typeof(AllowAnonymousAttribute))),
    "NotificationsController requires authenticated user.");
foreach (var method in new[] { "GetMine", "GetUnreadCount", "MarkAsRead", "MarkAllAsRead", "Delete" })
    Check(typeof(NotificationsController).GetMethod(method) is not null, $"NotificationsController.{method} exists.");
Console.WriteLine("SePay signature, endpoint and NotificationsController checks passed.");
foreach (var action in new[] { nameof(VouchersController.Manage), nameof(VouchersController.Create), nameof(VouchersController.Update) })
    Check(typeof(VouchersController).GetMethod(action)!.GetCustomAttribute<AuthorizeAttribute>()?.Roles == RoleNames.Admin,
        "Only admins can change voucher offers.");
Check(typeof(MuseumsController).GetMethod(nameof(MuseumsController.Reactivate))!.GetCustomAttribute<AuthorizeAttribute>()?.Roles == RoleNames.Admin,
    "Only admins can reactivate museums.");
{
    var blockingRepo = new StubMuseumRepository(new(true, false, ActivePaidOrders: 2, InProgressVisits: 1, CancelledPendingOrders: 0));
    var blocked = await new MuseumService(blockingRepo).DeleteAsync(1);
    Check(blocked.StatusCode == 409 && blocked.Message.Contains("2 đơn vé/gói dịch vụ") && blocked.Message.Contains("1 lượt tham quan"),
        "MuseumService.DeleteAsync returns 409 when active paid orders or in-progress visits exist.");

    var cleanRepo = new StubMuseumRepository(new(true, false, ActivePaidOrders: 0, InProgressVisits: 0, CancelledPendingOrders: 3));
    var deleted = await new MuseumService(cleanRepo).DeleteAsync(1);
    Check(deleted.StatusCode == 200 && deleted.Message.Contains("3 đơn chờ thanh toán"),
        "MuseumService.DeleteAsync succeeds and reports cancelled pending orders.");

    var reactivated = await new MuseumService(cleanRepo).ReactivateAsync(1);
    Check(reactivated.StatusCode == 200 && reactivated.Data?.IsActive == true,
        "MuseumService.ReactivateAsync reactivates an inactive museum.");
}
Console.WriteLine("Museum deactivation and reactivation unit checks passed.");
if (!args.Contains("--database")) return;

var api = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../SMGS.API"));
var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(api, "appsettings.json"))
    .AddJsonFile(Path.Combine(api, "appsettings.Development.json"), true)
    .AddUserSecrets("smgs-api-local-development").AddEnvironmentVariables().Build();
var connection = Environment.GetEnvironmentVariable("SMGS_TEST_CONNECTION") ?? config.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Set SMGS_TEST_CONNECTION.");
var schema = "smgs_commerce_test_" + Guid.NewGuid().ToString("N");
var connectionBuilder = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false };
ApplicationDbContext Open() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionBuilder.ConnectionString).Options);
async Task<T> Run<T>(Func<CommerceService, Task<T>> action)
{
    await using var db = Open(); return await action(new CommerceService(db, Options.Create(new SePayOptions { EnableManualConfirmation = true })));
}
async Task Fails(Func<Task> action, int status)
{
    try { await action(); throw new Exception("Expected rejection " + status); }
    catch (CommerceException ex) { Check(ex.StatusCode == status, ex.Message); }
}
await using var setup = Open();
var createSchemaSql = $"CREATE SCHEMA \"{schema}\"";
var dropSchemaSql = $"DROP SCHEMA \"{schema}\" CASCADE";
await setup.Database.ExecuteSqlRawAsync(createSchemaSql);
try
{
    await setup.Database.ExecuteSqlRawAsync(setup.Database.GenerateCreateScript());
    var owner = Guid.NewGuid(); var staff = Guid.NewGuid(); var stranger = Guid.NewGuid();
    var members = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
    setup.Users.AddRange(new[] { owner, staff, stranger }.Concat(members).Select(id =>
        new ApplicationUser { Id = id, UserName = id.ToString(), NormalizedEmail = id + "@TEST" }));
    var museum = new Museum { Name = "Commerce checks" }; setup.Museums.Add(museum); await setup.SaveChangesAsync();
    setup.StaffAssignments.Add(new StaffAssignment { MuseumId = museum.Id, UserId = staff });
    var artifact = new Artifact { MuseumId = museum.Id, Name = "Premium artifact", AccessLevel = "premium" };
    setup.Artifacts.Add(artifact); await setup.SaveChangesAsync();
    var digital = await Run(s => s.ConfigureResource(museum.Id, null, new() { Name = "Content", ArtifactId = artifact.Id, AccessLevel = "premium" }, staff, false));
    await Fails(async () => await Run(s => s.ConfigureResource(museum.Id, null, new() { Name = "No access" }, stranger, false)), 403);
    await Fails(async () => await Run(s => s.ConfigureProduct(museum.Id, null, new() { Name = "Unconfirmed", Price = 100, ResourceIds = [digital.Id], IsActive = true }, staff, false)), 400);
    var product = await Run(s => s.ConfigureProduct(museum.Id, null, new() { Name = "Group digital service", Price = 100,
        Seats = 3, ValidityHours = 24, ResourceIds = [digital.Id], IsActive = true }, staff, false));
    if (args.Contains("--vouchers"))
    {
        var voucherService = new VoucherService(setup);
        await Fails(() => voucherService.Save(null, new("Vé không rõ phạm vi", "ticket", null, "percent", 20, 25)), 400);
        await Fails(() => voucherService.Save(null, new("Vượt mức giảm", "digital", null, "percent", 101, 25)), 400);
        var ticketOffer = await voucherService.Save(null, new("Giảm 20% vé", "ticket", museum.Id, "percent", 20, 50));
        var digitalOffer = await voucherService.Save(null, new("Giảm 10.000 đồng", "digital", null, "fixed", 10000, 25));
        await Fails(() => voucherService.Redeem(ticketOffer.Id, Guid.NewGuid(), stranger), 409);
        setup.Add(new PointTransaction { UserId = owner, Points = 75, Reason = "test", RefType = "test", RefId = 1, CreatedAt = DateTime.UtcNow });
        await setup.SaveChangesAsync();
        var requestId = Guid.NewGuid();
        async Task<RedeemedVoucher> RedeemTicket()
        {
            await using var context = Open();
            return await new VoucherService(context).Redeem(ticketOffer.Id, requestId, owner);
        }
        var redemptionResults = await Task.WhenAll(RedeemTicket(), RedeemTicket());
        Check(redemptionResults[0].Id == redemptionResults[1].Id, "Concurrent retries use one voucher and one point debit.");
        var ticketVoucher = redemptionResults[0];
        var digitalVoucher = await voucherService.Redeem(digitalOffer.Id, Guid.NewGuid(), owner);
        Check(await setup.Set<PointTransaction>().Where(t => t.UserId == owner).SumAsync(t => t.Points) == 0,
            "Voucher redemptions debit the configured point costs.");
        var visitDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2));
        var admission = await Run(s => s.SaveAdmissionOffer(museum.Id, null, new() { Name = "Vé", Price = 50000, IsActive = true }, staff, false));
        var combined = new AdmissionOrderRequest
        {
            ProductId = admission.Id, Quantity = 1, DigitalProductId = product.Id, BuyerName = "Buyer",
            VisitDate = visitDate, VoucherId = ticketVoucher.Id, CheckoutRequestId = Guid.NewGuid()
        };
        await Fails(() => Run(s => s.CreateAdmissionOrder(museum.Id, combined, stranger)), 404);
        var combinedOrder = await Run(s => s.CreateAdmissionOrder(museum.Id, combined, owner));
        var components = await Run(s => s.AdmissionDetails(combinedOrder.Id, owner));
        Check(combinedOrder.Amount == 40100 && combinedOrder.VoucherDiscount == 10000
            && components.TicketAmount == 40000 && components.DigitalAmount == 100,
            "20 percent applies only to the ticket component in a combined order.");
        Check((await Run(s => s.CreateAdmissionOrder(museum.Id, combined, owner))).Id == combinedOrder.Id,
            "Retrying checkout after a lost response returns the same discounted order.");
        combined.CheckoutRequestId = Guid.NewGuid();
        await Fails(() => Run(s => s.CreateAdmissionOrder(museum.Id, combined, owner)), 409);
        await Run(s => s.CancelOrder(combinedOrder.Id, owner));
        Check((await voucherService.Mine(owner)).Any(v => v.Id == ticketVoucher.Id), "Unpaid cancellation returns the voucher.");
        combined.VoucherId = digitalVoucher.Id;
        var digitalOrder = await Run(s => s.CreateAdmissionOrder(museum.Id, combined, owner));
        components = await Run(s => s.AdmissionDetails(digitalOrder.Id, owner));
        Check(digitalOrder.Amount == 50000 && components.TicketAmount == 50000 && components.DigitalAmount == 0,
            "Fixed digital discount is capped at the service subtotal and never reduces ticket money.");
        var customCombo = new AdmissionOrderRequest
        {
            ProductId = admission.Id, Quantity = 2, DigitalProductId = product.Id, CustomSeats = 6,
            BuyerName = "Custom Combo Buyer", VisitDate = visitDate, CheckoutRequestId = Guid.NewGuid()
        };
        var customComboOrder = await Run(s => s.CreateAdmissionOrder(museum.Id, customCombo, owner));
        var customComboDetails = await Run(s => s.AdmissionDetails(customComboOrder.Id, owner));
        Check(customComboOrder.Seats == 6 && customComboDetails.TicketAmount == 100000 && customComboDetails.DigitalAmount == 200,
            "Combined admission order supports custom digital seats and computes unit-priced digital subtotal.");
        var customAdmissionOnly = new AdmissionOrderRequest
        {
            ProductId = admission.Id, Quantity = 2, CustomSeats = 6,
            BuyerName = "Admission Only", VisitDate = visitDate, CheckoutRequestId = Guid.NewGuid()
        };
        await Fails(() => Run(s => s.CreateAdmissionOrder(museum.Id, customAdmissionOnly, owner)), 400);
        var pairProduct = await Run(s => s.ConfigureProduct(museum.Id, null, new() { Name = "Pair digital", Price = 70000,
            Seats = 2, ValidityHours = 24, ResourceIds = [digital.Id], IsActive = true }, staff, false));
        var soloProduct = await Run(s => s.ConfigureProduct(museum.Id, null, new() { Name = "Solo digital", Price = 35000,
            Seats = 1, ValidityHours = 24, ResourceIds = [digital.Id], IsActive = true }, staff, false));
        setup.WalletTransactions.AddRange(
            new WalletTransaction { UserId = owner, Amount = 100000, Currency = "VND", Type = "refund", Description = "seed A" },
            new WalletTransaction { UserId = members[0], Amount = 100000, Currency = "VND", Type = "refund", Description = "seed B" });
        await setup.SaveChangesAsync();
        var orderA = await Run(s => s.CreateOrder(new() { ProductId = pairProduct.Id, VisitDate = visitDate,
            BuyerName = "Friend A", CheckoutRequestId = Guid.NewGuid() }, owner));
        await Run(s => s.PayWithWallet(orderA.Id, owner));
        var orderB = await Run(s => s.CreateOrder(new() { ProductId = soloProduct.Id, VisitDate = visitDate,
            BuyerName = "Friend B", CheckoutRequestId = Guid.NewGuid() }, members[0]));
        await Run(s => s.PayWithWallet(orderB.Id, members[0]));
        var keyA = await Run(s => s.IssueGroupKey(orderA.Id, owner));
        Check(keyA.RemainingClaims == 1, "2-person order starts with 1 remaining claim for sharing.");
        await Fails(() => Run(s => s.Redeem(keyA.Key, members[0])), 409);
        Check(await setup.MuseumPasses.CountAsync(p => p.OrderId == orderA.Id) == 1,
            "Rejected duplicate-day redeem does not consume Friend A's group key slot.");
        Check(await setup.MuseumPasses.CountAsync(p => p.UserId == members[0]) == 1,
            "Friend B keeps only their own pass and does not receive a pass from Friend A's key.");
        await Run(s => s.Redeem(keyA.Key, members[1]));
        Check(await setup.MuseumPasses.CountAsync(p => p.OrderId == orderA.Id) == 2,
            "Friend C without an existing same-day pass can still claim the remaining slot.");
        var clock = new VoucherClock(new DateTimeOffset(2027, 1, 31, 16, 59, 59, TimeSpan.Zero));
        var timed = new VoucherService(setup, clock);
        var limited = await timed.Save(null, new("Timed", "ticket", museum.Id, "fixed", 10, 1, true, new(2027, 1, 31), 30));
        setup.Add(new PointTransaction { UserId = stranger, Points = 2, Reason = "test", RefType = "test", RefId = 2, CreatedAt = DateTime.UtcNow });
        await setup.SaveChangesAsync();
        var lastRequest = Guid.NewGuid();
        var issued = await timed.Redeem(limited.Id, lastRequest, stranger);
        Check(issued.ExpiresAt == clock.Now.UtcDateTime.AddDays(30), "Redemption grants the full validity period.");
        clock.Now = clock.Now.AddSeconds(1);
        Check(!(await timed.List(false)).Any(o => o.Id == limited.Id), "Offer closes at midnight in Vietnam.");
        await Fails(() => timed.Redeem(limited.Id, Guid.NewGuid(), stranger), 409);
        Check((await timed.Redeem(limited.Id, lastRequest, stranger)).Id == issued.Id, "Retry survives closing time.");
        Check(ticketVoucher.ExpiresAt == null, "Legacy voucher has no retroactive expiry.");
        clock.Now = new DateTimeOffset(issued.ExpiresAt!.Value);
        combined.VisitDate = DateOnly.FromDateTime(clock.Now.UtcDateTime.AddDays(2));
        combined.VoucherId = issued.Id;
        combined.CheckoutRequestId = Guid.NewGuid();
        await using var expiredCheckout = Open();
        await Fails(() => new CommerceService(expiredCheckout, timeProvider: clock).CreateAdmissionOrder(museum.Id, combined, stranger), 409);
        Console.WriteLine("Voucher integration checks passed.");
        return;
    }
    var order = await Run(s => s.CreateOrder(new() { ProductId = product.Id, BuyerName = "Buyer", BuyerDetails = new() { ["email"] = "buyer@example.test" } }, owner));
    Check(!await Run(s => s.CanReadArtifact(artifact.Id, owner)), "Unpaid order grants no access.");
    var first = await Run(s => s.StartPayment(order.Id, owner));
    Check((await Run(s => s.StartPayment(order.Id, owner))).Id == first.Id, "Repeated pending requests reuse attempt.");
    await Fails(async () => await Run(s => s.ConfirmPayment(first.Id, new() { Succeeded = true, Reference = "unauthorized" }, stranger, false)), 403);
    await Run(s => s.ConfirmPayment(first.Id, new() { FailureReason = "Declined" }, staff, false));
    var second = await Run(s => s.StartPayment(order.Id, owner));
    Check(second.Id != first.Id, "Retry must be a new transaction.");
    await Run(s => s.ConfigureProduct(museum.Id, product.Id, new() { Name = "Changed", Price = 999,
        Seats = 6, ValidityHours = 48, ResourceIds = [digital.Id], IsActive = true }, staff, false));
    var confirm = new ConfirmPaymentRequest { Succeeded = true, Reference = "manual-test-" + Guid.NewGuid() };
    await using (var guarded = Open())
        await Fails(async () => await new CommerceService(guarded).ConfirmPayment(second.Id, confirm, staff, false), 403);
    await using (var unchanged = Open())
        Check((await unchanged.PaymentAttempts.SingleAsync(a => a.Id == second.Id)).Status == "pending"
            && !await unchanged.PurchaseInvoices.AnyAsync(i => i.OrderId == order.Id), "Disabled manual confirmation cannot grant access or create an invoice.");
    await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Run(s => s.ConfirmPayment(second.Id, confirm, staff, false))));
    Check((await Run(s => s.Transactions(order.Id, owner))).Count == 2, "Preserve failed and succeeded attempts.");
    var invoice = await Run(s => s.Invoice(order.Id, owner));
    Check(invoice.Amount == 100 && invoice.ProductName == "Group digital service" && invoice.Seats == 3, "Invoice uses purchase snapshot.");
    Check(await setup.PurchaseInvoices.CountAsync(i => i.OrderId == order.Id) == 1, "Concurrent confirmations create one invoice.");
    await Fails(async () => await Run(s => s.Invoice(order.Id, stranger)), 404);
    await Fails(async () => await Run(s => s.StartPayment(order.Id, owner)), 409);
    var oldKey = await Run(s => s.IssueGroupKey(order.Id, owner));
    var key = await Run(s => s.IssueGroupKey(order.Id, owner));
    await Fails(async () => await Run(s => s.Redeem(oldKey.Key, members[0])), 404);
    var redeemed = await Task.WhenAll(members.Select(async user =>
    {
        try { await Run(s => s.Redeem(key.Key, user)); return user; }
        catch (CommerceException e) when (e.StatusCode == 409) { return Guid.Empty; }
    }));
    Check(redeemed.Count(id => id != Guid.Empty) == 3, "Concurrent claims cannot exceed paid seats.");
    var member = redeemed.First(id => id != Guid.Empty);
    var pass = await Run(s => s.Redeem(key.Key, member));
    Check(await setup.MuseumPasses.CountAsync(p => p.OrderId == order.Id) == 3, "Repeated claim does not consume seats.");
    Check(await Run(s => s.CanReadArtifact(artifact.Id, member)), "Claimed pass opens purchased content.");
    Check(!await Run(s => s.CanReadArtifact(artifact.Id, stranger)), "Other accounts cannot use purchased content.");
    Check(pass.RevokedAt > DateTime.UtcNow, "Pass expiration is scheduled date plus package validity.");
    Check((await Run(s => s.Redeem(key.Key, member))).Id == pass.Id, "Repeat claim returns the existing active pass.");
    var report = await Run(s => s.Revenue(museum.Id, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1), staff, false));
    Check(report.Single() is { Revenue: 100, PaidOrders: 1, FailedAttempts: 1 }, "Revenue counts successful orders once and retains failures.");
    var otherMuseum = new Museum { Name = "Other museum" }; setup.Museums.Add(otherMuseum);
    await setup.SaveChangesAsync();
    var visitStart = DateTime.UtcNow.AddHours(-2);
    var completedVisit = new Visit { VisitorId = owner, MuseumId = museum.Id, StartedAt = visitStart, Status = VisitStatus.Completed, CompletedAt = visitStart.AddHours(1), TourVersionId = 1 };
    var activeVisit = new Visit { VisitorId = owner, MuseumId = museum.Id, StartedAt = visitStart.AddMinutes(5), Status = VisitStatus.InProgress, PersonalizedTourId = Guid.NewGuid() };
    var otherVisit = new Visit { VisitorId = stranger, MuseumId = otherMuseum.Id, StartedAt = visitStart, Status = VisitStatus.Completed, CompletedAt = visitStart.AddMinutes(40) };
    setup.Visits.AddRange(completedVisit, activeVisit, otherVisit); await setup.SaveChangesAsync();
    setup.Set<VisitItem>().AddRange(new VisitItem { VisitId = completedVisit.Id, ArtifactId = artifact.Id, LastVisitedAt = visitStart.AddMinutes(10) },
        new VisitItem { VisitId = activeVisit.Id, ArtifactId = artifact.Id, LastVisitedAt = visitStart.AddMinutes(15) });
    await setup.SaveChangesAsync();
    var visitReport = await Run(s => s.VisitReport(museum.Id, visitStart.AddMinutes(-1), visitStart.AddHours(3), staff, false));
    Check(visitReport is { TotalVisits: 2, UniqueVisitors: 1, GuidedVisits: 2, CompletedVisits: 1, ArtifactViews: 2 }, "Visit report uses museum-scoped start-time cohort and counts TourVersionId/PersonalizedTourId.");
    Check(visitReport.PopularArtifacts.Single() is { ArtifactId: var popularId, VisitCount: 2 } && popularId == artifact.Id,
        "Popular artifact counts visit items in selected museum.");
    Check(visitReport.DailyStats.Sum(d => d.Visits) == 2 && visitReport.DailyStats.Sum(d => d.CompletedVisits) == 1,
        "DailyStats aggregates visits and completions by Vietnam date.");
    await Fails(async () => await Run(s => s.VisitReport(otherMuseum.Id, visitStart.AddMinutes(-1), visitStart.AddHours(3), staff, false)), 403);
    await using (var db = Open())
    {
        var o = await db.PurchaseOrders.SingleAsync(o => o.Id == order.Id); o.ExpiresAt = DateTime.UtcNow.AddSeconds(-1); await db.SaveChangesAsync();
    }
    Check(!await Run(s => s.CanReadArtifact(artifact.Id, redeemed.Last(id => id != Guid.Empty))), "Expired group passes cannot read content.");
    await Run(s => s.ConfigureResource(museum.Id, digital.Id, new() { Name = "Now free", ArtifactId = artifact.Id, AccessLevel = "free" }, staff, false));
    Check(await Run(s => s.CanReadArtifact(artifact.Id, null)), "Free content works anonymously.");
    async Task<T> SePayRun<T>(Func<CommerceService, Task<T>> action)
    {
        await using var db = Open();
        return await action(new CommerceService(db, Options.Create(new SePayOptions { WebhookSecret = testSecret })));
    }
    var sepayOrder = await Run(s => s.CreateOrder(new() { ProductId = product.Id, BuyerName = "SePay buyer" }, owner));
    var qr = await SePayRun(s => s.StartSePayPayment(sepayOrder.Id, owner));
    Check(qr.Amount == sepayOrder.Amount && qr.QrUrl.Contains("amount=999") && qr.QrUrl.Contains("acc=11140845389"), "QR uses order amount and configured account.");
    Check((await SePayRun(s => s.StartSePayPayment(sepayOrder.Id, owner))).Id == qr.Id, "Repeated QR requests reuse pending attempt.");
    await Fails(async () => await SePayRun(s => s.StartSePayPayment(sepayOrder.Id, stranger)), 404);
    byte[] Payload(long id, decimal amount, string account = "11140845389", string type = "in") => JsonSerializer.SerializeToUtf8Bytes(new
    { id, gateway = "TPBank", accountNumber = account, transferType = type, transferAmount = amount, content = "Thanh toan " + qr.TransferContent });
    Task<SePayWebhookResponse> Deliver(byte[] bytes) => SePayRun(s => s.SePayWebhook(bytes, Sign(bytes, signingTimestamp), signingTimestamp));
    await Fails(async () => await SePayRun(s => s.SePayWebhook(Payload(90001, qr.Amount), "bad", signingTimestamp)), 401);
    Check(!(await Deliver(Payload(90001, qr.Amount - 1))).Processed, "Reject wrong amount.");
    Check(!(await Deliver(Payload(90001, qr.Amount, "other"))).Processed, "Ignore another receiving account.");
    Check(!(await Deliver(Payload(90001, qr.Amount, type: "out"))).Processed, "Ignore outgoing transfers.");
    var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Deliver(Payload(90001, qr.Amount))));
    Check(results.All(r => r.Success && r.Processed), "Concurrent duplicate webhooks acknowledge same payment.");
    Check(!(await Deliver(Payload(90002, qr.Amount))).Processed, "A second transfer cannot settle a paid order twice.");
    Check((await Run(s => s.Transactions(sepayOrder.Id, owner))).Single().Reference == "SEPAY:90001", "Persist SePay transaction id.");
    Check((await Run(s => s.Invoice(sepayOrder.Id, owner))).Amount == qr.Amount, "Webhook creates invoice.");
    await using (var verify = Open())
    {
        Check(await verify.PurchaseInvoices.CountAsync(i => i.OrderId == sepayOrder.Id) == 1, "Duplicate webhooks create one invoice.");
        Check((await verify.PurchaseOrders.SingleAsync(o => o.Id == sepayOrder.Id)).Status == "paid", "Webhook marks order paid.");
    }
    Console.WriteLine("Commerce and SePay PostgreSQL checks passed.");
}
finally
{
    // Only the randomly named schema created above is removed.
    await setup.Database.ExecuteSqlRawAsync(dropSchemaSql);
}

sealed class VoucherClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class StubMuseumRepository(MuseumDeactivationResult deactivateResult) : IMuseumRepository
{
    private readonly Museum museum = new() { Id = 1, Name = "Test Museum", IsActive = false };
    public Task<(IList<MuseumDiscoveryItem> Items, int TotalCount)> DiscoverAsync(MuseumDiscoveryQuery query, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<Museum?> GetByIdAsync(int id, CancellationToken cancellationToken = default) => Task.FromResult<Museum?>(id == 1 ? museum : null);
    public Task<(IList<Museum> Items, int TotalCount)> GetPagedAsync(string? keyword, bool? isActive, int page, int pageSize) => throw new NotImplementedException();
    public Task<bool> ExistsByNameAsync(string name, int? excludeId = null) => Task.FromResult(false);
    public Task<Museum> CreateAsync(Museum m) => Task.FromResult(m);
    public Task UpdateAsync(Museum m) => Task.CompletedTask;
    public Task<MuseumDeactivationResult> DeactivateAsync(int id, CancellationToken cancellationToken = default) => Task.FromResult(deactivateResult);
}

