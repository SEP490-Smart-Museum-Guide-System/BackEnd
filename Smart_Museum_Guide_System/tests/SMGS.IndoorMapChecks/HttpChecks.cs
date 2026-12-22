using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using SkiaSharp;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.IndoorMap;
using SMGS.Domain.Constants;
using SMGS.Infrastructure.Services;

internal static class HttpChecks
{
    public static async Task Run(string connection, int mapId, int museumId, Guid staff,
        Guid visitor, Guid outsider, IReadOnlyDictionary<Guid, Guid> sessions, int galleryId)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var settings = new JwtSettings { Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), Issuer = "indoor-test", Audience = "indoor-test" };
        var tokens = new TokenService(Options.Create(settings));
        var storage = Path.Combine(Path.GetTempPath(), "smgs-indoor-http-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../SMGS.API")),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "SMGS.API.dll")); start.ArgumentList.Add("--urls"); start.ArgumentList.Add($"http://127.0.0.1:{port}");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["ConnectionStrings__DefaultConnection"] = connection;
        start.Environment["JwtSettings__Key"] = settings.Key;
        start.Environment["JwtSettings__Issuer"] = settings.Issuer;
        start.Environment["JwtSettings__Audience"] = settings.Audience;
        start.Environment["Logging__LogLevel__Default"] = "Error";
        using var process = Process.Start(start) ?? throw new Exception("Fixture API failed to start");
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(5) };
            for (var attempt = 0; ; attempt++)
            {
                if (process.HasExited || attempt == 60) throw new Exception("API startup failed");
                try { if ((await http.GetAsync("api/museums/cities")).IsSuccessStatusCode) break; } catch (HttpRequestException) { }
                await Task.Delay(150);
            }
            var path = $"api/indoor-maps/{mapId}";
            Check((await http.GetAsync(path + "/draft")).StatusCode == HttpStatusCode.Unauthorized, "anonymous draft blocked");
            Check((await http.GetAsync(path + "/published")).StatusCode == HttpStatusCode.Unauthorized, "anonymous published blocked");
            void Login(Guid id, string role) => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.GenerateAccessToken(id, "fixture@example.invalid", "Fixture", [role], sessions[id]).Token);
            Login(visitor, RoleNames.Visitor);
            Check((await http.GetAsync(path + "/draft")).StatusCode == HttpStatusCode.Forbidden, "visitor draft blocked");
            Login(outsider, RoleNames.MuseumStaff);
            Check((await http.GetAsync(path + "/draft")).StatusCode == HttpStatusCode.Forbidden, "foreign staff blocked");
            Login(staff, RoleNames.MuseumStaff);
            Check((await http.PostAsJsonAsync($"api/museums/{museumId}/indoor-staff", new { userId = staff })).StatusCode == HttpStatusCode.Forbidden, "staff cannot assign itself");
            var map = (await http.GetFromJsonAsync<ResponseDto<MapDocument>>(path + "/draft"))!.Data!;
            using var bitmap = new SKBitmap(100, 50); using var image = SKImage.FromBitmap(bitmap); using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            async Task<HttpResponseMessage> Upload(byte[] bytes)
            {
                using var content = new MultipartFormDataContent();
                content.Add(new ByteArrayContent(bytes), "file", "plan.png");
                content.Add(new StringContent(map.Revision.ToString()), "revision"); content.Add(new StringContent("true"), "confirm");
                return await http.PostAsync(path + "/image", content);
            }
            Check((await Upload("fake"u8.ToArray())).StatusCode == HttpStatusCode.BadRequest, "fake PNG blocked");
            var upload = await Upload(png.ToArray());
            Check(upload.IsSuccessStatusCode, "multipart upload"); map = (await upload.Content.ReadFromJsonAsync<ResponseDto<MapDocument>>())!.Data!;
            var fetched = await http.GetAsync(path + "/image?key=" + map.ImageKey);
            Check(fetched.IsSuccessStatusCode && fetched.Content.Headers.ContentType!.MediaType == "image/png", "private image response");
            Check((await http.GetAsync(path + "/image?key=old.png")).StatusCode == HttpStatusCode.Conflict, "stale image blocked");
            var mapQr = await http.GetAsync(path + "/qr/" + map.Markers[0].Id);
            Check(mapQr.IsSuccessStatusCode, "artifact QR download from map");
            var artifactQr = await http.GetByteArrayAsync($"api/artifacts/{map.Markers[0].ArtifactId}/qr-image");
            Check((await mapQr.Content.ReadAsByteArrayAsync()).SequenceEqual(artifactQr), "map and artifact download must encode the same existing QR");
            var publish = await http.PostAsJsonAsync(path + "/publish", new { map.Revision });
            Check(publish.IsSuccessStatusCode, "HTTP publish");
            Login(visitor, RoleNames.Visitor);
            Check((await http.GetAsync(path + "/published")).IsSuccessStatusCode, "visitor published read");
            Check((await http.GetAsync(path + "/published/image")).IsSuccessStatusCode, "visitor published image");
            Check((await http.GetAsync(path + "/image")).StatusCode == HttpStatusCode.Forbidden, "visitor draft image blocked");
            var maintenance = $"api/museums/{museumId}/gallery-maintenance/{galleryId}";
            var emergency = new { mode = "emergency", reason = "Fixture", confirmed = true, expectedEnd = DateTimeOffset.UtcNow.AddHours(1) };
            Check((await http.PostAsJsonAsync(maintenance, emergency)).StatusCode == HttpStatusCode.Forbidden, "visitor cannot close");
            Login(outsider, RoleNames.MuseumStaff);
            Check((await http.PostAsJsonAsync(maintenance, emergency)).StatusCode == HttpStatusCode.Forbidden, "unassigned staff cannot close");
            Login(staff, RoleNames.MuseumStaff);
            var close = await http.PostAsJsonAsync(maintenance, emergency);
            Check(close.IsSuccessStatusCode, "assigned staff closes");
            var started = (await close.Content.ReadFromJsonAsync<ResponseDto<GalleryStatus>>())!.Data!.Closures.Single().StartedAt;
            var extension = new ExtendGallery(started, DateTimeOffset.Parse("2099-06-02T19:15:00+07:00"));
            Check((await http.PutAsJsonAsync(maintenance + "/expected-end", extension)).IsSuccessStatusCode, "staff extends");
            Login(visitor, RoleNames.Visitor);
            Check((await http.GetFromJsonAsync<ResponseDto<MapDocument>>(path + "/published"))!.Data!.ClosedGalleryIds.Contains(galleryId), "visitor sees closure");
            var publicStatus = await http.GetFromJsonAsync<System.Text.Json.JsonElement>($"api/museums/{museumId}/density/closed-galleries");
            var publicRoom = publicStatus.GetProperty("data").GetProperty("closures")[0];
            Check(publicRoom.GetProperty("expectedEnd").GetDateTimeOffset() == extension.ExpectedEnd &&
                !publicRoom.TryGetProperty("reason", out _), "visitor sees updated estimate without internal reason");
            Check((await http.PutAsJsonAsync(maintenance + "/expected-end", extension)).StatusCode == HttpStatusCode.Forbidden, "visitor cannot extend");
            Check((await http.GetAsync("api/artifacts/scan/INDOOR-ARTIFACT-FIXTURE")).StatusCode == HttpStatusCode.Conflict, "closed gallery QR blocked");
            Login(staff, RoleNames.MuseumStaff);
            Check((await http.DeleteAsync(maintenance)).IsSuccessStatusCode, "staff reopens");
            Console.WriteLine("PASS: room maintenance, QR block, published map and reopen.");
            Console.WriteLine("PASS: real HTTP role/museum authorization, multipart image validation, private image, stale image, QR download and published reads.");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            await Task.WhenAll(output, errors);
            // Only the generated fixture directory under the OS temp directory is removed.
            if (Path.GetDirectoryName(storage) == Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar) && Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }
    private static void Check(bool valid, string message) { if (!valid) throw new Exception(message); }
}
