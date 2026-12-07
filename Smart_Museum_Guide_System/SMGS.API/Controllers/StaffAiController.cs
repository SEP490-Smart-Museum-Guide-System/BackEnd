using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SMGS.Application.DTOs.Guide;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;

namespace SMGS.API.Controllers;

[Route("api/artifacts/{artifactId:int}/ai")]
[Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
public class StaffAiController(IStaffAiService service, IStaffAiDraftJobService jobs) : ExperienceControllerBase
{
    [HttpPost("drafts"), EnableRateLimiting("artifact-guide"), RequestSizeLimit(64000)]
    public async Task<IActionResult> Generate(int artifactId, StaffAiRequest request, CancellationToken cancellationToken)
    {
        var result = await service.GenerateAsync(artifactId, UserId, Admin, request, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    [HttpPost("draft-jobs"), EnableRateLimiting("artifact-guide"), RequestSizeLimit(64000)]
    public async Task<IActionResult> StartJob(int artifactId, StartStaffAiDraftJobRequest request, CancellationToken cancellationToken)
    {
        var result = await jobs.StartAsync(artifactId, UserId, Admin, request, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    [HttpGet("draft-jobs/latest"), DisableRateLimiting]
    public async Task<IActionResult> GetLatestJob(int artifactId, [FromQuery] string? mode = null, CancellationToken cancellationToken = default)
    {
        var result = await jobs.GetLatestAsync(artifactId, UserId, Admin, mode, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    [HttpGet("draft-jobs/{jobId:guid}"), DisableRateLimiting]
    public async Task<IActionResult> GetJob(int artifactId, Guid jobId, CancellationToken cancellationToken)
    {
        var result = await jobs.GetByIdAsync(artifactId, jobId, UserId, Admin, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    [HttpPost("draft-jobs/{jobId:guid}/cancel"), DisableRateLimiting]
    public async Task<IActionResult> CancelJob(int artifactId, Guid jobId, CancellationToken cancellationToken)
    {
        var result = await jobs.CancelAsync(artifactId, jobId, UserId, Admin, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    [HttpPost("draft-jobs/{jobId:guid}/dismiss"), DisableRateLimiting]
    public async Task<IActionResult> DismissJob(int artifactId, Guid jobId, CancellationToken cancellationToken)
    {
        var result = await jobs.DismissAsync(artifactId, jobId, UserId, Admin, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }
}
