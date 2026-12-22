using SMGS.Application.DTOs.Artifact;
using SMGS.Application.DTOs.Artifact.Request;
using SMGS.Application.DTOs.Artifact.Response;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Topic;
using SMGS.Application.Interfaces;
using SMGS.Domain.Entities;
using SMGS.Domain.Interfaces;

namespace SMGS.Application.Services;

public class ArtifactService(
    IArtifactRepository artifactRepo,
    IArtifactContentRepository contentRepo,
    IQrCodeService qrCodeService, ICommerceService? commerce = null) : IArtifactService
{
    public async Task<ResponseDto<PaginatedResponseDto<ArtifactResponseDto>>> GetAllAsync(
        int? museumId, int? galleryId, string? keyword, bool? isActive, int page, int pageSize, int? topicId = null, string languageCode = "vi", Guid? userId = null, bool bypassEntitlement = false)
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 10;
        if (pageSize > 100) pageSize = 100;

        var (items, totalCount) = await artifactRepo.GetPagedAsync(museumId, galleryId, topicId, keyword, isActive, page, pageSize);
        var placements = await artifactRepo.GetIndoorPlacementsAsync(items.Select(i => i.Id).ToArray());

        var mappedItems = items.Select(item =>
        {
            placements.TryGetValue(item.Id, out var placement);
            return MapToDto(item, languageCode, placement);
        }).ToList();
        for (var i = 0; i < items.Count; i++)
            await ApplyEntitlementAsync(items[i], mappedItems[i], userId, bypassEntitlement);

        var result = new PaginatedResponseDto<ArtifactResponseDto>
        {
            Items = mappedItems,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        };

        return ResponseDto<PaginatedResponseDto<ArtifactResponseDto>>.Success(result);
    }

    public async Task<ResponseDto<ArtifactResponseDto>> GetByIdAsync(int id, string languageCode = "vi", Guid? userId = null, bool bypassEntitlement = false)
    {
        var artifact = await artifactRepo.GetByIdAsync(id);
        if (artifact is null)
            return ResponseDto<ArtifactResponseDto>.Fail("Không tìm thấy hiện vật.", 404);

        var placements = await artifactRepo.GetIndoorPlacementsAsync([artifact.Id]);
        placements.TryGetValue(artifact.Id, out var placement);
        var mapped = MapToDto(artifact, languageCode, placement);
        await ApplyEntitlementAsync(artifact, mapped, userId, bypassEntitlement);
        return ResponseDto<ArtifactResponseDto>.Success(mapped);
    }

    private async Task ApplyEntitlementAsync(Artifact artifact, ArtifactResponseDto dto, Guid? userId, bool bypassEntitlement)
    {
        if (bypassEntitlement) return;
        var hasPremiumFeatures = commerce is not null
            && await commerce.CanUsePremiumArtifactFeatures(artifact.Id, userId);
        if (hasPremiumFeatures) return;
        dto.Model3D = null;
        dto.Media = dto.Media.Where(media => media.MediaType == "image").ToList();
    }

    public async Task<ResponseDto<ArtifactResponseDto>> CreateAsync(CreateArtifactRequestDto dto, Guid? createdBy = null)
    {
        if (string.IsNullOrWhiteSpace(dto.Name))
            return ResponseDto<ArtifactResponseDto>.Fail("Tên hiện vật không được để trống.", 400);

        if (await artifactRepo.ExistsByNameAsync(dto.MuseumId, dto.Name))
            return ResponseDto<ArtifactResponseDto>.Fail("Tên hiện vật đã tồn tại trong bảo tàng này.", 400);

        var qrCode = dto.QrCode?.Trim();
        if (string.IsNullOrWhiteSpace(qrCode))
        {
            qrCode = GenerateUniqueQrCode();
        }
        else
        {
            if (await artifactRepo.ExistsByQrCodeAsync(qrCode))
                return ResponseDto<ArtifactResponseDto>.Fail("Mã QR đã được sử dụng bởi hiện vật khác.", 400);
        }

        var artifact = new Artifact
        {
            MuseumId = dto.MuseumId,
            GalleryId = dto.GalleryId,
            Code = dto.Code?.Trim(),
            Name = dto.Name.Trim(),
            QrCode = qrCode,
            MapNodeId = dto.MapNodeId,
            MapX = dto.MapX,
            MapY = dto.MapY,
            MapIcon = dto.MapIcon?.Trim(),
            AccessLevel = dto.AccessLevel,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = createdBy
        };

        var (created, error) = await artifactRepo.CreateAsync(artifact, dto.TopicIds ?? []);
        if (created is null)
            return ResponseDto<ArtifactResponseDto>.Fail(error!, 400);

        return ResponseDto<ArtifactResponseDto>.Success(MapToDto(created), "Tạo hiện vật thành công.", 201);
    }

    public async Task<ResponseDto<ArtifactResponseDto>> UpdateAsync(int id, UpdateArtifactRequestDto dto)
    {
        var artifact = await artifactRepo.GetByIdAsync(id);
        if (artifact is null)
            return ResponseDto<ArtifactResponseDto>.Fail("Không tìm thấy hiện vật.", 404);

        if (string.IsNullOrWhiteSpace(dto.Name))
            return ResponseDto<ArtifactResponseDto>.Fail("Tên hiện vật không được để trống.", 400);

        var trimmedName = dto.Name.Trim();
        if (await artifactRepo.ExistsByNameAsync(artifact.MuseumId, trimmedName, excludeId: id))
            return ResponseDto<ArtifactResponseDto>.Fail("Tên hiện vật đã tồn tại trong bảo tàng này.", 400);

        if (!string.IsNullOrWhiteSpace(dto.QrCode))
        {
            var qr = dto.QrCode.Trim();
            if (await artifactRepo.ExistsByQrCodeAsync(qr, excludeId: id))
                return ResponseDto<ArtifactResponseDto>.Fail("Mã QR đã được sử dụng bởi hiện vật khác.", 400);
        }

        artifact.GalleryId = dto.GalleryId;
        artifact.Code = dto.Code?.Trim();
        artifact.Name = dto.Name.Trim();
        artifact.QrCode = dto.QrCode?.Trim();
        artifact.MapNodeId = dto.MapNodeId;
        artifact.MapX = dto.MapX;
        artifact.MapY = dto.MapY;
        artifact.MapIcon = dto.MapIcon?.Trim();
        artifact.AccessLevel = dto.AccessLevel;

        if (!await artifactRepo.UpdateAsync(artifact, checkCode: true))
        {
            if (await artifactRepo.ExistsByNameAsync(artifact.MuseumId, artifact.Name, excludeId: id))
                return ResponseDto<ArtifactResponseDto>.Fail("Tên hiện vật đã tồn tại trong bảo tàng này.", 400);
            return ResponseDto<ArtifactResponseDto>.Fail("Mã hiện vật đã tồn tại trong bảo tàng này.", 400);
        }

        var placements = await artifactRepo.GetIndoorPlacementsAsync([artifact.Id]);
        placements.TryGetValue(artifact.Id, out var placement);
        return ResponseDto<ArtifactResponseDto>.Success(MapToDto(artifact, placement: placement), "Cập nhật hiện vật thành công.");
    }

    public async Task<ResponseDto<object>> DeleteAsync(int id) =>
        (await artifactRepo.DeleteHiddenAsync(id)) switch
        {
            ArtifactDeletionResult.Deleted => ResponseDto<object>.Success(null!, "Đã xóa hiện vật."),
            ArtifactDeletionResult.Active => ResponseDto<object>.Fail("Hãy ẩn hiện vật trước khi xóa.", 409),
            _ => ResponseDto<object>.Fail("Không tìm thấy hiện vật.", 404)
        };

    public async Task<ResponseDto<object>> SetActiveAsync(int id, bool active, string? unavailableReason = null, DateTime? expectedReturnAt = null)
    {
        var artifact = await artifactRepo.GetByIdAsync(id);
        if (artifact is null)
            return ResponseDto<object>.Fail("Không tìm thấy hiện vật.", 404);

        artifact.IsActive = active;
        artifact.UnavailableReason = active ? null : (string.IsNullOrWhiteSpace(unavailableReason) ? "Tạm bảo trì / ngừng trưng bày" : unavailableReason.Trim());
        artifact.ExpectedReturnAt = active ? null : expectedReturnAt;
        await artifactRepo.UpdateAsync(artifact);
        return ResponseDto<object>.Success(null!, active ? "Đã hiện lại hiện vật." : "Đã chuyển hiện vật sang trạng thái tạm bảo trì / ẩn.");
    }

    public async Task<ResponseDto<byte[]>> GetQrCodeImageAsync(int artifactId, string baseUrl)
    {
        var artifact = await artifactRepo.GetByIdAsync(artifactId);
        if (artifact is null)
            return ResponseDto<byte[]>.Fail("Không tìm thấy hiện vật.", 404);

        if (string.IsNullOrWhiteSpace(artifact.QrCode))
            return ResponseDto<byte[]>.Fail("Hiện vật chưa có mã QR.", 400);

        var scanUrl = $"{baseUrl.TrimEnd('/')}/api/artifacts/scan/{artifact.QrCode}";
        var pngBytes = qrCodeService.GeneratePng(scanUrl);

        return ResponseDto<byte[]>.Success(pngBytes);
    }

    public async Task<ResponseDto<ArtifactScanResponseDto>> ScanAsync(string qrCode, Guid? userId = null, string languageCode = "vi")
    {
        if (string.IsNullOrWhiteSpace(qrCode))
            return ResponseDto<ArtifactScanResponseDto>.Fail("Mã QR không hợp lệ.", 400);

        var artifact = await artifactRepo.GetByQrCodeAsync(qrCode.Trim());
        if (artifact is null)
            return ResponseDto<ArtifactScanResponseDto>.Fail("Không tìm thấy hiện vật với mã QR này.", 404);
        if (!artifact.IsActive)
            return ResponseDto<ArtifactScanResponseDto>.Fail(languageCode == "en"
                ? "This exhibit is under maintenance. Please scan another exhibit."
                : "Hiện vật này đang bảo trì. Bạn vui lòng quét mã của hiện vật khác.", 409);

        var hasPremiumFeatures = commerce is not null
            && await commerce.CanUsePremiumArtifactFeatures(artifact.Id, userId);
        var publishedVersions = await contentRepo.GetAllPublishedByArtifactIdAsync(artifact.Id);

        var scanDto = new ArtifactScanResponseDto
        {
            Id = artifact.Id,
            MuseumId = artifact.MuseumId,
            MuseumName = LocalizedMuseumName(artifact.Museum, languageCode),
            MuseumNameLanguageCode = LocalizedMuseumCode(artifact.Museum, languageCode),
            GalleryId = artifact.GalleryId,
            Code = artifact.Code,
            Name = LocalizedArtifactName(artifact, languageCode),
            LanguageCode = LocalizedArtifactCode(artifact, languageCode),
            QrCode = artifact.QrCode,
            AccessLevel = artifact.AccessLevel,
            MapX = artifact.MapX,
            MapY = artifact.MapY,
            Topics = MapTopics(artifact),
            Model3D = hasPremiumFeatures && artifact.Model3D is not null ? Map3D(artifact.Model3D) : null,
            Media = MapMediaList(artifact).Where(m => m.MediaType == "image" || hasPremiumFeatures).ToList(),
            Contents = publishedVersions.Select(v => new ArtifactScanContentDto
            {
                LanguageCode = v.Content.LanguageCode,
                Title = v.Title,
                Description = v.Description,
                NarrationText = v.NarrationText,
                AudioUrl = hasPremiumFeatures ? v.AudioUrl : null
            }).ToList()
        };

        return ResponseDto<ArtifactScanResponseDto>.Success(scanDto);
    }

    public async Task<ResponseDto<ArtifactResponseDto>> RegenerateQrCodeAsync(int artifactId)
    {
        var artifact = await artifactRepo.GetByIdAsync(artifactId);
        if (artifact is null)
            return ResponseDto<ArtifactResponseDto>.Fail("Không tìm thấy hiện vật.", 404);

        artifact.QrCode = GenerateUniqueQrCode();
        await artifactRepo.UpdateAsync(artifact);

        return ResponseDto<ArtifactResponseDto>.Success(MapToDto(artifact), "Đã tạo lại mã QR thành công.");
    }

    private static string GenerateUniqueQrCode()
    {
        return $"SMGS-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
    }

    private static List<ArtifactTopicTagDto> MapTopics(Artifact artifact) =>
        artifact.ArtifactTopics?
            .Where(at => at.Topic is { IsActive: true })
            .OrderBy(at => at.Topic.Name)
            .Select(at => new ArtifactTopicTagDto
            {
                Id = at.Topic.Id,
                Name = at.Topic.Name,
                Description = at.Topic.Description
            }).ToList() ?? [];

    private static Artifact3DModelResponseDto Map3D(Artifact3DModel m) => new()
    {
        Id = m.Id,
        ArtifactId = m.ArtifactId,
        Name = m.Name,
        FileName = m.FileName,
        FileFormat = m.FileFormat,
        ContentType = m.ContentType,
        FileSize = m.FileSize,
        ModelUrl = m.FileFormat == "sketchfab" ? m.StorageKey : $"/api/artifacts/{m.ArtifactId}/model-3d/file",
        PosterUrl = m.PosterUrl,
        AutoRotate = m.AutoRotate,
        CameraOrbit = m.CameraOrbit,
        FieldOfView = m.FieldOfView,
        Scale = m.Scale,
        UpdatedAt = m.UpdatedAt
    };

    private static List<ArtifactMediaResponseDto> MapMediaList(Artifact artifact) =>
        artifact.MediaItems?
            .OrderBy(m => m.SortOrder)
            .ThenBy(m => m.Id)
            .Select(m => new ArtifactMediaResponseDto
            {
                Id = m.Id,
                ArtifactId = m.ArtifactId,
                MediaType = m.MediaType,
                Title = m.Title,
                LanguageCode = m.LanguageCode,
                FileName = m.FileName,
                ContentType = m.ContentType,
                FileSize = m.FileSize,
                SortOrder = m.SortOrder,
                FileUrl = $"/api/artifacts/{m.ArtifactId}/media/{m.Id}/file",
                CreatedAt = m.CreatedAt
            }).ToList() ?? [];

    private static string? FormatFloorLabel(string? name, string? nameEn, int? levelNo, bool isEnglish)
    {
        var localized = isEnglish ? nameEn ?? name : name;
        if (!string.IsNullOrWhiteSpace(localized))
            return localized;
        return levelNo.HasValue ? (isEnglish ? $"Floor {levelNo.Value}" : $"Tầng {levelNo.Value}") : null;
    }

    private static ArtifactResponseDto MapToDto(Artifact artifact, string languageCode = "vi", ArtifactIndoorPlacement? placement = null)
    {
        var isEnglish = languageCode.Equals("en", StringComparison.OrdinalIgnoreCase);
        var directGalleryName = isEnglish
            ? artifact.Gallery?.NameEn ?? artifact.Gallery?.Name
            : artifact.Gallery?.Name;
        var placementGalleryName = placement is null
            ? null
            : (isEnglish ? placement.RoomGalleryNameEn ?? placement.RoomGalleryName : placement.RoomGalleryName);
        var directFloorName = FormatFloorLabel(artifact.Gallery?.Floor?.Name, artifact.Gallery?.Floor?.NameEn, artifact.Gallery?.Floor?.LevelNo, isEnglish);
        var placementFloorName = placement is null
            ? null
            : FormatFloorLabel(placement.FloorName, placement.FloorNameEn, placement.FloorLevelNo, isEnglish);
        var indoorMapName = placement is null
            ? null
            : (isEnglish ? placement.MapNameEn ?? placement.MapName : placement.MapName);

        return new()
        {
            Id = artifact.Id,
            MuseumId = artifact.MuseumId,
            GalleryId = artifact.GalleryId,
            GalleryName = !string.IsNullOrWhiteSpace(directGalleryName) ? directGalleryName : placementGalleryName,
            FloorName = !string.IsNullOrWhiteSpace(directFloorName) ? directFloorName : placementFloorName,
            IndoorMapName = indoorMapName,
            Code = artifact.Code,
            Name = LocalizedArtifactName(artifact, languageCode),
            LanguageCode = LocalizedArtifactCode(artifact, languageCode),
            QrCode = artifact.QrCode,
            MapNodeId = artifact.MapNodeId,
            MapX = artifact.MapX,
            MapY = artifact.MapY,
            MapIcon = artifact.MapIcon,
            AccessLevel = artifact.AccessLevel,
            IsActive = artifact.IsActive,
            UnavailableReason = artifact.UnavailableReason,
            ExpectedReturnAt = artifact.ExpectedReturnAt,
            CreatedAt = artifact.CreatedAt,
            Topics = MapTopics(artifact),
            Model3D = artifact.Model3D is not null ? Map3D(artifact.Model3D) : null,
            Media = MapMediaList(artifact)
        };
    }

    private static string LocalizedArtifactName(Artifact artifact, string languageCode) =>
        languageCode.Equals("en", StringComparison.OrdinalIgnoreCase)
            ? artifact.Translations.FirstOrDefault(t => t.LanguageCode == "en")?.Name ?? artifact.Name
            : artifact.Name;

    private static string LocalizedArtifactCode(Artifact artifact, string languageCode) =>
        languageCode.Equals("en", StringComparison.OrdinalIgnoreCase) && artifact.Translations.Any(t => t.LanguageCode == "en") ? "en" : "vi";

    private static string LocalizedMuseumName(Museum? museum, string languageCode) => museum is null
        ? string.Empty
        : languageCode.Equals("en", StringComparison.OrdinalIgnoreCase)
            ? museum.Translations.FirstOrDefault(t => t.LanguageCode == "en")?.Name ?? museum.Name
            : museum.Name;

    private static string LocalizedMuseumCode(Museum? museum, string languageCode) =>
        languageCode.Equals("en", StringComparison.OrdinalIgnoreCase) && museum?.Translations.Any(t => t.LanguageCode == "en") == true ? "en" : "vi";
}
