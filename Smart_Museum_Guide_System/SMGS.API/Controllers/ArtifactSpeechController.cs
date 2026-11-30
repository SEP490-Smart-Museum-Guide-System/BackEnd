using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Guide;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;

namespace SMGS.API.Controllers;

public class SpeechPreviewRequest
{
    [Required, RegularExpression("^(vi|en)$")] public string LanguageCode { get; set; } = "vi";
    [Required, StringLength(12000, MinimumLength = 1)] public string Text { get; set; } = "";
}

[Route("api/artifacts/{artifactId:int}/ai/speech-preview")]
[Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
[EnableRateLimiting("artifact-guide")]
public class ArtifactSpeechController(IStaffAiSource source, IArtifactSpeech speech, IAiMonitoringService? monitoring = null) : ExperienceControllerBase
{
    [HttpPost, RequestSizeLimit(144000)]
    public async Task<IActionResult> Preview(int artifactId, SpeechPreviewRequest request, CancellationToken cancellationToken)
    {
        if (artifactId <= 0 || string.IsNullOrWhiteSpace(request.Text))
            return BadRequest(ResponseDto<object>.Fail("Cần chọn hiện vật và nhập bản thuyết minh để nghe."));
        // Draft listening is staff-only; the same assignment check as the AI editor applies.
        await source.GetAsync(artifactId, UserId, Admin, cancellationToken);
        var sw = Stopwatch.StartNew();
        try
        {
            var audio = await speech.GenerateAsync(request.Text.Trim(), cancellationToken, request.LanguageCode);
            if (monitoring is not null)
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.Tts, "PreviewSpeech", AiEventStatuses.Success, null, artifactId, UserId, (int)sw.ElapsedMilliseconds,
                    $"Nghe thử thuyết minh TTS ({request.LanguageCode}) cho hiện vật #{artifactId}"), cancellationToken);
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers.ContentLanguage = request.LanguageCode;
            return File(audio.Bytes, "audio/wav");
        }
        catch (GuideException e)
        {
            if (monitoring is not null)
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.Tts, "PreviewSpeech", AiEventStatuses.Error, null, artifactId, UserId, (int)sw.ElapsedMilliseconds,
                    $"Lỗi TTS nghe thử hiện vật #{artifactId}: {e.Message}", null, AutoCreateIncident: true,
                    IncidentTitle: $"Lỗi nghe thử thuyết minh hiện vật #{artifactId}"), cancellationToken);
            return StatusCode(e.StatusCode, ResponseDto<object>.Fail(e.Message, e.StatusCode));
        }
    }
}
