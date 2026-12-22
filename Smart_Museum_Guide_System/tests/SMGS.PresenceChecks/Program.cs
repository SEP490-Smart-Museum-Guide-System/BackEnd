using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using SMGS.API.Controllers;
using SMGS.Application.DTOs.Experience;
using SMGS.Application.DTOs.IndoorMap;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Identity;
using SMGS.Infrastructure.Services;

int checks = 0;
void Check(bool ok, string message) { if (!ok) throw new Exception(message); checks++; Console.WriteLine("PASS " + message); }
var connection = Environment.GetEnvironmentVariable("SMGS_TEST_CONNECTION") ?? throw new Exception("Set SMGS_TEST_CONNECTION; this suite uses an isolated schema.");
var schema = "smgs_presence_test_" + Guid.NewGuid().ToString("N");
var cs = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false }.ConnectionString;
var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory", schema)).Options;
var clock = new PresenceClock(DateTimeOffset.UtcNow);
await using var setup = new ApplicationDbContext(options);
var create = $"CREATE SCHEMA \"{schema}\""; var drop = $"DROP SCHEMA \"{schema}\" CASCADE";
await setup.Database.ExecuteSqlRawAsync(create);
WebApplication? host = null;
try
{
    await setup.GetService<IMigrator>().MigrateAsync("20261209103000_AddTourStateAndMaintenanceHandling");
    var preservedUser = new ApplicationUser { Id = Guid.NewGuid(), UserName = "presence-upgrade-sentinel" };
    var preservedMuseum = new Museum { Name = "Existing museum before presence upgrade" };
    setup.AddRange(preservedUser, preservedMuseum); await setup.SaveChangesAsync();
    var preservedTour = new Tour { MuseumId = preservedMuseum.Id, CreatedBy = preservedUser.Id, Title = "Existing tour must survive upgrade", Status = "draft" };
    setup.Add(preservedTour); await setup.SaveChangesAsync();
    await setup.Database.MigrateAsync(); await setup.Database.MigrateAsync();
    Check(await setup.Tours.AsNoTracking().AnyAsync(t => t.Id == preservedTour.Id && t.Title == "Existing tour must survive upgrade")
        && await setup.Museums.AsNoTracking().AnyAsync(m => m.Id == preservedMuseum.Id), "incremental migration and repeat preserve pre-existing tour/museum rows");
    var visitor = Guid.NewGuid(); var other = Guid.NewGuid(); var staff = Guid.NewGuid(); var stranger = Guid.NewGuid();
    setup.Users.AddRange(new[] { visitor, other, staff, stranger }.Select(id => new ApplicationUser { Id = id, UserName = id.ToString() }));
    var demoUser = setup.Users.Local.Single(u => u.Id == visitor);
    demoUser.Email = "demo@example.org";
    demoUser.NormalizedEmail = "DEMO@EXAMPLE.ORG";
    var role = await setup.Roles.FirstOrDefaultAsync(r => r.Name == RoleNames.Visitor)
        ?? setup.Roles.Add(new Microsoft.AspNetCore.Identity.IdentityRole<Guid>(RoleNames.Visitor) { Id = Guid.NewGuid() }).Entity;
    setup.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = visitor, RoleId = role.Id });
    var museum = new Museum { Name = "Presence A", Latitude = 0, Longitude = 0 };
    var foreign = new Museum { Name = "Presence B", Latitude = 1, Longitude = 1 };
    setup.Museums.AddRange(museum, foreign); await setup.SaveChangesAsync();
    var building = new Building { MuseumId = museum.Id, Name = "Main" }; setup.Buildings.Add(building); await setup.SaveChangesAsync();
    var floor = new Floor { BuildingId = building.Id, Name = "Tầng 1", LevelNo = 1 }; setup.Floors.Add(floor); await setup.SaveChangesAsync();
    var gallery = new Gallery { FloorId = floor.Id, Name = "Phòng gốm" }; setup.Galleries.Add(gallery); await setup.SaveChangesAsync();
    var artifact = new Artifact { MuseumId = museum.Id, GalleryId = gallery.Id, Name = "Bình gốm", QrCode = "presence-artifact" }; setup.Artifacts.Add(artifact);
    setup.StaffAssignments.Add(new() { UserId = staff, MuseumId = museum.Id });
    var visit = new Visit { MuseumId = museum.Id, VisitorId = visitor };
    var foreignVisit = new Visit { MuseumId = museum.Id, VisitorId = other };
    setup.Visits.AddRange(visit, foreignVisit); await setup.SaveChangesAsync();
    var map = new IndoorMap { MuseumId = museum.Id, FloorId = floor.Id, Name = "Tầng 1", ImageWidth = 100, ImageHeight = 100 };
    setup.IndoorMaps.Add(map); await setup.SaveChangesAsync();
    var nodes = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
    var entry = Guid.NewGuid(); var room = Guid.NewGuid(); var artMarker = Guid.NewGuid();
    var document = new MapDocument { Id = map.Id, MuseumId = museum.Id, FloorId = floor.Id, Revision = 1, Name = "Sơ đồ tầng 1", ImageWidth = 100, ImageHeight = 100,
        Nodes = nodes.Select((id, i) => new MapNode { Id = id, Label = "N" + i, X = i / 3d, Y = .5 }).ToList(),
        Markers = [ new() { Id = entry, Type = "entrance", Label = "Cổng chính", NodeId = nodes[0] },
            new() { Id = room, Type = "gallery", Label = "Phòng gốm", GalleryId = gallery.Id, NodeId = nodes[1] },
            new() { Id = artMarker, Type = "artifact", Label = artifact.Name, ArtifactId = artifact.Id, NodeId = nodes[2], IsDestination = true } ],
        Edges = [new() { Id = Guid.NewGuid(), FromNodeId = nodes[0], ToNodeId = nodes[1], IsAccessible = true },
            new() { Id = Guid.NewGuid(), FromNodeId = nodes[1], ToNodeId = nodes[2], IsAccessible = false }] };
    map.PublishedJson = JsonSerializer.Serialize(document); map.PublishedAt = clock.GetUtcNow().UtcDateTime; await setup.SaveChangesAsync();
    async Task<T> Run<T>(Func<MuseumPresenceService, Task<T>> action) { await using var db = new ApplicationDbContext(options); return await action(new(db, clock)); }
    async Task Denied(Func<Task> action, int status) { try { await action(); throw new Exception("Expected " + status); } catch (ExperienceException e) { Check(e.StatusCode == status, "denial " + status); } }
    var gps = new GpsAssessmentRequest(0, 0, 10, clock.GetUtcNow());
    Check((await Run(s => s.AssessGps(museum.Id, gps))).Status == "nearby", "fresh precise GPS is nearby, never confirmed");
    Check((await Run(s => s.Current(museum.Id, visitor, null))).Status == "unknown" && !await setup.Set<MuseumPresence>().AnyAsync(), "GPS assessment does not persist arrival or a location trail");
    foreach (var bad in new[] { gps with { IsLastKnown = true }, gps with { IsMocked = true }, gps with { AccuracyMeters = 100 },
        gps with { CapturedAt = clock.GetUtcNow().AddMinutes(-1) }, gps with { CapturedAt = clock.GetUtcNow().AddMinutes(1) } })
        Check((await Run(s => s.AssessGps(museum.Id, bad))).Status == "uncertain", "stale/mock/inaccurate/future GPS cannot establish nearby");
    Check((await Run(s => s.AssessGps(museum.Id, gps with { Latitude = 1 }))).Status == "outside", "far GPS is outside selected museum");
    Check((await Run(s => s.AssessGps(museum.Id, gps with { Latitude = .0013, AccuracyMeters = 30 }))).Status == "uncertain", "accuracy circle overlapping boundary is uncertain");
    var entryQr = await Run(s => s.QrText(museum.Id, map.Id, entry, staff, false));
    var roomQr = await Run(s => s.QrText(museum.Id, map.Id, room, staff, false));
    await Denied(async () => await Run(s => s.QrText(museum.Id, map.Id, entry, stranger, false)), 403);
    var request = new CheckpointScanRequest(entryQr, Guid.NewGuid(), visit.Id);
    var first = await Run(s => s.Scan(museum.Id, visitor, request));
    Check(first.IsFresh && first.Label == "Cổng chính" && first.MapId == map.Id, "entrance QR confirms museum and map anchor");
    await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Run(s => s.Scan(museum.Id, visitor, request))));
    Check(await setup.Set<MuseumPresence>().CountAsync() == 1, "concurrent retries persist exactly one observation");
    await Denied(async () => await Run(s => s.Scan(museum.Id, visitor, request with { Code = roomQr })), 409);
    await Denied(async () => await Run(s => s.Scan(foreign.Id, visitor, request with { VisitId = null, RequestId = Guid.NewGuid() })), 404);
    await Denied(async () => await Run(s => s.Scan(museum.Id, visitor, request with { VisitId = foreignVisit.Id, RequestId = Guid.NewGuid() })), 404);
    Check(!await setup.Set<VisitItem>().AnyAsync() && !await setup.Set<PointTransaction>().AnyAsync() && !await setup.Set<DailyQuizEntry>().AnyAsync(), "room/entrance QR does not award artifact progress, points or quiz unlocks");
    var route = JsonSerializer.SerializeToElement(await Run(s => s.Route(museum.Id, visitor, new(map.Id, null, artifact.Id, visit.Id))));
    Check(route.GetProperty("Route").GetProperty("NodeIds").GetArrayLength() == 3, "server routes from confirmed entrance to artifact");
    await Denied(async () => await Run(s => s.Route(museum.Id, visitor, new(map.Id, null, artifact.Id, visit.Id, true))), 422);
    clock.Advance(TimeSpan.FromSeconds(1));
    var roomPosition = await Run(s => s.Scan(museum.Id, visitor, new(roomQr, Guid.NewGuid(), visit.Id)));
    Check(roomPosition.GalleryName == gallery.Name && roomPosition.FloorName == floor.Name && roomPosition.NodeId == nodes[1], "room scan updates actual gallery/floor/node");
    clock.Advance(TimeSpan.FromMinutes(6));
    Check(!(await Run(s => s.Current(museum.Id, visitor, visit.Id))).IsFresh, "indoor anchor expires after five minutes");
    await Denied(async () => await Run(s => s.Route(museum.Id, visitor, new(map.Id, null, artifact.Id, visit.Id))), 409);
    Check((await Run(s => s.AssessGps(museum.Id, gps with { CapturedAt = clock.GetUtcNow() }))).Status == "nearby"
        && !(await Run(s => s.Current(museum.Id, visitor, visit.Id))).IsFresh, "GPS never refreshes an expired indoor anchor");
    var latest = await Run(s => s.ScanAny(visitor, new(roomQr, Guid.NewGuid(), visit.Id)));
    Check(latest.MuseumId == museum.Id && latest.IsFresh, "general scanner resolves museum from published QR");
    Check((await Run(s => s.Current(museum.Id, other, null))).Status == "unknown", "presence history is private to authenticated visitor");
    Check((await Run(s => s.Density(museum.Id))).Single().Count == 1, "repeat room scans count once");
    await Run(s => s.SetLimits(museum.Id, null, new(1, 3)));
    Check((await Run(s => s.Density(museum.Id))).Single().Level == "medium", "museum threshold");
    await Run(s => s.SetLimits(museum.Id, gallery.Id, new(2, 4)));
    Check((await Run(s => s.Density(museum.Id))).Single().Level == "low", "room override");
    await Denied(() => Run(s => s.SetLimits(museum.Id, gallery.Id, new(3, 3))), 400);
    await Run(s => s.SetLimits(museum.Id, gallery.Id, null));
    Check((await Run(s => s.Density(museum.Id))).Single().Level == "medium", "inherit default");
    var floor2 = new Floor { BuildingId = building.Id, Name = "Tầng 2", LevelNo = 2 }; setup.Floors.Add(floor2); await setup.SaveChangesAsync();
    var map2 = new IndoorMap { MuseumId = museum.Id, FloorId = floor2.Id, Name = "Tầng 2" }; setup.IndoorMaps.Add(map2); await setup.SaveChangesAsync();
    var upperNode = Guid.NewGuid(); var upperMarker = Guid.NewGuid();
    map2.PublishedJson = JsonSerializer.Serialize(new MapDocument { Id = map2.Id, MuseumId = museum.Id, FloorId = floor2.Id, Revision = 1,
        Nodes = [new() { Id = upperNode, Label = "Lối vào tầng 2" }],
        Markers = [new() { Id = upperMarker, Type = "entrance", Label = "Cửa tầng 2", NodeId = upperNode }] });
    await setup.SaveChangesAsync();
    var upperQr = await Run(s => s.QrText(museum.Id, map2.Id, upperMarker, staff, false));
    var upper = await Run(s => s.ScanAny(visitor, new(upperQr, Guid.NewGuid(), visit.Id)));
    Check(upper.MapId == map2.Id && upper.FloorName == floor2.Name, "new floor scan selects the correct published map/floor");
    await Denied(async () => await Run(s => s.Route(museum.Id, visitor, new(map.Id, null, artifact.Id, visit.Id))), 422);
    document.Nodes[1].Type = "stair";
    document.Nodes[1].ConnectorCode = "stairs-a";
    map.PublishedJson = JsonSerializer.Serialize(document);
    var upperDocument = JsonSerializer.Deserialize<MapDocument>(map2.PublishedJson!)!;
    upperDocument.Nodes[0].Type = "stair";
    upperDocument.Nodes[0].ConnectorCode = "stairs-a";
    map2.PublishedJson = JsonSerializer.Serialize(upperDocument);
    await setup.SaveChangesAsync();
    var scans = new SMGS.Application.Services.ArtifactService(
        new SMGS.Infrastructure.Repositories.ArtifactRepository(setup),
        new SMGS.Infrastructure.Repositories.ArtifactContentRepository(setup), new QrCodeService());
    artifact.IsActive = false;
    await setup.SaveChangesAsync();
    var blocked = await scans.ScanAsync(artifact.QrCode!);
    Check(blocked.StatusCode == 409 && blocked.Data == null && blocked.Message.Contains("bảo trì"), "maintenance QR has a specific error");
    Check((await scans.ScanAsync("unknown-test-code")).StatusCode == 404, "unknown QR remains distinct");
    var maps = new IndoorMapService(setup);
    var pin = (await maps.Published(map.Id)).Markers.Single(m => m.Id == artMarker);
    Check(pin.UnderMaintenance && pin.IsActive && !pin.IsDestination, "published pin visible but not routable");
    await Denied(() => Run(s => s.Route(museum.Id, visitor, new(map.Id, null, artifact.Id, visit.Id))), 409);
    await Denied(() => Run(s => s.Route(museum.Id, visitor, new(map.Id, nodes[2], null, visit.Id))), 409);
    artifact.IsActive = true;
    await setup.SaveChangesAsync();
    pin = (await maps.Published(map.Id)).Markers.Single(m => m.Id == artMarker);
    Check(!pin.UnderMaintenance && pin.IsDestination, "reopened without republishing");
    var acrossFloors = JsonSerializer.SerializeToElement(await Run(s =>
        s.Route(museum.Id, visitor, new(map.Id, null, artifact.Id, visit.Id))));
    var segments = acrossFloors.GetProperty("Segments");
    Check(segments.GetArrayLength() == 2 && segments[0].GetProperty("MapId").GetInt32() == map2.Id
        && segments[1].GetProperty("MapId").GetInt32() == map.Id
        && segments[0].GetProperty("ConnectorType").GetString() == "stair",
        "server routes from a confirmed QR on another floor through the published stairs");
    clock.Advance(TimeSpan.FromSeconds(1));
    setup.Add(new RecognitionHistory { UserId = visitor, VisitId = null, ArtifactId = artifact.Id, IsSuccess = true,
        Method = "qr", ConfirmedQrScan = true, RequestId = Guid.NewGuid(), RecognizedAt = clock.GetUtcNow().UtcDateTime });
    await setup.SaveChangesAsync();
    clock.Advance(TimeSpan.FromSeconds(1));
    setup.Add(new RecognitionHistory { UserId = visitor, VisitId = visit.Id, ArtifactId = artifact.Id, IsSuccess = true,
        Method = "image", RequestId = Guid.NewGuid(), RecognizedAt = clock.GetUtcNow().UtcDateTime });
    await setup.SaveChangesAsync();
    var recognized = await Run(s => s.Current(museum.Id, visitor, visit.Id));
    Check(recognized.ArtifactId == artifact.Id && recognized.MapId == map.Id && recognized.GalleryId == gallery.Id && recognized.ConfirmedAt < clock.GetUtcNow().UtcDateTime,
        "a newer artifact recognition replaces older checkpoint and supplies room/map");
    clock.Advance(TimeSpan.FromSeconds(1));
    await Run(s => s.ScanAny(visitor, new(roomQr, Guid.NewGuid(), visit.Id)));
    document.Revision = 2; map.PublishedJson = JsonSerializer.Serialize(document); await setup.SaveChangesAsync();
    Check(!(await Run(s => s.Current(museum.Id, visitor, visit.Id))).IsFresh, "republished map invalidates old checkpoint anchor");
    await Denied(async () => await Run(s => s.Scan(museum.Id, visitor, new(roomQr, Guid.NewGuid(), visit.Id))), 409);

    document.RoomZones = [new(gallery.Id, [new(0,0), new(1,0), new(1,1)])];
    map.PublishedJson = JsonSerializer.Serialize(document);
    await setup.SaveChangesAsync();
    await Run(s => s.ConfirmRoom(museum.Id, map.Id, gallery.Id, visitor));
    await Run(s => s.ConfirmRoom(museum.Id, map.Id, gallery.Id, other));
    await Run(s => s.SetLimits(museum.Id, null, new(1, 2)));
    Check((await Run(s => s.Density(museum.Id))).Single().Level == "high", "manual and QR share one count per user");
    await Denied(() => Run(s => s.ConfirmRoom(museum.Id, map.Id, -1, other)), 400);
    await Run(s => s.ConfirmRoom(museum.Id, map.Id, gallery.Id, staff));
    await Run(s => s.ConfirmRoom(museum.Id, map.Id, gallery.Id, stranger));
    await Run(s => s.SetLimits(museum.Id, null, new(2, 4)));
    var elapsed = 0;
    foreach (var (seconds, expected, level) in new[] {
        (299, 4, "high"), (300, 3, "medium"), (419, 3, "medium"),
        (420, 2, "medium"), (539, 2, "medium"), (540, 1, "low"), (599, 1, "low")
    })
    {
        clock.Advance(TimeSpan.FromSeconds(seconds - elapsed));
        elapsed = seconds;
        var estimate = (await Run(s => s.Density(museum.Id))).Single();
        Check(estimate.Count == expected && estimate.Level == level, $"weighted count and level at {seconds}s");
    }
    clock.Advance(TimeSpan.FromSeconds(1));
    Check((await Run(s => s.Density(museum.Id))).Single().Level == "none", "density expires after ten minutes");
    var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
    builder.Services.AddControllers().AddApplicationPart(typeof(MuseumPresenceController).Assembly);
    builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseNpgsql(cs));
    builder.Services.AddSingleton<TimeProvider>(clock); builder.Services.AddMemoryCache(); builder.Services.AddScoped<MuseumPresenceService>(); builder.Services.AddSingleton<IQrCodeService, QrCodeService>();
    var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("audit-presence-only-token-key-20261120-1234567890"));
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o => o.TokenValidationParameters = new() {
        ValidateIssuer = false, ValidateAudience = false, ValidateLifetime = true, ValidateIssuerSigningKey = true, IssuerSigningKey = key });
    builder.Services.AddAuthorization(); host = builder.Build(); host.UseAuthentication(); host.UseAuthorization(); host.MapControllers(); await host.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
    void Login(Guid id, string role) { var jwt = new JwtSecurityToken(claims: [new(ClaimTypes.NameIdentifier, id.ToString()), new(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddHours(1), signingCredentials: new(key, SecurityAlgorithms.HmacSha256)); client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt)); }
    Check((await client.GetAsync($"/api/museums/{museum.Id}/presence")).StatusCode == HttpStatusCode.Unauthorized, "HTTP requires login");
    var densityPath = $"/api/museums/{museum.Id}/density";
    Login(staff, RoleNames.Admin);
    Check((await client.PutAsJsonAsync(densityPath + "/limits", new { medium = 6, high = 11 })).IsSuccessStatusCode, "admin sets defaults");
    Check((await client.PutAsJsonAsync(densityPath + "/limits/" + gallery.Id, new { medium = 2, high = 4 })).IsSuccessStatusCode, "admin sets override");
    Check((await client.DeleteAsync(densityPath + "/limits/" + gallery.Id)).IsSuccessStatusCode, "admin restores defaults");
    Login(visitor, RoleNames.Visitor);
    Check((await client.PutAsJsonAsync(densityPath + "/limits", new { medium = 2, high = 4 })).StatusCode == HttpStatusCode.Forbidden, "visitor cannot edit limits");
    Check((await client.PostAsync($"{densityPath}/confirm/{map.Id}/{gallery.Id}", null)).IsSuccessStatusCode, "visitor confirms room");
    var density = await client.GetFromJsonAsync<JsonElement>(densityPath);
    Check(density.GetProperty("data").GetProperty("rooms")[0].GetProperty("count").GetInt32() == 1, "visitor receives aggregate");
    Check((await client.GetAsync($"/api/museums/{museum.Id}/presence/checkpoints/{map.Id}/{entry}/qr")).StatusCode == HttpStatusCode.Forbidden, "HTTP Visitor cannot mint staff QR");
    Check((await client.GetAsync($"/api/museums/{museum.Id}/presence")).IsSuccessStatusCode, "HTTP visitor can retrieve own presence");
    Check((await client.PostAsJsonAsync($"/api/museums/{museum.Id}/presence/gps-assessment", gps with { Latitude = 100 })).StatusCode == HttpStatusCode.BadRequest, "HTTP rejects invalid coordinates");
    clock.Advance(TimeSpan.FromMinutes(7));
    Check((await Run(s => s.Density(museum.Id))).Single().Count == 1, "half a visitor rounds up");
    var secondRoom = new Gallery { FloorId = floor.Id, Name = "Second room" };
    setup.Galleries.Add(secondRoom);
    await setup.SaveChangesAsync();
    document.RoomZones!.Add(new(secondRoom.Id, [new(0,0),new(0,1),new(1,1)]));
    map.PublishedJson = JsonSerializer.Serialize(document);
    await setup.SaveChangesAsync();
    await Run(s => s.ConfirmRoom(museum.Id, map.Id, secondRoom.Id, visitor));
    var moved = await Run(s => s.Density(museum.Id));
    Check(moved.Single(r => r.GalleryId == gallery.Id).Count == 0 &&
          moved.Single(r => r.GalleryId == secondRoom.Id).Count == 1, "new room replaces old signal at full weight");
    await Run(s => s.SetLimits(museum.Id, secondRoom.Id, new DensityLimits(1,2)));
    var claims = await Task.WhenAll(new[] { other, staff }.Select(user =>
        Run(s => s.StartIntent(museum.Id, secondRoom.Id, user, true))));
    Check(claims.Count(t => t.HasValue) == 1, "concurrent detours respect projected limit");
    var winner = claims[0].HasValue ? other : staff;
    var projected = (await Run(s => s.Density(museum.Id, visitor))).Single(r => r.GalleryId == secondRoom.Id);
    Check(projected.Level == "medium" && projected.ProjectedLevel == "high" && projected.Incoming == 1,
        "incoming changes routing only");
    Check((await Run(s => s.Density(museum.Id, winner))).All(r => r.Incoming == 0), "exclude own intent");
    var replacement = await Run(s => s.StartIntent(museum.Id, gallery.Id, winner, false));
    Check(await Run(s => s.EndIntent(museum.Id, winner, claims.Single(t => t.HasValue)!.Value)) == 0,
        "late cancellation cannot remove newer route");
    Check(await Run(s => s.EndIntent(museum.Id, visitor, replacement!.Value)) == 0, "owner-only cancellation");
    clock.Advance(TimeSpan.FromMinutes(5));
    Check((await Run(s => s.Density(museum.Id, visitor))).All(r => r.Incoming == 0), "route expires");
    setup.Add(new VisitItem { VisitId = visit.Id, ArtifactId = artifact.Id, LastVisitedAt = clock.GetUtcNow().UtcDateTime });
    await setup.SaveChangesAsync();
    var forecast = await client.GetFromJsonAsync<JsonElement>($"{densityPath}?routing=true&visitId={visit.Id}");
    var history = forecast.GetProperty("data").GetProperty("rooms").EnumerateArray().Where(r => r.GetProperty("visited").GetBoolean());
    Check(history.Single().GetProperty("galleryId").GetInt32() == gallery.Id, "routing uses only this visit's completed rooms");
    await Denied(() => Run(s => s.Density(museum.Id, visitor, foreignVisit.Id)), 404);
    var started = await client.PostAsync($"{densityPath}/intent/{gallery.Id}", null);
    var token = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("token").GetGuid();
    Check((await Run(s => s.Density(museum.Id, other))).Single(r => r.GalleryId == gallery.Id).Incoming == 1, "HTTP route counted");
    clock.Advance(TimeSpan.FromSeconds(1));
    await Run(s => s.ConfirmRoom(museum.Id, map.Id, gallery.Id, visitor));
    Check((await Run(s => s.Density(museum.Id, other))).Single(r => r.GalleryId == gallery.Id).Incoming == 0, "arrival clears forecast");
    Check((await client.DeleteAsync($"{densityPath}/intent/{token}")).IsSuccessStatusCode, "HTTP cancellation");
    var full = new RoomEstimate(1, 14, "high", new(5,10), false, 1, "high", false);
    var less = full with { GalleryId = 2, Count = 26, Incoming = 0, Limits = new(10,20) };
    Check(MuseumPresenceService.LessCrowded(full, less), "20 percentage points across different thresholds");
    Check(!MuseumPresenceService.LessCrowded(full, less with { Incoming = 1 }), "arrival erases overload advantage");
    Check(!MuseumPresenceService.LessCrowded(full, less with { ProjectedLevel = "none" }), "unknown cannot be a fallback");
    Check(forecast.GetProperty("data").GetProperty("rooms")[0].TryGetProperty("count", out _) &&
        forecast.GetProperty("data").GetProperty("rooms")[0].TryGetProperty("high", out _), "forecast exposes estimate and threshold");
    Login(stranger, RoleNames.MuseumStaff);
    Check((await client.GetAsync($"/api/museums/{museum.Id}/presence/checkpoints/{map.Id}/{entry}/qr")).StatusCode == HttpStatusCode.Forbidden, "HTTP staff assignment enforced");
    Login(staff, RoleNames.MuseumStaff);
    var png = await client.GetAsync($"/api/museums/{museum.Id}/presence/checkpoints/{map.Id}/{entry}/qr");
    Check(png.IsSuccessStatusCode && (await png.Content.ReadAsByteArrayAsync()).Take(4).SequenceEqual(new byte[] { 137, 80, 78, 71 }), "staff downloads real PNG checkpoint QR");
    var simulation = densityPath + "/simulation";
    var demoRequest = new SimulationRequest("demo@example.org", gallery.Id, "allBusy", 18);
    Login(stranger, RoleNames.MuseumStaff);
    Check((await client.PutAsJsonAsync(simulation, demoRequest)).StatusCode == HttpStatusCode.Forbidden, "staff cannot simulate");
    Login(staff, RoleNames.Admin);
    Check((await client.PutAsJsonAsync(simulation, demoRequest with { GalleryId = -1 })).StatusCode == HttpStatusCode.BadRequest, "invalid room rejected");
    Check((await client.PutAsJsonAsync(simulation, demoRequest)).IsSuccessStatusCode, "admin starts simulation");
    async Task<JsonElement[]> DemoRooms(Guid id, bool routing = true)
    {
        Login(id, RoleNames.Visitor);
        var response = await client.GetFromJsonAsync<JsonElement>(densityPath + "?routing=" + routing);
        return response.GetProperty("data").GetProperty("rooms").EnumerateArray().ToArray();
    }
    Check((await DemoRooms(visitor, false)).All(r => r.GetProperty("level").GetString() == "high"), "map shows all busy");
    Check((await client.DeleteAsync(simulation)).StatusCode == HttpStatusCode.Forbidden, "visitor cannot stop");
    Check((await DemoRooms(other)).All(r => r.GetProperty("count").GetInt32() < 11), "other visitor unaffected");
    clock.Advance(TimeSpan.FromMinutes(1));
    Check((await DemoRooms(visitor)).Count(r => r.GetProperty("level").GetString() == "high") == 1, "alternatives reopen");
    clock.Advance(TimeSpan.FromMinutes(1));
    Check((await DemoRooms(visitor)).All(r => r.GetProperty("level").GetString() != "high"), "target reopens");
    clock.Advance(TimeSpan.FromMinutes(8));
    Check((await DemoRooms(visitor)).All(r => r.GetProperty("count").GetInt32() == 0), "simulation expires");
    Login(staff, RoleNames.Admin);
    Check((await client.PutAsJsonAsync(simulation, demoRequest with { Scenario = "forecast", Count = 9 })).IsSuccessStatusCode, "admin starts forecast");
    Check((await DemoRooms(visitor)).Any(r => r.GetProperty("incoming").GetInt32() == 2), "forecast fills remaining capacity");
    Login(staff, RoleNames.Admin);
    Check((await client.DeleteAsync(simulation)).IsSuccessStatusCode, "admin stops simulation");
    Check((await DemoRooms(visitor)).All(r => r.GetProperty("count").GetInt32() == 0), "real counts restored");
    var atOpening = new DateTimeOffset(2026, 12, 14, 1, 0, 0, TimeSpan.Zero);
    const string hours = "08:00 - 17:00 (Thứ 2, Thứ 3, Thứ 7)";
    Check(GalleryMaintenance.Open(hours, atOpening) == true &&
        GalleryMaintenance.Open(hours, atOpening.AddMinutes(-1)) == false &&
        GalleryMaintenance.Open(hours, atOpening.AddHours(9)) == false &&
        GalleryMaintenance.Open(hours, atOpening.AddDays(-1)) == false &&
        GalleryMaintenance.Open("08:00 – 17:00 (Thứ hai – Chủ nhật)", atOpening.AddDays(-1)) == true &&
        GalleryMaintenance.Open("unknown", atOpening) == null, "Vietnamese opening hours and exact boundaries");
    museum.OpeningHours = hours;
    var hidden = new Artifact { Name = "Hidden", MuseumId = museum.Id, GalleryId = gallery.Id,
        QrCode = "hidden-qr", IsActive = false, UnavailableReason = "Riêng" };
    setup.Artifacts.Add(hidden);
    await setup.SaveChangesAsync();
    await setup.Artifacts.Where(a => a.Id == hidden.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, false));
    var schedule = new PresenceClock(atOpening.AddMinutes(-1));
    var maintenance = new GalleryMaintenance(setup, schedule, new NotificationService(setup));
    var routine = new CloseGallery("routine", "Vệ sinh", true);
    await Denied(() => maintenance.Change(museum.Id, gallery.Id, other, false, routine), 403);
    await Denied(() => maintenance.Change(museum.Id, gallery.Id, staff, true, routine with { ExpectedEnd = atOpening.AddHours(-1) }), 400);
    await maintenance.Change(museum.Id, gallery.Id, staff, true, routine with { ExpectedEnd = atOpening });
    schedule.Advance(TimeSpan.FromHours(1));
    var session = (await maintenance.Read(museum.Id)).Closures.Single();
    Check(session.ExpectedEnd == atOpening.UtcDateTime, "overdue room remains closed");
    var extend = new ExtendGallery(session.StartedAt, atOpening.AddHours(3));
    await Denied(() => maintenance.Extend(museum.Id, gallery.Id, other, false, extend), 403);
    await maintenance.Extend(museum.Id, gallery.Id, staff, false, extend);
    await Denied(() => maintenance.Extend(museum.Id, gallery.Id, staff, false, extend with { ExpectedEnd = atOpening.AddHours(2) }), 409);
    Check((await Run(s => s.ClosureTimes(museum.Id))).Single().ExpectedEnd == extend.ExpectedEnd.UtcDateTime, "visitor sees extension during open hours");
    Check((await maintenance.Read(museum.Id)).Closures.Count == 1 &&
        !await setup.Artifacts.AnyAsync(a => a.GalleryId == gallery.Id && a.IsActive), "closure survives opening and covers all exhibits");
    Check((await maps.Published(map.Id)).ClosedGalleryIds.Contains(gallery.Id), "closed room visible on map");
    Check(await setup.Notifications.AnyAsync(n => n.Type == "GALLERY_CLOSED" && n.RecipientId == visitor), "active visitor notified on closure");
    var crossing = new MapDocument {
        Nodes = [new() { Id = nodes[0], X = 0, Y = .5 }, new() { Id = nodes[1], X = 1, Y = .5 }],
        Edges = [new() { FromNodeId = nodes[0], ToNodeId = nodes[1] }],
        RoomZones = [new(gallery.Id, [new(.4,.4), new(.6,.4), new(.6,.6), new(.4,.6)])]
    };
    SMGS.Application.Services.RoomBoundaries.ExcludeClosedRooms(crossing, [gallery.Id]);
    Check(crossing.Edges.Count == 0, "path cannot cut through closed polygon");
    await Denied(() => scans.SetActiveAsync(artifact.Id, true), 409);
    await Denied(() => Run(s => s.StartIntent(museum.Id, gallery.Id, visitor, false)), 409);
    await maintenance.Change(museum.Id, gallery.Id, staff, true, null);
    Check(await setup.Artifacts.AnyAsync(a => a.Id == artifact.Id && a.IsActive) &&
        await setup.Artifacts.AnyAsync(a => a.Id == hidden.Id && !a.IsActive && a.UnavailableReason == "Riêng"), "reopen preserves independent maintenance");
    Check(await setup.Notifications.AnyAsync(n => n.Type == "GALLERY_REOPENED" && n.RecipientId == visitor), "active visitor notified on reopening");
    await Denied(() => maintenance.Change(museum.Id, gallery.Id, staff, true, routine), 409);
    await maintenance.Change(museum.Id, gallery.Id, staff, true, routine with { Mode = "emergency" });
    await Denied(() => maintenance.Extend(museum.Id, gallery.Id, staff, false, extend), 409);
    Check((await maintenance.Read(museum.Id)).Closures.Single().Emergency, "emergency closes during opening hours");
    await maintenance.Change(museum.Id, gallery.Id, staff, true, null);
    Console.WriteLine($"PASS {checks} presence checks: GPS accuracy/age, QR ownership/revision/idempotency, freshness, rooms, routing, no progress side effects and HTTP roles.");
}
finally
{
    if (host != null) { await host.StopAsync(); await host.DisposeAsync(); }
    await setup.Database.ExecuteSqlRawAsync(drop);
}
sealed class PresenceClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset value = now;
    public override DateTimeOffset GetUtcNow() => value;
    public void Advance(TimeSpan duration) => value += duration;
}


