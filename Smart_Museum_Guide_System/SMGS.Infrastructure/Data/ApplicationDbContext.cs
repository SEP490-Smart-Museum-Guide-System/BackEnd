using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Identity;
using SMGS.Domain.Constants;

namespace SMGS.Infrastructure.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<Museum> Museums => Set<Museum>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<MuseumTranslation> MuseumTranslations => Set<MuseumTranslation>();
    public DbSet<ArtifactTranslation> ArtifactTranslations => Set<ArtifactTranslation>();
    public DbSet<City> Cities => Set<City>();
    public DbSet<CommerceResource> CommerceResources => Set<CommerceResource>();
    public DbSet<CommerceProduct> CommerceProducts => Set<CommerceProduct>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<PaymentAttempt> PaymentAttempts => Set<PaymentAttempt>();
    public DbSet<MuseumPass> MuseumPasses => Set<MuseumPass>();
    public DbSet<PurchaseInvoice> PurchaseInvoices => Set<PurchaseInvoice>();
    public DbSet<WalletTransaction> WalletTransactions => Set<WalletTransaction>();
    public DbSet<ArtifactContent> ArtifactContents => Set<ArtifactContent>();
    public DbSet<ArtifactContentVersion> ArtifactContentVersions => Set<ArtifactContentVersion>();
    public DbSet<ContentNotificationEvent> ContentNotificationEvents => Set<ContentNotificationEvent>();

    public Task<int> PruneArtifactHistoryAsync(int contentId, CancellationToken token = default)
    {
        var expired = ArtifactContentVersions.Where(v => v.ArtifactContentId == contentId && v.Status == ContentStatuses.Archived)
            .OrderByDescending(v => v.VersionNo).Select(v => v.Id).Skip(1);
        return ArtifactContentVersions.Where(v => expired.Contains(v.Id) &&
            !ContentNotificationEvents.Any(e => e.VersionId == v.Id)).ExecuteDeleteAsync(token);
    }
    public DbSet<Artifact> Artifacts => Set<Artifact>();
    public DbSet<Topic> Topics => Set<Topic>();
    public DbSet<ArtifactTopic> ArtifactTopics => Set<ArtifactTopic>();
    public DbSet<ArtifactMedia> ArtifactMedias => Set<ArtifactMedia>();
    public DbSet<Artifact3DModel> Artifact3DModels => Set<Artifact3DModel>();
    public DbSet<Gallery> Galleries => Set<Gallery>();
    public DbSet<Floor> Floors => Set<Floor>();
    public DbSet<Tour> Tours => Set<Tour>();
    public DbSet<TourVersion> TourVersions => Set<TourVersion>();
    public DbSet<TourVersionItem> TourVersionItems => Set<TourVersionItem>();
    public DbSet<SavedRoute> SavedRoutes => Set<SavedRoute>();
    public DbSet<Visit> Visits => Set<Visit>();
    public DbSet<VisitFeedback> VisitFeedbacks => Set<VisitFeedback>();
    public DbSet<StaffResponse> StaffResponses => Set<StaffResponse>();
    public DbSet<Complaint> Complaints => Set<Complaint>();
    public DbSet<ComplaintStatusHistory> ComplaintStatusHistories => Set<ComplaintStatusHistory>();
    public DbSet<Building> Buildings => Set<Building>();
    public DbSet<StaffAssignment> StaffAssignments => Set<StaffAssignment>();
    public DbSet<PersonalizedTour> PersonalizedTours => Set<PersonalizedTour>();
    public DbSet<IndoorMap> IndoorMaps => Set<IndoorMap>();
    public DbSet<MapNode> MapNodes => Set<MapNode>();
    public DbSet<MapMarker> MapMarkers => Set<MapMarker>();
    public DbSet<MapEdge> MapEdges => Set<MapEdge>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<GuideChatMessage> GuideChatMessages => Set<GuideChatMessage>();
    public DbSet<AiExecutionEvent> AiExecutionEvents => Set<AiExecutionEvent>();
    public DbSet<OperationalIncident> OperationalIncidents => Set<OperationalIncident>();
    public DbSet<IncidentStatusHistory> IncidentStatusHistories => Set<IncidentStatusHistory>();
    public DbSet<ReportRequest> ReportRequests => Set<ReportRequest>();

    public async Task<T> WriteMuseumCategoriesAsync<T>(Func<Task<T>> write, CancellationToken token = default)
    {
        if (!Database.IsNpgsql()) return await write();

        await using var transaction = Database.CurrentTransaction is null
            ? await Database.BeginTransactionAsync(token)
            : null;
        // Serialize assignment validation with changes to category availability.
        await Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(713650284);", token);
        var result = await write();
        if (transaction is not null) await transaction.CommitAsync(token);
        return result;
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<MuseumCategory>(entity =>
        {
            entity.ToTable("museum_categories");
            entity.Property(x => x.Code).HasMaxLength(80);
            entity.Property(x => x.Name).HasMaxLength(120);
            entity.Property(x => x.Description).HasMaxLength(1000);
            entity.HasIndex(x => x.Code).IsUnique();
        });
        builder.Entity<MuseumCategoryAssignment>(entity =>
        {
            entity.ToTable("museum_category_assignments");
            entity.HasKey(x => new { x.MuseumId, x.CategoryId });
            entity.HasOne(x => x.Museum).WithMany(x => x.Categories).HasForeignKey(x => x.MuseumId);
            entity.HasOne(x => x.Category).WithMany(x => x.Assignments).HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RewardSettings>().ToTable("RewardSettings").Property(x => x.Id).ValueGeneratedNever();
        builder.Entity<VisitorHome>(entity =>
        {
            entity.ToTable("visitor_home");
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Revision).IsConcurrencyToken();
        });
        builder.Entity<AuditEvent>(entity =>
        {
            entity.ToTable("audit_events");
            entity.HasIndex(x => x.OccurredAt);
            entity.HasIndex(x => new { x.Category, x.OccurredAt });
        });
        IndoorMapConfiguration.Configure(builder);
        CommerceConfiguration.Configure(builder);
        VisitorExperienceConfiguration.Configure(builder);
        VoucherConfiguration.Configure(builder);
        builder.Entity<MuseumPresence>(e =>
        {
            e.ToTable("museum_presence");
            e.HasIndex(x => new { x.UserId, x.RequestId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.MuseumId, x.ObservedAt });
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Museum>().WithMany().HasForeignKey(x => x.MuseumId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Visit>().WithMany().HasForeignKey(x => x.VisitId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<IndoorMap>().WithMany().HasForeignKey(x => x.MapId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ApplicationUser>().ToTable("Users");
        builder.Entity<IdentityRole<Guid>>().ToTable("Roles");
        builder.Entity<IdentityRole<Guid>>().HasData(DataSeeder.CreateRoleSeeds());
        builder.Entity<IdentityUserRole<Guid>>().ToTable("UserRoles");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("UserClaims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("UserLogins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("UserTokens");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("RoleClaims");
        builder.Entity<ApplicationUser>().Property(user => user.FullName).HasMaxLength(200);
        builder.Entity<ApplicationUser>().Property(user => user.IsActive).HasDefaultValue(true);
        builder.Entity<ApplicationUser>().Property(user => user.PreferredLanguage).IsRequired().HasMaxLength(2).HasDefaultValue("vi");
        builder.Entity<ApplicationUser>().HasIndex(user => user.NormalizedEmail).IsUnique();

        // Museum
        builder.Entity<City>(entity =>
        {
            entity.ToTable("cities");
            entity.HasKey(e => e.Code);
            entity.Property(e => e.Code).HasMaxLength(2);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.HasData(CityCatalog.Items);
        });
        builder.Entity<Museum>(entity =>
        {
            entity.ToTable("museums");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Description).HasColumnType("text");
            entity.Property(e => e.Address).HasMaxLength(500);
            entity.Property(e => e.CityCode).HasMaxLength(2);
            entity.HasOne<City>().WithMany().HasForeignKey(e => e.CityCode).OnDelete(DeleteBehavior.Restrict);
            entity.Property(e => e.Latitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.Longitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.OpeningHours).HasMaxLength(500);
            entity.Property(e => e.CoverImageUrl).HasMaxLength(1000);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
        });
        builder.Entity<MuseumTranslation>(entity =>
        {
            entity.ToTable("museum_translations");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.LanguageCode).IsRequired().HasMaxLength(2);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Description).HasColumnType("text");
            entity.Property(e => e.Address).HasMaxLength(500);
            entity.Property(e => e.OpeningHours).HasMaxLength(500);
            entity.HasIndex(e => new { e.MuseumId, e.LanguageCode }).IsUnique();
            entity.HasOne(e => e.Museum).WithMany(m => m.Translations).HasForeignKey(e => e.MuseumId).OnDelete(DeleteBehavior.Cascade);
        });

        // Floor
        builder.Entity<Floor>(entity =>
        {
            entity.ToTable("floors");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.LevelNo).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(200);
            entity.Property(e => e.MapImageUrl).HasMaxLength(1000);
        });

        // Gallery
        builder.Entity<Gallery>(entity =>
        {
            entity.ToTable("galleries");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Name).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Description).HasColumnType("text");
            entity.HasOne(e => e.Floor)
                .WithMany(f => f.Galleries)
                .HasForeignKey(e => e.FloorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ArtifactContent>(entity =>
        {
            entity.ToTable("artifact_contents");
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.LanguageCode).IsRequired().HasMaxLength(35);
            entity.Property(e => e.Revision).IsConcurrencyToken();
            entity.HasIndex(e => new { e.ArtifactId, e.LanguageCode }).IsUnique();
            entity.HasOne(e => e.Artifact).WithMany().HasForeignKey(e => e.ArtifactId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ContentNotificationEvent>(entity =>
        {
            entity.ToTable("content_notification_events");
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Kind).HasMaxLength(50).IsRequired();
            entity.HasOne(e => e.Version).WithMany().HasForeignKey(e => e.VersionId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ArtifactContentVersion>(entity =>
        {
            entity.ToTable("artifact_content_versions");
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Title).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Description).IsRequired().HasColumnType("text");
            entity.Property(e => e.NarrationText).HasColumnType("text");
            entity.Property(e => e.AudioUrl).HasMaxLength(1000);
            entity.Property(e => e.EvidenceFileUrl).HasMaxLength(1000);
            entity.Property(e => e.EvidenceFileName).HasMaxLength(255);
            entity.Property(e => e.EvidenceLocation).HasMaxLength(500);
            entity.Property(e => e.EvidenceExcerpt).HasColumnType("text");
            entity.Property(e => e.Status).IsRequired().HasMaxLength(30).IsConcurrencyToken();
            entity.Property(e => e.ReviewNote).HasMaxLength(2000);
            entity.HasIndex(e => new { e.ArtifactContentId, e.VersionNo }).IsUnique();
            entity.HasIndex(e => new { e.CreatedBy, e.SubmissionId }).IsUnique();
            entity.HasIndex(e => e.ArtifactContentId).IsUnique().HasFilter("\"IsCurrent\" = TRUE");
            entity.HasOne(e => e.Content).WithMany(c => c.Versions).HasForeignKey(e => e.ArtifactContentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.CreatedBy).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.ReviewedBy).OnDelete(DeleteBehavior.Restrict);
        });

        // Artifact
        builder.Entity<Artifact>(entity =>
        {
            entity.ToTable("artifacts");
            entity.HasQueryFilter(a => a.DeletedAt == null);
            entity.Property(a => a.DeletedAt).IsConcurrencyToken();
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Name).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Code).HasMaxLength(100);
            entity.Property(e => e.QrCode).HasMaxLength(200);
            entity.HasIndex(e => e.QrCode).IsUnique().HasFilter("\"QrCode\" IS NOT NULL");
            entity.Property(e => e.MapIcon).HasMaxLength(500);
            entity.Property(e => e.AccessLevel).HasMaxLength(20).HasDefaultValue("free");
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.HasOne(e => e.Museum)
                .WithMany()
                .HasForeignKey(e => e.MuseumId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Gallery)
                .WithMany(g => g.Artifacts)
                .HasForeignKey(e => e.GalleryId)
                .OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<ArtifactTranslation>(entity =>
        {
            entity.ToTable("artifact_translations");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.LanguageCode).IsRequired().HasMaxLength(2);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(300);
            entity.HasIndex(e => new { e.ArtifactId, e.LanguageCode }).IsUnique();
            entity.HasOne(e => e.Artifact).WithMany(a => a.Translations).HasForeignKey(e => e.ArtifactId).OnDelete(DeleteBehavior.Cascade);
        });

        // Topic (CD-03)
        builder.Entity<Topic>(entity =>
        {
            entity.ToTable("topics");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Description).HasMaxLength(2000);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => new { e.MuseumId, e.Name }).IsUnique();
            entity.HasOne(e => e.Museum)
                .WithMany()
                .HasForeignKey(e => e.MuseumId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ArtifactTopic>(entity =>
        {
            entity.ToTable("artifact_topics");
            entity.HasKey(e => new { e.ArtifactId, e.TopicId });
            entity.Property(e => e.AssignedAt).HasColumnType("timestamptz");
            entity.HasOne(e => e.Artifact)
                .WithMany(a => a.ArtifactTopics)
                .HasForeignKey(e => e.ArtifactId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Topic)
                .WithMany(t => t.ArtifactTopics)
                .HasForeignKey(e => e.TopicId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ArtifactMedia (CD-06B)
        builder.Entity<ArtifactMedia>(entity =>
        {
            entity.ToTable("artifact_medias");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.MediaType).IsRequired().HasMaxLength(30);
            entity.Property(e => e.Title).IsRequired().HasMaxLength(300);
            entity.Property(e => e.LanguageCode).HasMaxLength(35);
            entity.Property(e => e.FileName).IsRequired().HasMaxLength(300);
            entity.Property(e => e.StorageKey).IsRequired().HasMaxLength(200);
            entity.Property(e => e.ContentType).IsRequired().HasMaxLength(100);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => e.ArtifactId);
            entity.HasOne(e => e.Artifact)
                .WithMany(a => a.MediaItems)
                .HasForeignKey(e => e.ArtifactId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Artifact3DModel (CD-07)
        builder.Entity<Artifact3DModel>(entity =>
        {
            entity.ToTable("artifact_3d_models");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Name).IsRequired().HasMaxLength(300);
            entity.Property(e => e.FileName).IsRequired().HasMaxLength(300);
            entity.Property(e => e.StorageKey).IsRequired().HasMaxLength(200);
            entity.Property(e => e.FileFormat).IsRequired().HasMaxLength(20);
            entity.Property(e => e.ContentType).IsRequired().HasMaxLength(100);
            entity.Property(e => e.PosterUrl).HasMaxLength(1000);
            entity.Property(e => e.CameraOrbit).HasMaxLength(100);
            entity.Property(e => e.FieldOfView).HasMaxLength(50);
            entity.Property(e => e.Scale).HasColumnType("decimal(10,4)").HasDefaultValue(1.0m);
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => e.ArtifactId).IsUnique();
            entity.HasOne(e => e.Artifact)
                .WithOne(a => a.Model3D)
                .HasForeignKey<Artifact3DModel>(e => e.ArtifactId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Visit
        builder.Entity<Visit>(entity =>
        {
            entity.ToTable("visits");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20);
            entity.Property(e => e.StartedAt).HasColumnType("timestamptz");
            entity.Property(e => e.CompletedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => new { e.VisitorId, e.MuseumId, e.Status });
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.VisitorId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Museum).WithMany().HasForeignKey(e => e.MuseumId).OnDelete(DeleteBehavior.Restrict);
        });

        // VisitFeedback
        builder.Entity<VisitFeedback>(entity =>
        {
            entity.ToTable("visit_feedbacks", t =>
            {
                t.HasCheckConstraint("CK_visit_feedbacks_overall", "\"OverallRating\" BETWEEN 1 AND 5");
                t.HasCheckConstraint("CK_visit_feedbacks_content", "\"ContentRating\" IS NULL OR \"ContentRating\" BETWEEN 1 AND 5");
                t.HasCheckConstraint("CK_visit_feedbacks_tour", "\"TourRating\" IS NULL OR \"TourRating\" BETWEEN 1 AND 5");
                t.HasCheckConstraint("CK_visit_feedbacks_chatbot", "\"ChatbotRating\" IS NULL OR \"ChatbotRating\" BETWEEN 1 AND 5");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Comment).HasMaxLength(2000);
            entity.Property(e => e.ModerationStatus).IsRequired().HasMaxLength(20).HasDefaultValue(FeedbackModerationStatus.Visible);
            entity.Property(e => e.ModerationNote).HasMaxLength(1000);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamptz");
            // Mỗi lượt tham quan chỉ có một đánh giá
            entity.HasIndex(e => e.VisitId).IsUnique();
            entity.HasOne(e => e.Visit).WithOne(v => v.Feedback).HasForeignKey<VisitFeedback>(e => e.VisitId).OnDelete(DeleteBehavior.Cascade);
        });

        // StaffResponse
        builder.Entity<StaffResponse>(entity =>
        {
            entity.ToTable("staff_responses");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Content).IsRequired().HasMaxLength(2000);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => e.FeedbackId).IsUnique();
            entity.HasOne(e => e.Feedback).WithOne(f => f.StaffResponse).HasForeignKey<StaffResponse>(e => e.FeedbackId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.RespondedBy).OnDelete(DeleteBehavior.Restrict);
        });

        // Complaint
        builder.Entity<Complaint>(entity =>
        {
            entity.ToTable("complaints");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Subject).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Body).IsRequired().HasMaxLength(5000);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20).HasDefaultValue(ComplaintStatus.New);
            entity.Property(e => e.ResolutionNote).HasMaxLength(2000);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamptz");
            entity.Property(e => e.ResolvedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => e.Status);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.VisitorId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.AssignedTo).OnDelete(DeleteBehavior.Restrict);
        });

        // ComplaintStatusHistory
        builder.Entity<ComplaintStatusHistory>(entity =>
        {
            entity.ToTable("complaint_status_histories");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.FromStatus).HasMaxLength(20);
            entity.Property(e => e.ToStatus).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Note).HasMaxLength(2000);
            entity.Property(e => e.ChangedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => new { e.ComplaintId, e.ChangedAt });
            entity.HasOne(e => e.Complaint)
                .WithMany(c => c.StatusHistories)
                .HasForeignKey(e => e.ComplaintId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Notification
        builder.Entity<Notification>(entity =>
        {
            entity.ToTable("notifications");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Type).IsRequired().HasMaxLength(50);
            entity.Property(e => e.Title).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Body).IsRequired().HasMaxLength(1000);
            entity.Property(e => e.ReferenceType).HasMaxLength(50);
            entity.Property(e => e.ReferenceId).HasMaxLength(100);
            entity.Property(e => e.ActionUrl).HasMaxLength(500);
            entity.Property(e => e.IsRead).HasDefaultValue(false);
            entity.Property(e => e.ReadAt).HasColumnType("timestamptz");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => new { e.RecipientId, e.IsRead, e.CreatedAt });
            entity.HasIndex(e => new { e.RecipientId, e.CreatedAt });
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.RecipientId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Museum>().WithMany().HasForeignKey(e => e.MuseumId).OnDelete(DeleteBehavior.SetNull);
        });

        // GuideChatMessage
        builder.Entity<GuideChatMessage>(entity =>
        {
            entity.ToTable("guide_chat_messages");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Question).IsRequired().HasMaxLength(1000);
            entity.Property(e => e.Answer).IsRequired().HasMaxLength(4000);
            entity.Property(e => e.ContentTitle).HasMaxLength(300);
            entity.Property(e => e.LanguageCode).IsRequired().HasMaxLength(10).HasDefaultValue("vi");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => new { e.UserId, e.ArtifactId, e.CreatedAt });
            entity.HasIndex(e => new { e.MuseumId, e.Supported, e.CreatedAt });
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Artifact>().WithMany().HasForeignKey(e => e.ArtifactId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Museum>().WithMany().HasForeignKey(e => e.MuseumId).OnDelete(DeleteBehavior.Cascade);
        });

        // AiExecutionEvent
        builder.Entity<AiExecutionEvent>(entity =>
        {
            entity.ToTable("ai_execution_events");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Service).IsRequired().HasMaxLength(40);
            entity.Property(e => e.Action).IsRequired().HasMaxLength(80);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Summary).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Detail).HasMaxLength(2000);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => new { e.CreatedAt, e.Service, e.Status });
            entity.HasIndex(e => new { e.MuseumId, e.CreatedAt });
        });

        // OperationalIncident
        builder.Entity<OperationalIncident>(entity =>
        {
            entity.ToTable("operational_incidents");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.Category).IsRequired().HasMaxLength(40);
            entity.Property(e => e.Severity).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20).HasDefaultValue(IncidentStatuses.Open);
            entity.Property(e => e.Title).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Description).IsRequired().HasMaxLength(4000);
            entity.Property(e => e.ResolutionNote).HasMaxLength(2000);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamptz");
            entity.Property(e => e.ResolvedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => new { e.Status, e.CreatedAt });
            entity.HasIndex(e => new { e.MuseumId, e.Status });
        });

        // IncidentStatusHistory
        builder.Entity<IncidentStatusHistory>(entity =>
        {
            entity.ToTable("incident_status_histories");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityAlwaysColumn();
            entity.Property(e => e.FromStatus).HasMaxLength(20);
            entity.Property(e => e.ToStatus).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Note).HasMaxLength(2000);
            entity.Property(e => e.ChangedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => new { e.IncidentId, e.ChangedAt });
            entity.HasOne(e => e.Incident)
                .WithMany(i => i.StatusHistories)
                .HasForeignKey(e => e.IncidentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ReportRequest
        builder.Entity<ReportRequest>(entity =>
        {
            entity.ToTable("report_requests");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ReportType).IsRequired().HasMaxLength(30);
            entity.Property(e => e.Format).IsRequired().HasMaxLength(20);
            entity.Property(e => e.FiltersJson).HasMaxLength(1000);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20).HasDefaultValue(ReportRequestStatuses.Requested);
            entity.Property(e => e.ErrorMessage).HasMaxLength(1000);
            entity.Property(e => e.FromUtc).HasColumnType("timestamptz");
            entity.Property(e => e.ToUtc).HasColumnType("timestamptz");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamptz");
            entity.Property(e => e.CompletedAt).HasColumnType("timestamptz");
            entity.HasIndex(e => new { e.MuseumId, e.CreatedAt });
        });
    }
}
