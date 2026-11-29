using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Microsoft.AspNetCore.Mvc;
using SMGS.API.Controllers;
using SMGS.Application.DTOs.Common;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Repositories;

internal static class DatabaseChecks
{
    public static async Task RunAsync()
    {
        var api = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../SMGS.API"));
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(api, "appsettings.json"))
            .AddJsonFile(Path.Combine(api, "appsettings.Development.json"), true)
            .AddUserSecrets("smgs-api-local-development").AddEnvironmentVariables().Build();
        var connection = Environment.GetEnvironmentVariable("SMGS_TEST_CONNECTION") ?? config.GetConnectionString("DefaultConnection");
        var schema = "smgs_discovery_test_" + Guid.NewGuid().ToString("N");
        var builder = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false };
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(builder.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", schema)).Options);
        // Identifier is generated locally from a fixed prefix and Guid N, never input.
        var createSchemaSql = $"CREATE SCHEMA \"{schema}\"";
        var dropSchemaSql = $"DROP SCHEMA \"{schema}\" CASCADE";
        await db.Database.ExecuteSqlRawAsync(createSchemaSql);
        try
        {
            // The removed historical migrations cannot prove an upgrade. Test the shipped baseline honestly.
            await db.Database.MigrateAsync();
            var auditTime = DateTime.UtcNow.AddHours(-1);
            db.AuditEvents.AddRange(
                new AuditEvent { OccurredAt = auditTime, Category = "artifacts", Action = "update", Actor = "Admin Test", Target = "HV001", Outcome = "success" },
                new AuditEvent { OccurredAt = auditTime.AddMinutes(5), Category = "artifacts", Action = "update", Actor = "Admin Test", Target = "HV001", Outcome = "success" },
                new AuditEvent { OccurredAt = auditTime.AddMinutes(6), Category = "accounts", Action = "update", Actor = "Admin Test", Target = "HV001", Outcome = "success" });
            await db.SaveChangesAsync();
            var auditQuery = await new AuditEventsController(db).List(CancellationToken.None,
                category: "artifacts", action: "update", actor: "admin test", target: "hv001", outcome: "success",
                from: auditTime.AddMinutes(-1), to: auditTime.AddMinutes(10), page: 2, pageSize: 1);
            var auditPage = ((OkObjectResult)auditQuery).Value as ResponseDto<PaginatedResponseDto<AuditEvent>>;
            Check(auditPage?.Data is { TotalCount: 2, Page: 2 } auditResult &&
                Math.Abs((auditResult.Items.Single().OccurredAt - auditTime).TotalMilliseconds) < 1,
                "PostgreSQL audit query must filter, count and paginate newest first.");
            db.Museums.Add(new Museum { Name = "Unassigned city" });
            await db.SaveChangesAsync();
            await db.Database.MigrateAsync();
            Check(await db.Cities.CountAsync() == 34, "City seed missing.");
            Check((await db.Museums.SingleAsync()).CityCode is null, "Repeat migration changed existing data.");
            var near = new Museum { Name = "Test Near", CityCode = "79", Latitude = 0, Longitude = 1 };
            var tied = new Museum { Name = "Test Tied", CityCode = "79", Latitude = 0, Longitude = 1 };
            var far = new Museum { Name = "Test Far", CityCode = "79", Latitude = 0, Longitude = 2 };
            db.Museums.AddRange(near, tied, far,
                new() { Name = "Test Unknown", CityCode = "79" },
                new() { Name = "Test Inactive", CityCode = "79", IsActive = false, Latitude = 0, Longitude = 0 },
                new() { Name = "Test Other city", CityCode = "01", Latitude = 0, Longitude = 0 },
                new() { Name = "Dateline", CityCode = "01", Latitude = 0, Longitude = -179 },
                new() { Name = "Antipode", CityCode = "01", Latitude = 0, Longitude = 180 });
            await db.SaveChangesAsync();
            var repo = new MuseumRepository(db);
            var categories = await db.Set<MuseumCategory>().OrderBy(x => x.DisplayOrder).ToListAsync();
            Check(categories.Count == 12 && categories[0].Code == "history", "Categories must seed once in display order.");
            near.Categories.Add(new MuseumCategoryAssignment { CategoryId = categories[0].Id });
            near.Categories.Add(new MuseumCategoryAssignment { CategoryId = categories[1].Id });
            await db.SaveChangesAsync();
            foreach (var category in categories.Take(2))
            {
                var filtered = await repo.DiscoverAsync(new MuseumDiscoveryQuery
                {
                    CategoryId = category.Id, Keyword = "near", SortBy = "name", LanguageCode = "en",
                    IsActive = true, Page = 1, PageSize = 1
                });
                Check(filtered.TotalCount == 1 && filtered.Items.Single().Museum.Categories.Count == 2,
                    "Category and keyword filter must run before paging without duplicate rows.");
            }

            var query = new MuseumDiscoveryQuery { Keyword = "test", CityCode = "79", IsActive = true,
                Latitude = 0, Longitude = 0, SortBy = "distance", Page = 1, PageSize = 1 };
            var first = await repo.DiscoverAsync(query);
            Check(first.TotalCount == 4 && first.Items.Single().Museum.Id == near.Id, "Filters/sort must run before pagination.");
            Check(Math.Abs(first.Items[0].DistanceKm!.Value - 111.1949) < 0.001, "Haversine result wrong.");
            query.Page = 2;
            Check((await repo.DiscoverAsync(query)).Items.Single().Museum.Id == tied.Id, "Equal distance ordering unstable.");
            query.Page = 4;
            Check((await repo.DiscoverAsync(query)).Items.Single().DistanceKm is null, "Unknown location must sort last.");
            query.Page = 1; query.Keyword = "Dateline"; query.CityCode = "01"; query.Longitude = 179;
            Check(Math.Abs((await repo.DiscoverAsync(query)).Items.Single().DistanceKm!.Value - 222.38985) < 0.001, "Dateline distance incorrect.");
            query.Keyword = "Antipode"; query.Longitude = 0;
            Check(double.IsFinite((await repo.DiscoverAsync(query)).Items.Single().DistanceKm!.Value), "Antipodal distance non-finite.");
            query.Latitude = null; query.Longitude = null; query.SortBy = null;
            Check((await repo.DiscoverAsync(query)).Items.Single().DistanceKm is null, "No origin must mean no distance.");
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            try { await repo.DiscoverAsync(query, canceled.Token); throw new Exception("DB cancellation swallowed."); }
            catch (OperationCanceledException) { }
            Console.WriteLine("PASS: current baseline/repeat migration, FK/catalog, Haversine translation, pagination, ties, dateline and cancellation. Historical upgrade not verified.");
        }
        finally { await db.Database.ExecuteSqlRawAsync(dropSchemaSql); }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
