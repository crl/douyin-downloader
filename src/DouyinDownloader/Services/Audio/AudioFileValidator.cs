using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.Wave;

namespace DouyinDownloader.Services.Audio;

internal static class AudioFileValidator
{
    internal static readonly string[] Extensions = [".m4a", ".wav"];

    internal static Task<string> CheckAsync(string path, TimeSpan expected, CancellationToken cancellationToken)
        => Task.Run(() => Check(path, expected, cancellationToken), cancellationToken);

    private static string Check(string path, TimeSpan expected, CancellationToken cancellationToken)
    {
        using var input = File.OpenRead(path);
        try
        {
            var extension = ReadContainer(input, cancellationToken);
            input.Position = 0;
            // A truncated file can still advertise the original duration. Count decoded PCM instead.
            using var reader = new StreamMediaFoundationReader(input, new() { SingleReaderObject = true });
            var buffer = new byte[81920];
            long bytes = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = reader.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                bytes += read;
            }
            var seconds = (double)bytes / reader.WaveFormat.AverageBytesPerSecond;
            // Allow the small encoder delay/padding of compressed audio.
            var tolerance = Math.Clamp(expected.TotalSeconds * 0.005, 0.05, 0.25);
            if (bytes == 0 || Math.Abs(seconds - expected.TotalSeconds) > tolerance)
                throw new InvalidDataException($"音轨实际长 {seconds:0.###} 秒，与全曲 {expected.TotalSeconds:0.###} 秒不符。");
            return extension;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("音频文件已截断。", ex);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException("无法解码此音轨，文件可能已损坏或使用了不支持的编码。", ex);
        }
        catch (DllNotFoundException ex)
        {
            throw new MediaException("音轨校验需要 Windows 媒体功能，请检查系统的媒体功能包。", ex);
        }
    }

    private static string ReadContainer(Stream input, CancellationToken cancellationToken)
    {
        Span<byte> header = stackalloc byte[12];
        input.ReadExactly(header);
        if (header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8))
        {
            if (8L + BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]) != input.Length)
                throw new InvalidDataException("WAV 音频的长度与文件头不符。");
            return ".wav";
        }
        if (!header[4..8].SequenceEqual("ftyp"u8))
            throw new InvalidDataException("未识别到可校验的 M4A 或 WAV 音频。");

        input.Position = 0;
        bool hasData = false, hasAudio = false;
        foreach (var box in Boxes(input, input.Length, cancellationToken))
        {
            if (box.Type == "mdat") hasData |= input.Position < box.End;
            if (box.Type != "moov") continue;
            foreach (var track in Boxes(input, box.End, cancellationToken).Where(b => b.Type == "trak"))
            foreach (var media in Boxes(input, track.End, cancellationToken).Where(b => b.Type == "mdia"))
            foreach (var handler in Boxes(input, media.End, cancellationToken).Where(b => b.Type == "hdlr"))
            {
                if (handler.End - input.Position < header.Length)
                    throw new InvalidDataException("音轨信息不完整。");
                input.ReadExactly(header);
                if (header[8..].SequenceEqual("vide"u8))
                    throw new InvalidDataException("该文件包含视频轨道。");
                hasAudio |= header[8..].SequenceEqual("soun"u8);
            }
        }
        if (!hasAudio || !hasData) throw new InvalidDataException("M4A 文件缺少音轨或媒体数据。");
        return ".m4a";
    }

    private readonly record struct Box(string Type, long End);

    // Validate declared boundaries even for skipped boxes, notably fast-start MP4's trailing mdat.
    private static IEnumerable<Box> Boxes(Stream input, long end, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        while (input.Position < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = input.Position;
            if (end - start < 8) throw new InvalidDataException("M4A 文件已截断。");
            input.ReadExactly(header);
            var type = Encoding.ASCII.GetString(header, 4, 4);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size == 0) size = end - start;
            else if (size == 1)
            {
                if (end - start < 16) throw new InvalidDataException("M4A 文件已截断。");
                input.ReadExactly(header);
                size = BinaryPrimitives.ReadInt64BigEndian(header);
            }
            if (size < input.Position - start || size > end - start)
                throw new InvalidDataException("M4A 音频长度无效，文件可能已截断。");
            yield return new Box(type, start + size);
            input.Position = start + size;
        }
    }
}
