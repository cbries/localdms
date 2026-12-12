namespace Dms.Infrastructure.Extraction;

/// <summary>Liest Bildabmessungen aus dem Dateikopf (PNG, JPEG, GIF, BMP, WebP, TIFF nicht) ohne Bildbibliothek.</summary>
public static class ImageInfo
{
    public static (int Width, int Height)? TryGetSize(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[32];
            var read = stream.Read(head);
            if (read < 24) return null;
            // PNG: IHDR direkt nach der Signatur
            if (head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47)
                return (BigEndian(head[16..20]), BigEndian(head[20..24]));
            // GIF
            if (head[0] == 'G' && head[1] == 'I' && head[2] == 'F')
                return (head[6] | head[7] << 8, head[8] | head[9] << 8);
            // BMP
            if (head[0] == 'B' && head[1] == 'M')
                return (BitConverter.ToInt32(head[18..22]), Math.Abs(BitConverter.ToInt32(head[22..26])));
            // JPEG: SOFn-Marker suchen
            if (head[0] == 0xFF && head[1] == 0xD8)
            {
                stream.Position = 2;
                var buffer = new byte[9];
                while (stream.Position < stream.Length)
                {
                    if (stream.ReadByte() != 0xFF) continue;
                    var marker = stream.ReadByte();
                    while (marker == 0xFF) marker = stream.ReadByte();
                    if (marker is 0xD8 or 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
                    if (stream.Read(buffer, 0, 2) < 2) return null;
                    var length = buffer[0] << 8 | buffer[1];
                    if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    {
                        if (stream.Read(buffer, 0, 5) < 5) return null;
                        return (buffer[3] << 8 | buffer[4], buffer[1] << 8 | buffer[2]);
                    }
                    stream.Position += length - 2;
                }
            }
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static int BigEndian(ReadOnlySpan<byte> bytes) => bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3];
}
