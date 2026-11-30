using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Guide;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.Interfaces;
using SMGS.Domain.Entities;

namespace SMGS.API.Controllers;

public sealed class VisitorSpeechRequest
{
    [Required, StringLength(12000, MinimumLength = 1)]
    public string Text { get; set; } = string.Empty;

    [Required, RegularExpression("^(vi|en|vi-VN|en-US)$")]
    public string Language { get; set; } = "vi-VN";

    public int? MuseumId { get; set; }
    public int? ArtifactId { get; set; }
}

[ApiController]
[AllowAnonymous]
[Route("api/tts")]
[EnableRateLimiting("artifact-guide")]
public sealed class VisitorSpeechController(IArtifactSpeech speech, IAiMonitoringService? monitoring = null) : ControllerBase
{
    [HttpPost("speech")]
    [RequestSizeLimit(144000)]
    public async Task<IActionResult> Synthesize(VisitorSpeechRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            return BadRequest(ResponseDto<object>.Fail("Nội dung thuyết minh không được để trống."));

        var sw = Stopwatch.StartNew();
        var language = request.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en" : "vi";
        var callerId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : (Guid?)null;
        try
        {
            var audio = await speech.GenerateAsync(request.Text.Trim(), cancellationToken, language);
            if (monitoring is not null)
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.Tts, "Synthesize", AiEventStatuses.Success, request.MuseumId, request.ArtifactId, callerId, (int)sw.ElapsedMilliseconds,
                    $"Tổng hợp giọng đọc thuyết minh ({language}, {request.Text.Trim().Length} ký tự)"), cancellationToken);
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers.ContentLanguage = language;
            return File(audio.Bytes, "audio/wav");
        }
        catch (GuideException e)
        {
            if (monitoring is not null)
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.Tts, "Synthesize", AiEventStatuses.Error, request.MuseumId, request.ArtifactId, callerId, (int)sw.ElapsedMilliseconds,
                    $"Lỗi dịch vụ TTS ({language}): {e.Message}", null, AutoCreateIncident: true,
                    IncidentTitle: "Sự cố dịch vụ thuyết minh giọng nói (TTS)"), cancellationToken);
            return StatusCode(e.StatusCode, ResponseDto<object>.Fail(e.Message, e.StatusCode));
        }
    }
}
