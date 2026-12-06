using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SMGS.Application.DTOs.Guide;
using SMGS.Application.Interfaces;

namespace SMGS.Infrastructure.Services;

/// <summary>Server-to-server adapter for the artifact guide AI service (Hugging Face in production).</summary>
public class LocalArtifactGuideModel(HttpClient http, IOptions<GuideModelOptions> options) : IArtifactGuideModel
{
    public async Task<GuideModelAnswer> AnswerAsync(GuideContext context, string question, IReadOnlyList<GuideTurn> history,
        CancellationToken cancellationToken = default)
    {
        var config = options.Value;
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.ServiceKey)
            || !Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https") || baseUri.UserInfo.Length > 0
            || baseUri.Query.Length > 0 || baseUri.Fragment.Length > 0 || baseUri.AbsolutePath != "/")
            throw new GuideException("Trợ lý bảo tàng chưa được cấu hình kết nối dịch vụ AI. Bạn vẫn có thể xem và nghe nội dung hiện vật.", 503);
        // URL/key are server configuration, never client input. Redirects are disabled in DI.
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "api/v1/guide/answers"));
        request.Headers.Add("X-Service-Key", config.ServiceKey);
        request.Content = JsonContent.Create(new { context, question, history });
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new GuideException("Dịch vụ AI của trợ lý bảo tàng đang quá tải. Vui lòng thử lại sau ít phút.", 429);
            if ((int)response.StatusCode == 422)
                throw new GuideException("Nội dung hoặc hội thoại quá dài để xử lý. Hãy bắt đầu cuộc trò chuyện mới hoặc xem bản thuyết minh.", 422);
            if (response.StatusCode == HttpStatusCode.GatewayTimeout)
                throw new GuideException("Dịch vụ AI của trợ lý bảo tàng phản hồi chậm. Vui lòng thử lại.", 504);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new GuideException("Dịch vụ AI của trợ lý bảo tàng chưa xác thực được. Vui lòng báo nhân viên bảo tàng.", 503);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new GuideException("Không tìm thấy điểm kết nối dịch vụ AI của trợ lý bảo tàng. Vui lòng báo nhân viên bảo tàng.", 503);
            if (!response.IsSuccessStatusCode)
                throw new GuideException("Dịch vụ AI của trợ lý bảo tàng đang tạm thời không khả dụng. Vui lòng thử lại sau ít phút.", response.StatusCode == HttpStatusCode.BadGateway ? 502 : 503);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var properties = root.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
            var legacyContract = properties.SetEquals(new[] { "answer", "supported" });
            var evidenceContract = properties.SetEquals(new[] { "answer", "supported", "evidence" });
            if (!legacyContract && !evidenceContract) throw new JsonException();
            var supported = root.GetProperty("supported").GetBoolean();
            var answer = root.GetProperty("answer").GetString();
            var evidence = root.TryGetProperty("evidence", out var evidenceProperty)
                ? evidenceProperty.GetString()
                : null;
            if (answer is null || answer.Length > 4000 || (supported && string.IsNullOrWhiteSpace(answer))) throw new JsonException();
            if (evidence is { Length: > 1200 }) throw new JsonException();
            return new(answer, supported, evidence ?? "");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new GuideException("Dịch vụ AI của trợ lý bảo tàng phản hồi chậm. Vui lòng thử lại.", 504); }
        catch (HttpRequestException) { throw new GuideException("Chưa kết nối được dịch vụ AI của trợ lý bảo tàng. Vui lòng thử lại sau ít phút.", 503); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new GuideException("Trợ lý trả về nội dung không hợp lệ. Vui lòng thử lại.", 502); }
    }
}
