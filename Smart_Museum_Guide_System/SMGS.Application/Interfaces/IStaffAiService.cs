using System.Text.Json;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Guide;

namespace SMGS.Application.Interfaces;

public interface IStaffAiService
{
    Task<ResponseDto<StaffAiResult>> GenerateAsync(int artifactId, Guid user, bool admin, StaffAiRequest request, CancellationToken cancellationToken = default);
}
public interface IStaffAiSource
{
    Task<StaffAiSource> GetAsync(int artifactId, Guid user, bool admin, CancellationToken cancellationToken = default);
}
public interface IStaffAiModel
{
    Task<JsonElement> GenerateAsync(StaffAiModelRequest request, CancellationToken cancellationToken = default);
}

public interface IStaffAiDraftJobService
{
    Task<ResponseDto<StaffAiDraftJobDto>> StartAsync(int artifactId, Guid user, bool admin, StartStaffAiDraftJobRequest request, CancellationToken cancellationToken = default);
    Task<ResponseDto<StaffAiDraftJobDto?>> GetLatestAsync(int artifactId, Guid user, bool admin, string? mode = null, CancellationToken cancellationToken = default);
    Task<ResponseDto<StaffAiDraftJobDto>> GetByIdAsync(int artifactId, Guid jobId, Guid user, bool admin, CancellationToken cancellationToken = default);
    Task<ResponseDto<StaffAiDraftJobDto>> CancelAsync(int artifactId, Guid jobId, Guid user, bool admin, CancellationToken cancellationToken = default);
    Task<ResponseDto<bool>> DismissAsync(int artifactId, Guid jobId, Guid user, bool admin, CancellationToken cancellationToken = default);
}
