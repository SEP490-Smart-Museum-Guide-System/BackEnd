using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SkiaSharp;

namespace SMGS.Infrastructure.Services;

public static class MediaValidation
{
    public static void AudioVideo(byte[] bytes, string extension)
    {
        var data = bytes.AsSpan();
        bool valid = extension switch
        {
            ".wav" => ValidWave(data),
            ".mp3" => ValidMp3(data),
            ".ogg" => ValidOgg(data),
            ".m4a" or ".mp4" => ValidMp4(data),
            ".webm" => data.Length > 32 && data[..4].SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 })
                && data[..Math.Min(4096, data.Length)].IndexOf("webm"u8) >= 0
                && data[..Math.Min(4096, data.Length)].IndexOf(new byte[] { 0x18, 0x53, 0x80, 0x67 }) >= 0,
            _ => false
        };
        if (!valid) throw new ArgumentException("Tệp âm thanh hoặc video bị hỏng, chưa đầy đủ hoặc không đúng định dạng.");
    }

    private static bool ValidWave(ReadOnlySpan<byte> data)
    {
        if (data.Length < 44 || !data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != data.Length - 8) return false;
        bool format = false, samples = false;
        for (int offset = 12; offset < data.Length;)
        {
            if (data.Length - offset < 8) return false;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 4)..]);
            if (size > data.Length - offset - 8) return false;
            if (data.Slice(offset, 4).SequenceEqual("fmt "u8))
            {
                if (size < 16) return false;
                var fmt = data[(offset + 8)..];
                format = BinaryPrimitives.ReadUInt16LittleEndian(fmt) is 1 or 3 or 0xfffe
                    && BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]) > 0
                    && BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..]) > 0
                    && BinaryPrimitives.ReadUInt16LittleEndian(fmt[12..]) > 0;
            }
            if (data.Slice(offset, 4).SequenceEqual("data"u8)) samples = size > 0;
            offset += 8 + (int)size + (int)(size % 2);
            if (offset > data.Length) return false;
        }
        return format && samples;
    }

    private static bool ValidMp3(ReadOnlySpan<byte> data)
    {
        int offset = 0, frames = 0;
        if (data.Length >= 10 && data[..3].SequenceEqual("ID3"u8))
        {
            if ((data[6] | data[7] | data[8] | data[9]) >= 128) return false;
            offset = 10 + (data[6] << 21 | data[7] << 14 | data[8] << 7 | data[9]);
            if ((data[5] & 0x10) != 0) offset += 10;
        }
        int[] rates = [44100, 48000, 32000];
        int[] mpeg1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        int[] mpeg2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        while (offset < data.Length)
        {
            if (data.Length - offset == 128 && data.Slice(offset, 3).SequenceEqual("TAG"u8)) return frames > 0;
            if (data.Length - offset < 4) return false;
            var h = data[offset..];
            var version = (h[1] >> 3) & 3;
            var rateIndex = (h[2] >> 2) & 3;
            var bitIndex = h[2] >> 4;
            if (h[0] != 255 || (h[1] & 0xe0) != 0xe0 || version == 1 || (h[1] & 6) != 2
                || rateIndex == 3 || bitIndex is 0 or 15) return false;
            var rate = rates[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
            var size = (version == 3 ? 144 : 72) * (version == 3 ? mpeg1[bitIndex] : mpeg2[bitIndex]) * 1000 / rate + ((h[2] >> 1) & 1);
            if (size < 4 || size > data.Length - offset) return false;
            offset += size; frames++;
        }
        return frames > 0;
    }

    private static bool ValidOgg(ReadOnlySpan<byte> data)
    {
        int offset = 0, pages = 0;
        while (offset < data.Length)
        {
            if (data.Length - offset < 27 || !data.Slice(offset, 4).SequenceEqual("OggS"u8) || data[offset + 4] != 0) return false;
            int segments = data[offset + 26], size = 0;
            if (data.Length - offset < 27 + segments) return false;
            for (int i = 0; i < segments; i++) size += data[offset + 27 + i];
            if (size == 0 || size > data.Length - offset - 27 - segments) return false;
            if (pages == 0)
            {
                var packet = data.Slice(offset + 27 + segments, size);
                if (!packet.StartsWith("OpusHead"u8) && !(packet.Length >= 7 && packet[0] == 1 && packet.Slice(1, 6).SequenceEqual("vorbis"u8))) return false;
            }
            offset += 27 + segments + size; pages++;
        }
        return pages > 0;
    }

    private static bool ValidMp4(ReadOnlySpan<byte> data)
    {
        int offset = 0; bool type = false, movie = false, payload = false;
        while (offset < data.Length)
        {
            if (data.Length - offset < 8) return false;
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
            int header = 8;
            if (size == 1)
            {
                if (data.Length - offset < 16) return false;
                size = BinaryPrimitives.ReadUInt64BigEndian(data[(offset + 8)..]); header = 16;
            }
            if (size == 0) size = (ulong)(data.Length - offset);
            if (size < (ulong)header || size > (ulong)(data.Length - offset)) return false;
            var name = data.Slice(offset + 4, 4);
            type |= name.SequenceEqual("ftyp"u8) && size >= 16;
            movie |= name.SequenceEqual("moov"u8) && size > (ulong)header;
            payload |= name.SequenceEqual("mdat"u8) && size > (ulong)header;
            offset += (int)size;
        }
        return type && movie && payload;
    }
    public static long Limit(IConfiguration config, string category, long defaultMb) =>
        Math.Clamp(config.GetValue<long?>($"MediaLimits:{category}Mb") ?? defaultMb, 1, defaultMb) * 1024 * 1024;

    public static void Image(byte[] bytes, string extension)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        var format = extension.ToLowerInvariant() switch {
            ".png" => SKEncodedImageFormat.Png, ".jpg" or ".jpeg" => SKEncodedImageFormat.Jpeg,
            ".webp" => SKEncodedImageFormat.Webp, _ => (SKEncodedImageFormat?)null
        };
        if (codec is null || format is null || codec.EncodedFormat != format || codec.Info.Width <= 0 || codec.Info.Height <= 0
            || codec.Info.Width > 8000 || codec.Info.Height > 8000 || (long)codec.Info.Width * codec.Info.Height > 20_000_000)
            throw new ArgumentException("Ảnh PNG/JPEG/WebP không hợp lệ hoặc vượt giới hạn 20 triệu pixel.");
        using var bitmap = new SKBitmap(codec.Info);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            throw new ArgumentException("File ảnh bị hỏng hoặc chưa đầy đủ.");
    }

    public static void Document(byte[] bytes, string extension)
    {
        var ext = extension.ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".webp")
        {
            Image(bytes, ext);
            return;
        }
        var data = bytes.AsSpan();
        if (ext == ".pdf")
        {
            if (data.Length < 8 || !data[..5].SequenceEqual("%PDF-"u8))
                throw new ArgumentException("Tệp PDF không hợp lệ hoặc bị hỏng.");
            return;
        }
        if (ext == ".txt")
        {
            if (data.IndexOf((byte)0) >= 0)
                throw new ArgumentException("Tệp TXT không hợp lệ (chứa dữ liệu nhị phân).");
            try
            {
                _ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new ArgumentException("Tệp TXT phải sử dụng bảng mã UTF-8 hợp lệ.");
            }
            return;
        }
        if (ext == ".docx")
        {
            if (data.Length < 4 || !data[..4].SequenceEqual(new byte[] { 0x50, 0x4B, 0x03, 0x04 }))
                throw new ArgumentException("Tệp DOCX không hợp lệ hoặc bị hỏng.");
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
                if (zip.GetEntry("word/document.xml") is null)
                    throw new ArgumentException("Tệp DOCX thiếu nội dung tài liệu hợp lệ.");
            }
            catch (InvalidDataException)
            {
                throw new ArgumentException("Tệp DOCX không hợp lệ hoặc bị hỏng.");
            }
            return;
        }
        throw new ArgumentException("Định dạng tài liệu chứng minh không được hỗ trợ. Hỗ trợ: .pdf, .docx, .txt, .png, .jpg, .jpeg, .webp.");
    }

    public static async Task Glb(Stream stream, long length, string name, string mime, long maxBytes, CancellationToken token)
    {
        if (!stream.CanSeek || length < 20 || length > maxBytes || stream.Length != length || Path.GetExtension(name).ToLowerInvariant() != ".glb"
            || mime is not ("model/gltf-binary" or "application/octet-stream"))
            throw new ArgumentException("Chỉ hỗ trợ GLB hợp lệ, tối đa dung lượng được cấu hình.");
        stream.Position = 0;
        try {
            var header = new byte[12]; await stream.ReadExactlyAsync(header, token);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x46546C67 || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) != 2
                || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)) != length)
                throw new ArgumentException("Header GLB không hợp lệ.");
            var chunk = new byte[8]; await stream.ReadExactlyAsync(chunk, token);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk);
            if (BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(4)) != 0x4E4F534A || size == 0 || size > 4 * 1024 * 1024 || size % 4 != 0 || size > length - 20)
                throw new ArgumentException("GLB JSON chunk không hợp lệ (tối đa 4 MB).");
            var json = new byte[size]; await stream.ReadExactlyAsync(json, token);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("asset", out var asset) || !asset.TryGetProperty("version", out var version) || version.GetString() != "2.0")
                throw new ArgumentException("GLB phải dùng glTF 2.0.");
            foreach (var field in new[] { "buffers", "images" })
                if (doc.RootElement.TryGetProperty(field, out var entries))
                    foreach (var entry in entries.EnumerateArray())
                        if (entry.TryGetProperty("uri", out _)) throw new ArgumentException("GLB phải nhúng dữ liệu, không được tham chiếu URI bên ngoài.");
            if (stream.Position < length) {
                await stream.ReadExactlyAsync(chunk, token);
                var binSize = BinaryPrimitives.ReadUInt32LittleEndian(chunk);
                if (BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(4)) != 0x004E4942 || binSize % 4 != 0 || stream.Position + binSize != length)
                    throw new ArgumentException("GLB BIN chunk không hợp lệ.");
            }
        }
        catch (Exception ex) when (ex is JsonException or EndOfStreamException or InvalidOperationException) { throw new ArgumentException("File GLB bị hỏng."); }
        finally { stream.Position = 0; }
    }
}
