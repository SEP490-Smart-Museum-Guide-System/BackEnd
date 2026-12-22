using SMGS.Application.Interfaces;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SMGS.Application.DTOs.Account;
using SMGS.Application.DTOs.Artifact;
using SMGS.Application.DTOs.Artifact.Request;
using SMGS.Application.DTOs.ArtifactContent.Request;
using SMGS.Application.DTOs.IndoorMap;
using SMGS.Application.DTOs.Topic;
using SMGS.Application.Services;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Identity;
using SMGS.Infrastructure.Repositories;
using SMGS.Infrastructure.Services;

internal static class DatabaseChecks
{
    public static async Task RunAsync()
    {
        var api = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../SMGS.API"));
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(api, "appsettings.json"))
            .AddJsonFile(Path.Combine(api, "appsettings.Development.json"), true)
            .AddUserSecrets("smgs-api-local-development").AddEnvironmentVariables().Build();
        var connection = Environment.GetEnvironmentVariable("SMGS_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Set SMGS_TEST_CONNECTION for database checks.");

        var schema = "smgs_content_test_" + Guid.NewGuid().ToString("N");
        var tempAssetsDir = Path.Combine(Path.GetTempPath(), schema);
        var builder = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false };
        ApplicationDbContext Open() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(builder.ConnectionString).Options);

        await using var setup = Open();
        var createSchemaSql = $"CREATE SCHEMA \"{schema}\"";
        var dropSchemaSql = $"DROP SCHEMA \"{schema}\" CASCADE";
        await setup.Database.ExecuteSqlRawAsync(createSchemaSql);

        try
        {
            await setup.Database.ExecuteSqlRawAsync(setup.Database.GenerateCreateScript());
            var contentMigration = new SMGS.Infrastructure.Migrations.ContentSubmissionId();
            var sqlGenerator = setup.GetService<IMigrationsSqlGenerator>();
            // GenerateCreateScript omits tables managed exclusively by SQL migrations.
            Migration[] maintenanceMigrations =
            [
                new SMGS.Infrastructure.Migrations.AddGalleryMaintenance(),
                new SMGS.Infrastructure.Migrations.AddGalleryExpectedEnd()
            ];
            foreach (var migration in maintenanceMigrations)
                foreach (var command in sqlGenerator.Generate(migration.UpOperations, setup.Model))
                    await setup.Database.ExecuteSqlRawAsync(command.CommandText);

            foreach (var command in sqlGenerator.Generate(contentMigration.DownOperations, setup.Model))
                await setup.Database.ExecuteSqlRawAsync(command.CommandText);
            foreach (var command in sqlGenerator.Generate(contentMigration.UpOperations, setup.Model))
                await setup.Database.ExecuteSqlRawAsync(command.CommandText);
            Check(!await setup.ContentNotificationEvents.AnyAsync(), "Content migration must create an empty outbox.");
            Console.WriteLine("PASS WF-01 migration down/up on isolated schema.");

            // Build DI container for Identity + Services on the isolated schema
            var testConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = builder.ConnectionString,
                ["JwtSettings:Key"] = "P6Et/OViXllf/D6PSob0NZQRTnrQ7mgj17Jg0AkrkcM=",
                ["JwtSettings:Issuer"] = "SmartMuseumGuide",
                ["JwtSettings:Audience"] = "SmartMuseumGuide.Client",
                ["Osrm:BaseUrl"] = "https://router.project-osrm.org/",
            }).Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IHostEnvironment>(new FakeHostEnvironment(tempAssetsDir));
            services.AddSingleton<IConfiguration>(testConfig);
            services.AddInfrastructure(testConfig);
            services.AddScoped<INotificationPublisher>(sp => new NotificationService(sp.GetRequiredService<ApplicationDbContext>()));
            await using var provider = services.BuildServiceProvider();

            await DataSeeder.SeedDevelopmentAccountsAsync(provider);
            await DataSeeder.SeedDevelopmentAccountsAsync(provider);
            await using (var accountsOnly = Open())
            {
                Check(await accountsOnly.Users.CountAsync() == 5, "Startup must preserve the five default accounts without duplicates.");
                Check(!await accountsOnly.Museums.AnyAsync() && !await accountsOnly.Artifacts.AnyAsync(), "Startup must not recreate demo museum data.");
            }
            await DataSeeder.SeedDevelopmentDataAsync(provider);

            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var accountService = new AccountAdminService(
                scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), db);
            var indoorService = new IndoorMapService(db);
            var topicService = new TopicService(db);
            using var storageProvider = new ServiceCollection().AddSingleton<IFileStorageService, TestFileStorage>().BuildServiceProvider();
            var assetStore = new ArtifactAssetStore(testConfig, storageProvider);
            var commerce = scope.ServiceProvider.GetRequiredService<ICommerceService>();
            var assetService = new ArtifactAssetService(db, assetStore, commerce);
            var artifactService = new ArtifactService(
                new ArtifactRepository(db),
                new ArtifactContentRepository(db),
                new QrCodeService(), commerce);

            var adminUser = await db.Users.SingleAsync(u => u.Email == "admin@museum.vn");
            var curatorUser = await db.Users.SingleAsync(u => u.Email == "curator@museum.vn");
            var museum = await db.Museums.FirstAsync();
            var seededArtifact = await db.Artifacts.FirstAsync(a => a.Code == "HV-001");

            var codeMuseum = new Museum { Name = "Artifact code test" };
            var topic = new Topic { Museum = codeMuseum, Name = "Chủ đề kiểm thử", IsActive = true };
            db.Topics.Add(topic);
            await db.SaveChangesAsync();

            var first = await artifactService.CreateAsync(new CreateArtifactRequestDto
            {
                MuseumId = codeMuseum.Id, Name = "First", TopicIds = [topic.Id, topic.Id]
            }, adminUser.Id);
            Check(first.StatusCode == 201 && first.Data?.Code == "HV001" &&
                first.Data.Topics.Select(t => t.Id).SequenceEqual([topic.Id]), "Create must return the generated code and assigned topic.");
            var savedArtifact = await db.Artifacts.AsNoTracking().SingleAsync(a => a.Id == first.Data!.Id);
            Check(savedArtifact.CreatedBy == adminUser.Id && savedArtifact.CreatedAt.Kind == DateTimeKind.Utc,
                "Artifact creation must persist the creator and UTC timestamp.");

            var duplicateName = await artifactService.CreateAsync(new CreateArtifactRequestDto
            {
                MuseumId = codeMuseum.Id, Name = "  first  "
            }, adminUser.Id);
            Check(duplicateName.StatusCode == 400, "Duplicate artifact name in the same museum must be rejected.");

            var sameNameOtherMuseum = await artifactService.CreateAsync(new CreateArtifactRequestDto
            {
                MuseumId = museum.Id, Name = "First"
            }, adminUser.Id);
            Check(sameNameOtherMuseum.StatusCode == 201, "Same artifact name in a different museum should be allowed.");

            var invalidTopic = await artifactService.CreateAsync(new CreateArtifactRequestDto
            {
                MuseumId = museum.Id, Name = "Invalid topic", TopicIds = [topic.Id]
            });
            Check(invalidTopic.StatusCode == 400 && !await db.Artifacts.AnyAsync(a => a.Name == "Invalid topic"),
                "A topic from another museum must prevent creation.");

            var deleteId = first.Data!.Id;
            Check((await artifactService.DeleteAsync(deleteId)).StatusCode == 409, "Visible artifact must survive deletion.");
            await artifactService.SetActiveAsync(deleteId, false);
            await artifactService.SetActiveAsync(deleteId, true);
            Check((await artifactService.DeleteAsync(deleteId)).StatusCode == 409, "Restored artifact must survive deletion.");
            await artifactService.SetActiveAsync(deleteId, false);
            async Task<string?> CreateConcurrentArtifact(string name)
            {
                await using var concurrentDb = Open();
                var service = new ArtifactService(new ArtifactRepository(concurrentDb),
                    new ArtifactContentRepository(concurrentDb), new QrCodeService());
                return (await service.CreateAsync(new CreateArtifactRequestDto
                {
                    MuseumId = codeMuseum.Id, Name = name
                })).Data?.Code;
            }
            var codes = await Task.WhenAll(CreateConcurrentArtifact("Concurrent A"), CreateConcurrentArtifact("Concurrent B"));
            Check(codes.Order().SequenceEqual(["HV002", "HV003"]),
                "Concurrent creates must get distinct codes and count inactive artifacts.");
            Check((await artifactService.DeleteAsync(deleteId)).StatusCode == 200 && !await db.Artifacts.AnyAsync(a => a.Id == deleteId),
                "Hidden artifact must be permanently deleted.");
            Check((await artifactService.DeleteAsync(deleteId)).StatusCode == 404, "Deleted artifact must no longer exist.");

            // =========================================================================
            // 1. TEST CD-01: Quản trị tài khoản và phân quyền
            // =========================================================================
            var staffCreate = await accountService.CreateStaffAsync(new CreateStaffAccountRequestDto
            {
                Email = "newstaff@museum.vn",
                FullName = "Nhân viên Test CD01",
                Password = "Password123",
                PhoneNumber = "0912345678",
                Roles = [RoleNames.MuseumStaff]
            });
            Check(staffCreate.StatusCode == 201 && staffCreate.Data is not null, "CD-01: Create staff failed.");
            var staffId = staffCreate.Data!.Id;

            var accountsList = await accountService.GetAccountsAsync("newstaff", RoleNames.MuseumStaff, true, null, 1, 10);
            Check(accountsList.StatusCode == 200 && accountsList.Data?.TotalCount == 1, "CD-01: Filter accounts failed.");

            var updatedAcc = await accountService.UpdateAccountAsync(staffId, new UpdateAccountRequestDto
            {
                FullName = "Nhân viên CD01 Updated",
                Email = "newstaff@museum.vn",
                PhoneNumber = "0999999999"
            });
            Check(updatedAcc.StatusCode == 200 && updatedAcc.Data?.FullName == "Nhân viên CD01 Updated", "CD-01: Update account failed.");

            var disabledAcc = await accountService.SetAccountStatusAsync(staffId, false, adminUser.Id);
            Check(disabledAcc.StatusCode == 200 && disabledAcc.Data is { IsActive: false, IsLockedOut: true }, "CD-01: Disable account failed.");

            var selfDisable = await accountService.SetAccountStatusAsync(adminUser.Id, false, adminUser.Id);
            Check(selfDisable.StatusCode == 400, "CD-01: Self-disable must be blocked.");

            var enabledAcc = await accountService.SetAccountStatusAsync(staffId, true, adminUser.Id);
            Check(enabledAcc.StatusCode == 200 && enabledAcc.Data is { IsActive: true, IsLockedOut: false }, "CD-01: Enable account failed.");

            var roleChanged = await accountService.AssignRolesAsync(staffId, new AssignRolesRequestDto
            {
                Roles = [RoleNames.MuseumStaff, RoleNames.Curator]
            }, adminUser.Id);
            Check(roleChanged.StatusCode == 200 && roleChanged.Data!.Roles.Contains(RoleNames.Curator), "CD-01: Assign roles failed.");

            // Phân công phạm vi: Bảo tàng, Gallery, Hiện vật
            var assignMuseum = await accountService.AssignScopeAsync(staffId, new ScopeAssignmentRequestDto
            {
                MuseumId = museum.Id
            });
            Check(assignMuseum.StatusCode == 201 && assignMuseum.Data?.ScopeLevel == "museum", "CD-01: Assign museum scope failed.");
            Check(await accountService.CanManageMuseumAsync(staffId, false, museum.Id), "CD-01: Museum scope check failed.");

            var revokeRes = await accountService.RevokeScopeAsync(assignMuseum.Data!.Id, staffId);
            Check(revokeRes.StatusCode == 200 && !await accountService.CanManageMuseumAsync(staffId, false, museum.Id), "CD-01: Revoke scope failed.");

            var assignArtifact = await accountService.AssignScopeAsync(staffId, new ScopeAssignmentRequestDto
            {
                MuseumId = museum.Id,
                ArtifactId = seededArtifact.Id
            });
            Check(assignArtifact.StatusCode == 201 && assignArtifact.Data?.ScopeLevel == "artifact", "CD-01: Assign artifact scope failed.");
            Check(await accountService.CanManageArtifactAsync(staffId, false, seededArtifact.Id), "CD-01: Artifact scope check failed.");
            Console.WriteLine("PASS [CD-01]: Danh sách tài khoản, tạo nhân viên, cập nhật, bật/tắt, gán role, phân công & thu hồi phạm vi.");

            // =========================================================================
            // 2. TEST CD-02: Cấu trúc bảo tàng (Building, Floor, Gallery + Ràng buộc xóa)
            // =========================================================================
            var buildingId = await indoorService.AddBuilding(museum.Id, new BuildingRequest("Tòa nhà Phụ B"), adminUser.Id, true);
            var updatedBuilding = await indoorService.UpdateBuilding(museum.Id, buildingId, new BuildingRequest("Tòa nhà Phụ B2"), adminUser.Id, true);
            Check(updatedBuilding.Name == "Tòa nhà Phụ B2", "CD-02: Update building failed.");

            var floorId = await indoorService.AddFloor(museum.Id, new FloorRequest(buildingId, 1, "Tầng 1 B2"), adminUser.Id, true);
            var updatedFloor = await indoorService.UpdateFloor(museum.Id, floorId, new FloorRequest(buildingId, 2, "Tầng 2 B2"), adminUser.Id, true);
            Check(updatedFloor.LevelNo == 2 && updatedFloor.Name == "Tầng 2 B2", "CD-02: Update floor failed.");

            // Chặn xóa Building khi còn Floor
            try
            {
                await indoorService.DeleteBuilding(museum.Id, buildingId, adminUser.Id, true);
                throw new Exception("CD-02: Deleting building with floors must fail.");
            }
            catch (IndoorMapException ex) when (ex.StatusCode == 409) { }

            var galleryId = await indoorService.AddGallery(museum.Id, new GalleryRequest(floorId, "Phòng Chuyên đề 1", "Mô tả 1"), adminUser.Id, true);
            var updatedGallery = await indoorService.UpdateGallery(museum.Id, galleryId, new GalleryRequest(floorId, "Phòng Chuyên đề 1B", "Mô tả mới"), adminUser.Id, true);
            Check(updatedGallery.Name == "Phòng Chuyên đề 1B", "CD-02: Update gallery failed.");

            // Chặn xóa Floor khi còn Gallery
            try
            {
                await indoorService.DeleteFloor(museum.Id, floorId, adminUser.Id, true);
                throw new Exception("CD-02: Deleting floor with galleries must fail.");
            }
            catch (IndoorMapException ex) when (ex.StatusCode == 409) { }

            var structure = await indoorService.Structure(museum.Id, adminUser.Id, true);
            Check(structure.Galleries.Any(g => g.Id == galleryId), "CD-02: Structure must include galleries.");

            // Xóa theo thứ tự Gallery -> Floor -> Building
            await indoorService.DeleteGallery(museum.Id, galleryId, adminUser.Id, true);
            await indoorService.DeleteFloor(museum.Id, floorId, adminUser.Id, true);
            await indoorService.DeleteBuilding(museum.Id, buildingId, adminUser.Id, true);
            Console.WriteLine("PASS [CD-02]: Tạo/sửa/xóa Building, Floor, Gallery & kiểm tra quyền, ràng buộc dữ liệu khi xóa.");

            // =========================================================================
            // 3. TEST CD-03: Chủ đề hiện vật (Quản lý chủ đề, gán/gỡ chủ đề)
            // =========================================================================
            var topicCreated = await topicService.CreateAsync(new CreateTopicRequestDto
            {
                MuseumId = museum.Id,
                Name = "Chủ đề Điêu khắc Cổ",
                Description = "Các tác phẩm điêu khắc cổ đại"
            }, adminUser.Id, true);
            Check(topicCreated.StatusCode == 201 && topicCreated.Data is not null, "CD-03: Create topic failed.");
            var topicId = topicCreated.Data!.Id;

            var topicUpdated = await topicService.UpdateAsync(topicId, new UpdateTopicRequestDto
            {
                Name = "Nghệ thuật Điêu khắc Cổ",
                Description = "Đã cập nhật mô tả",
                IsActive = true
            }, adminUser.Id, true);
            Check(topicUpdated.StatusCode == 200 && topicUpdated.Data?.Name == "Nghệ thuật Điêu khắc Cổ", "CD-03: Update topic failed.");

            var assignedTopics = await topicService.AssignTopicsAsync(seededArtifact.Id, [topicId], staffId, false);
            Check(assignedTopics.StatusCode == 200 && assignedTopics.Data!.Any(t => t.Id == topicId), "CD-03: Assign topic to artifact failed.");

            var filteredByTopic = await artifactService.GetAllAsync(museum.Id, null, null, true, 1, 10, topicId);
            Check(filteredByTopic.Data?.TotalCount == 1 && filteredByTopic.Data.Items[0].Id == seededArtifact.Id, "CD-03: Filter artifacts by topic failed.");

            // Chặn xóa chủ đề khi đang gắn với hiện vật
            var deleteInUse = await topicService.DeleteAsync(topicId, adminUser.Id, true);
            Check(deleteInUse.StatusCode == 409, "CD-03: Deleting topic assigned to artifact must return 409.");

            var removedTopic = await topicService.RemoveTopicFromArtifactAsync(seededArtifact.Id, topicId, staffId, false);
            Check(removedTopic.StatusCode == 200, "CD-03: Remove topic from artifact failed.");

            var deletedTopic = await topicService.DeleteAsync(topicId, adminUser.Id, true);
            Check(deletedTopic.StatusCode == 200, "CD-03: Delete unused topic failed.");
            Console.WriteLine("PASS [CD-03]: Quản lý chủ đề (CRUD), gán/gỡ chủ đề cho hiện vật & lọc hiện vật theo chủ đề.");

            // =========================================================================
            // 4. TEST CD-06A/B & CD-07: Narration, Media, Mô hình 3D & Kết nối Viewer
            // =========================================================================
            // 4a. Upload Media (Audio + Image)
            var mp3Bytes = new byte[417];
            mp3Bytes[0] = 0xff; mp3Bytes[1] = 0xfb; mp3Bytes[2] = 0x90;
            var mediaUpload = await assetService.UploadMediaAsync(
                seededArtifact.Id, mp3Bytes, "thuyet-minh-fr.mp3", "Audio tiếng Pháp", "audio", "fr", 1, staffId, false);
            Check(mediaUpload.StatusCode == 201 && mediaUpload.Data is not null, "CD-06B: Upload media failed.");
            var mediaId = mediaUpload.Data!.Id;

            var mediaList = await assetService.GetMediaListAsync(seededArtifact.Id, userId: staffId);
            Check(mediaList.StatusCode == 200 && mediaList.Data!.Any(m => m.Id == mediaId), "CD-06B: List media failed.");

            Check((await assetService.GetMediaListAsync(seededArtifact.Id)).Data!.All(m => m.Id != mediaId), "Unattached audio must not be public.");
            Check((await assetService.GetMediaFileAsync(seededArtifact.Id, mediaId)).StatusCode == 403, "Unattached audio must not be downloadable.");
            Check((await assetService.GetMediaPlaybackUrlAsync(seededArtifact.Id, mediaId)).StatusCode == 403, "Unattached audio must not receive a playback URL.");
            var mediaFile = await assetService.GetMediaFileAsync(seededArtifact.Id, mediaId, staffId);
            Check(mediaFile.StatusCode == 200 && mediaFile.Data.Content.CanRead, "CD-06B: Read physical media file failed.");

            await mediaFile.Data.Content.DisposeAsync();
            // 4b. Nhập thủ công Narration đa ngôn ngữ + Duyệt phiên bản
            var contentService = new ArtifactContentService(new ArtifactContentRepository(db), new ArtifactRepository(db));
            var manualFr = await contentService.SubmitAsync(seededArtifact.Id, new SubmitArtifactContentRequestDto
            {
                LanguageCode = "fr",
                Title = "Tambour de bronze de Ngoc Lu",
                Description = "Chef-d'œuvre de la culture de Dong Son.",
                NarrationText = "Bienvenue devant le tambour de bronze de Ngoc Lu.",
                AudioUrl = mediaUpload.Data.FileUrl,
                IsAiGenerated = false
            }, staffId);
            Check(manualFr.StatusCode == 201 && manualFr.Data is { IsAiGenerated: false, Status: ContentStatuses.PendingReview }, "CD-06A: Submit manual narration failed.");
            Check((await assetService.GetMediaFileAsync(seededArtifact.Id, mediaId)).StatusCode == 403, "Pending narration must not be downloadable.");
            Check((await assetService.GetViewerDataAsync(seededArtifact.Id)).Data!.Media.All(m => m.Id != mediaId), "Viewer must hide pending audio.");
            Check((await assetService.DeleteMediaAsync(seededArtifact.Id, mediaId, staffId, false)).StatusCode == 409, "Pending content protects its audio reference.");

            var approveFr = await contentService.ReviewAsync(manualFr.Data!.Id, new ReviewArtifactContentRequestDto
            {
                Note = "Approved French narration"
            }, curatorUser.Id, true);
            Check(approveFr.StatusCode == 200 && approveFr.Data is { Status: ContentStatuses.Published, IsCurrent: true }, "CD-06A: Approve narration failed.");
            var publicAudio = await assetService.GetMediaFileAsync(seededArtifact.Id, mediaId);
            Check(publicAudio.StatusCode == 200, "Published audio must be public.");
            await publicAudio.Data.Content.DisposeAsync();
            // Regression: assignments must constrain both page rows and total count in SQL.
            var contentRepository = new ArtifactContentRepository(db);
            var scoped = await contentRepository.GetPagedAsync(null, null, null, 1, 1, staffId);
            var expectedScoped = await db.ArtifactContentVersions.CountAsync(v => v.Content.ArtifactId == seededArtifact.Id);
            Check(expectedScoped > 1 && scoped.TotalCount == expectedScoped && scoped.Items.Count == 1
                && scoped.Items.All(v => v.Content.ArtifactId == seededArtifact.Id), "Scoped content paging/count leaked other artifact assignments.");
            var stranger = await contentRepository.GetPagedAsync(null, null, null, 1, 10, Guid.NewGuid());
            Check(stranger.TotalCount == 0 && stranger.Items.Count == 0, "Unassigned user received review records.");
            var wrongMuseum = await contentRepository.GetPagedAsync(int.MaxValue, null, null, 1, 10, staffId);
            Check(wrongMuseum.TotalCount == 0 && wrongMuseum.Items.Count == 0, "Museum filter bypassed assignment scope.");
            await accountService.RevokeScopeAsync(assignArtifact.Data!.Id, staffId);
            var revoked = await contentRepository.GetPagedAsync(null, null, null, 1, 10, staffId);
            Check(revoked.TotalCount == 0, "Revoked content assignment remained usable.");
            await accountService.AssignScopeAsync(staffId, new ScopeAssignmentRequestDto { MuseumId = museum.Id, ArtifactId = seededArtifact.Id });
            Console.WriteLine("PASS database content scope: assignment filtering before count/pagination, no assignment, foreign filter, revocation.");

            // 4c. Upload & Thay thế Mô hình 3D + Cấu hình Viewer
            var glbBytes = Convert.FromBase64String("Z2xURgIAAAAwAAAAHAAAAEpTT057ImFzc2V0Ijp7InZlcnNpb24iOiIyLjAifX0g");
            var modelUpload = await assetService.UploadOrReplace3DModelAsync(
                seededArtifact.Id, new MemoryStream(glbBytes), glbBytes.Length, "model/gltf-binary", "ngoc-lu-v1.glb", new Update3DModelSettingsRequestDto
                {
                    Name = "Mô hình Trống đồng v1",
                    AutoRotate = true,
                    CameraOrbit = "0deg 75deg 105%",
                    Scale = 1.0m
                }, staffId, false);
            Check(modelUpload.StatusCode == 201 && modelUpload.Data?.FileFormat == "glb", "CD-07: Upload 3D model failed.");

            var gltfBytes = Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"2.0\"}}");
            var modelReplace = await assetService.UploadOrReplace3DModelAsync(
                seededArtifact.Id, new MemoryStream(glbBytes), glbBytes.Length, "model/gltf-binary", "ngoc-lu-v2.glb", new Update3DModelSettingsRequestDto
                {
                    Name = "Mô hình Trống đồng v2",
                    AutoRotate = false,
                    CameraOrbit = "45deg 60deg 100%",
                    Scale = 1.5m
                }, staffId, false);
            Check(modelReplace.StatusCode == 200 && modelReplace.Data is { FileFormat: "glb", Name: "Mô hình Trống đồng v2", Scale: 1.5m }, "CD-07: Replace 3D model failed.");

            // 4d. Kết nối Viewer với dữ liệu thật & Quét QR
            var viewerData = await assetService.GetViewerDataAsync(seededArtifact.Id);
            Check(viewerData.StatusCode == 200
                && viewerData.Data!.Topics.Count >= 2
                && viewerData.Data.Model3D?.FileFormat == "glb"
                && viewerData.Data.Media.Count == 1
                && viewerData.Data.Contents.Count == 3
                && viewerData.Data.Contents.Any(c => c.LanguageCode == "fr" && c.NarrationText == "Bienvenue devant le tambour de bronze de Ngoc Lu."),
                "CD-07: Viewer data aggregation failed.");

            var scanData = await artifactService.ScanAsync("SMGS-NGOCLU001");
            Check(scanData.StatusCode == 200
                && scanData.Data!.Model3D is not null
                && scanData.Data.Media.Count == 1
                && scanData.Data.Contents.Count == 3,
                "CD-07: QR scan real viewer data failed.");

            // 4e. Xóa Media & Xóa 3D Model
            Check((await assetService.DeleteMediaAsync(seededArtifact.Id, mediaId, staffId, false)).StatusCode == 409, "Published narration must protect audio deletion.");
            var unusedAudio = await assetService.UploadMediaAsync(seededArtifact.Id, mp3Bytes, "unused.mp3", "Unused", "audio", "vi", 0, staffId, false);
            Check((await assetService.DeleteMediaAsync(seededArtifact.Id, unusedAudio.Data!.Id, staffId, false)).StatusCode == 200, "Unreferenced audio remains deletable.");
            Check((await assetService.Delete3DModelAsync(seededArtifact.Id, staffId, false)).StatusCode == 200, "CD-07: Delete 3D model failed.");

            // Retry races must converge on a single persisted version and outbox event.
            var submissionId = Guid.NewGuid();
            async Task<int?> RetrySubmission()
            {
                await using var retryDb = Open();
                var retryService = new ArtifactContentService(new ArtifactContentRepository(retryDb), new ArtifactRepository(retryDb));
                var response = await retryService.SubmitAsync(seededArtifact.Id, new()
                {
                    LanguageCode = "de", Title = "Retry", Description = "Same submitted payload", EvidenceLocation = "Hồ sơ kiểm thử retry", SubmissionId = submissionId
                }, staffId);
                Check(response.StatusCode is 200 or 201, "A concurrent retry must replay or create successfully.");
                return response.Data?.Id;
            }
            var retryIds = await Task.WhenAll(RetrySubmission(), RetrySubmission());
            Check(retryIds[0] == retryIds[1] && await db.ArtifactContentVersions.CountAsync(v => v.SubmissionId == submissionId) == 1,
                "Concurrent retries created duplicate versions.");

            // Language filtering must precede any limit, including when its version is old.
            var frContent = await db.ArtifactContents.SingleAsync(c => c.ArtifactId == seededArtifact.Id && c.LanguageCode == "fr");
            db.ArtifactContentVersions.AddRange(Enumerable.Range(2, 105).Select(n => new ArtifactContentVersion
            {
                ArtifactContentId = frContent.Id, VersionNo = n, Title = "History", Description = "History entry", CreatedBy = staffId
            }));
            await db.SaveChangesAsync();
            Check((await contentService.GetVersionHistoryAsync(seededArtifact.Id, "fr")).Data!.Count == 106,
                "History must retain more than 100 versions.");
            Check((await contentService.GetVersionHistoryAsync(seededArtifact.Id, "de")).Data!.Count == 1,
                "A language outside the newest 100 must still be returned.");

            // Both reviewers load the same revision before either writes.
            await using (var leftDb = Open())
            await using (var rightDb = Open())
            {
                var leftRepo = new ArtifactContentRepository(leftDb);
                var rightRepo = new ArtifactContentRepository(rightDb);
                var pendingIds = await db.ArtifactContentVersions.Where(v => v.ArtifactContentId == frContent.Id && v.Status == ContentStatuses.PendingReview)
                    .OrderBy(v => v.Id).Select(v => v.Id).Take(2).ToListAsync();
                var left = (await leftRepo.GetByIdAsync(pendingIds[0]))!;
                var right = (await rightRepo.GetByIdAsync(pendingIds[1]))!;
                var reviews = await Task.WhenAll(leftRepo.ReviewAsync(left, curatorUser.Id, true, null), rightRepo.ReviewAsync(right, curatorUser.Id, true, null));
                Check(reviews.Count(result => result) == 1, "Concurrent reviews must detect the stale parent revision.");
                Check(await db.ArtifactContentVersions.CountAsync(v => v.ArtifactContentId == frContent.Id && v.IsCurrent) == 1,
                    "Concurrent review must leave exactly one current version.");
            }
            Check((await assetService.DeleteMediaAsync(seededArtifact.Id, mediaId, staffId, false)).StatusCode == 409,
                "Archived versions must continue to protect their audio reference.");

            var currentBeforeFailure = await db.ArtifactContentVersions.AsNoTracking().SingleAsync(v => v.ArtifactContentId == frContent.Id && v.IsCurrent);
            var pendingForFailure = await db.ArtifactContentVersions.Where(v => v.ArtifactContentId == frContent.Id && v.Status == ContentStatuses.PendingReview).Select(v => v.Id).FirstAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION wf01_fail_publication() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN IF NEW."Status" = 'published' THEN RAISE EXCEPTION 'wf01 injected publish failure'; END IF; RETURN NEW; END $$;
                CREATE TRIGGER wf01_publication_failure BEFORE UPDATE ON artifact_content_versions
                FOR EACH ROW EXECUTE FUNCTION wf01_fail_publication();
                """);
            await using (var failDb = Open())
            {
                var failRepo = new ArtifactContentRepository(failDb);
                try { await failRepo.ReviewAsync((await failRepo.GetByIdAsync(pendingForFailure))!, curatorUser.Id, true, null); throw new Exception("Expected publication failure"); }
                catch (DbUpdateException) { }
            }
            Check(await db.ArtifactContentVersions.AnyAsync(v => v.Id == currentBeforeFailure.Id && v.IsCurrent && v.Status == ContentStatuses.Published),
                "Failed publication must roll back archiving the prior current version.");
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER wf01_publication_failure ON artifact_content_versions; DROP FUNCTION wf01_fail_publication();");

            var beforeScopeNotice = await db.Notifications.CountAsync();
            var outsideArtifact = await db.Artifacts.FirstAsync(a => a.MuseumId == codeMuseum.Id && a.IsActive);
            await new NotificationService(db).NotifyArtifactCuratorsAsync(outsideArtifact.Id, staffId, NotificationTypes.ContentSubmitted,
                "Private artifact", "Private draft details");
            Check(await db.Notifications.CountAsync() == beforeScopeNotice, "An artifact without assigned curators must not notify all curators.");

            // A failed insert must keep the event; successful retry commits notification and
            // event acknowledgement in the same transaction.
            var worker = new ContentNotificationWorker(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ContentNotificationWorker>.Instance);
            while (await worker.DispatchOneAsync(default)) { }
            db.ContentNotificationEvents.Add(new() { VersionId = manualFr.Data!.Id, Kind = NotificationTypes.ContentApproved, ActorId = curatorUser.Id });
            await db.SaveChangesAsync();
            var notificationCount = await db.Notifications.CountAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION wf01_fail_notification() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'wf01 injected notification failure'; END $$;
                CREATE TRIGGER wf01_notification_failure BEFORE INSERT ON notifications
                FOR EACH ROW EXECUTE FUNCTION wf01_fail_notification();
                """);
            try { await worker.DispatchOneAsync(default); throw new Exception("Expected injected failure"); }
            catch (DbUpdateException) { }
            Check(await db.ContentNotificationEvents.CountAsync() == 1 && await db.Notifications.CountAsync() == notificationCount,
                "Failed delivery must roll back notification writes and retain its event.");
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER wf01_notification_failure ON notifications; DROP FUNCTION wf01_fail_notification();");
            Check(await worker.DispatchOneAsync(default), "Retained notification event must be retried.");
            Check(await db.ContentNotificationEvents.CountAsync() == 0 && await db.Notifications.CountAsync() == notificationCount + 1,
                "Retry must atomically save one notification and acknowledge its event.");
            Check(!await worker.DispatchOneAsync(default), "Acknowledged notification must not be delivered twice.");
            await using var retentionDb = Open();
            var retentionService = new ArtifactContentService(
                new ArtifactContentRepository(retentionDb), new ArtifactRepository(retentionDb));
            for (var i = 0; i < 3; i++)
            {
                var replacement = await retentionService.SubmitAsync(seededArtifact.Id, new SubmitArtifactContentRequestDto
                {
                    LanguageCode = "fr", Title = $"French version {i}", Description = "French narration", EvidenceLocation = "Hồ sơ hiện vật tiếng Pháp"
                }, staffId);
                Check(replacement.StatusCode == 201, $"French replacement must submit: {replacement.Message}");
                var approval = await retentionService.ReviewAsync(replacement.Data!.Id, new(), curatorUser.Id, true);
                Check(approval.StatusCode == 200, "French replacement must publish.");
            }

            var history = (await retentionService.GetVersionHistoryAsync(seededArtifact.Id, "fr")).Data!;
            var archived = history.Where(v => v.Status == ContentStatuses.Archived).ToList();
            Check(archived.Count == 1 && archived[0].Title == "French version 1" &&
                history.Single(v => v.IsCurrent).Title == "French version 2",
                "Publishing must retain the current French version and only the immediately previous published version.");
            var rescan = await artifactService.ScanAsync("SMGS-NGOCLU001");
            Check(rescan.Data!.Contents.Single(v => v.LanguageCode == "fr").Title == "French version 2",
                "A new QR scan must return the current published French version.");

            Check(await retentionDb.ArtifactContentVersions.AnyAsync(v => v.ArtifactContentId == frContent.Id &&
                v.Title == "French version 0" && retentionDb.ContentNotificationEvents.Any(e => e.VersionId == v.Id)),
                "An expired version must remain while it has a pending notification.");
            while (await worker.DispatchOneAsync(default)) { }
            Check(await db.ArtifactContentVersions.CountAsync(v => v.ArtifactContentId == frContent.Id && v.Status == ContentStatuses.Archived) == 1,
                "Archived versions must be pruned after their notifications are delivered.");
            Console.WriteLine("PASS WF-01 database regressions: audio publication/deletion, concurrent retry/review, history >100, transactional notification retry.");
            Console.WriteLine("PASS [CD-06A/B & CD-07]: Narration thủ công đa ngôn ngữ, phiên bản & duyệt, upload/list/delete Media, upload/replace/delete 3D & kết nối Viewer dữ liệu thật.");
        }
        finally
        {
            await setup.Database.ExecuteSqlRawAsync(dropSchemaSql);
            if (Directory.Exists(tempAssetsDir)) Directory.Delete(tempAssetsDir, true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class FakeHostEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "SMGS.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
