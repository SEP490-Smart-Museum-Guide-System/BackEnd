using System.Text.RegularExpressions;

namespace SMGS.Domain.Constants;

public static class ContentAudio
{
    // New references are canonical API paths. Do not accept arbitrary hosts or query strings.
    public static bool TryGetMediaId(string? path, int artifactId, out int mediaId)
    {
        mediaId = 0;
        if (path is null) return false;
        var match = Regex.Match(path, @"^/api/artifacts/([1-9][0-9]*)/media/([1-9][0-9]*)/file$", RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups[1].Value, out var id) && id == artifactId
            && int.TryParse(match.Groups[2].Value, out mediaId);
    }

    public static string Path(int artifactId, int mediaId) => $"/api/artifacts/{artifactId}/media/{mediaId}/file";
}
