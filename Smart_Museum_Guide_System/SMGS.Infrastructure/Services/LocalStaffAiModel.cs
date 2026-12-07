using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SMGS.Application.DTOs.Guide;
using SMGS.Application.Interfaces;

namespace SMGS.Infrastructure.Services;

public class LocalStaffAiModel(HttpClient http, IOptionsMonitor<GuideModelOptions> options) : IStaffAiModel
{
    public async Task<JsonElement> GenerateAsync(StaffAiModelRequest data, CancellationToken cancellationToken = default)
    {
        var config = options.Get("StaffAi");
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.ServiceKey) || !Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath != "/")
            throw new GuideException("Model AI local chưa được kết nối. Chưa tạo bản nháp nào.");
        var path = data.Mode == "quiz" && data.Count > 1 ? "api/v1/studio/quiz-sets" : "api/v1/studio/drafts";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(uri, path));
        request.Headers.Add("X-Service-Key", config.ServiceKey);
        request.Content = JsonContent.Create(data);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new GuideException("AI đang bận. Hãy thử lại sau.", 429);
            if ((int)response.StatusCode == 422)
            {
                var detail = await ReadSafeDetail(response, cancellationToken);
                throw new GuideException(detail ?? "Dịch vụ AI không chấp nhận dữ liệu yêu cầu. Nếu lỗi lặp lại, hãy báo quản trị viên kiểm tra kết nối AI.", 422);
            }
            if (response.StatusCode == HttpStatusCode.BadGateway)
            {
                var errorCode = response.Headers.TryGetValues("X-AI-Error-Code", out var codes)
                    ? codes.FirstOrDefault()
                    : null;
                var detail = await ReadSafeDetail(response, cancellationToken);
                // A rejected model draft is a content/validation result, not a
                // connection failure. Do not make the browser retry the same
                // rejected prompt as though the Space were temporarily offline.
                if (string.Equals(errorCode, "MODEL_DRAFT_REJECTED", StringComparison.Ordinal))
                    throw new GuideException(detail ?? "Model chưa trả bản nháp đúng cấu trúc và trích dẫn. Hãy kiểm tra tư liệu rồi tạo lại.", 422);
                throw new GuideException(detail ?? "Hàng đợi AI chưa trả kết quả hợp lệ. Vui lòng thử lại sau.", 502);
            }
            if (response.StatusCode == HttpStatusCode.GatewayTimeout) throw new GuideException("Model phản hồi chậm. Vui lòng thử lại.", 504);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new GuideException("AI Space từ chối xác thực (HTTP 401/403). Hãy kiểm tra khóa dịch vụ giữa cấu hình BE và Hugging Face Secrets.", 503);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new GuideException("Không tìm thấy endpoint tạo nội dung trên AI Space (HTTP 404). Hãy kiểm tra BaseUrl và phiên bản Space.", 503);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                var detail = await ReadSafeDetail(response, cancellationToken);
                throw new GuideException(detail is null
                    ? "AI Space hiện chưa sẵn sàng (HTTP 503). Hãy kiểm tra trạng thái Space và cấu hình Secrets."
                    : $"AI Space hiện chưa sẵn sàng: {detail}", 503);
            }
            if (!response.IsSuccessStatusCode)
                throw new GuideException($"AI Space trả lỗi HTTP {(int)response.StatusCode}. Hãy kiểm tra trạng thái Space và cấu hình dịch vụ.", 503);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return document.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new GuideException("Model phản hồi chậm. Vui lòng thử lại.", 504); }
        catch (HttpRequestException) { throw new GuideException("Chưa thể kết nối model AI local."); }
        catch (JsonException) { throw new GuideException("Phản hồi model không hợp lệ.", 502); }
    }

    private static async Task<string?> ReadSafeDetail(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("detail", out var value) && value.ValueKind == JsonValueKind.String)
            {
                var detail = value.GetString()?.Trim();
                if (!string.IsNullOrEmpty(detail) && detail.Length <= 500) return detail;
            }
        }
        catch (JsonException) { }
        return null;
    }
}
