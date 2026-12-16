using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Museum.Request;
using SMGS.Application.DTOs.Museum.Response;

namespace SMGS.Application.Interfaces;

public interface IMuseumService
{
    Task<ResponseDto<PaginatedResponseDto<MuseumResponseDto>>> DiscoverAsync(DiscoverMuseumsRequestDto request, bool canViewInactive, CancellationToken cancellationToken = default, string languageCode = "vi");
    Task<ResponseDto<PaginatedResponseDto<MuseumResponseDto>>> GetAllAsync(string? keyword, bool? isActive, int page, int pageSize, string languageCode = "vi");
    Task<ResponseDto<MuseumResponseDto>> GetByIdAsync(int id, string languageCode = "vi");
    Task<ResponseDto<MuseumResponseDto>> CreateAsync(CreateMuseumRequestDto dto);
    Task<ResponseDto<MuseumResponseDto>> UpdateAsync(int id, UpdateMuseumRequestDto dto);
    Task<ResponseDto<object>> DeleteAsync(int id);
    Task<ResponseDto<MuseumResponseDto>> ReactivateAsync(int id);
}
